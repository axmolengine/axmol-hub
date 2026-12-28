using System.ComponentModel;
using System.Diagnostics;

namespace AxmolHub.Core;

/// <summary>Result of asking the host OS to open a file or directory with its default handler.</summary>
public sealed record SystemOpenResult(bool Opened, string? Error = null, bool Cancelled = false);

/// <summary>
/// Opens a file or directory with the host OS's default application without passing paths through a shell.
/// Parallels <see cref="FileManagerReveal"/>, <see cref="UrlLauncher"/>, and <see cref="TerminalLauncher"/>:
/// command construction and candidate fall-through are pure and testable on any host via injected delegates.
/// </summary>
public static class SystemFileLauncher
{
    private const int ErrorNoAssociation = 1155;
    private const int ErrorCancelled = 1223;
    private static readonly TimeSpan MacOpenTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LinuxProbeTimeout = TimeSpan.FromMilliseconds(300);

    private static string CurrentPlatform => OperatingSystem.IsWindows() ? "Windows"
        : OperatingSystem.IsMacOS() ? "macOS" : "Linux";

    private static readonly HashSet<string> WindowsExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".msi", ".msp", ".scr", ".pif", ".cpl", ".msc",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".wsf",
        ".wsh", ".hta", ".lnk", ".reg", ".jar", ".jse",
    };

    private static readonly HashSet<string> MacExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".pkg", ".command", ".tool", ".workflow", ".scpt", ".scptd",
        ".action", ".jar", ".sh", ".bash", ".zsh",
    };

    private static readonly HashSet<string> LinuxExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".desktop", ".appimage", ".run", ".sh", ".bash", ".zsh", ".jar",
    };

    public static IReadOnlyList<string[]> CommandsFor(string platform, string path)
    {
        if (string.Equals(platform, "Windows", StringComparison.OrdinalIgnoreCase))
            return [];

        var full = OperatingSystem.IsWindows() ? path : Path.GetFullPath(path);
        return string.Equals(platform, "macOS", StringComparison.OrdinalIgnoreCase)
            ? [["/usr/bin/open", full]]
            : [["xdg-open", full], ["gio", "open", full]];
    }

    public static bool IsExecutableTarget(string path) => IsExecutableTarget(CurrentPlatform, path);

    public static bool IsExecutableTarget(string platform, string path, UnixFileMode? unixMode = null)
    {
        var ext = Path.GetExtension(path);

        if (string.Equals(platform, "Windows", StringComparison.OrdinalIgnoreCase))
            return WindowsExecutableExtensions.Contains(ext);

        var extensions = string.Equals(platform, "macOS", StringComparison.OrdinalIgnoreCase)
            ? MacExecutableExtensions
            : LinuxExecutableExtensions;
        if (extensions.Contains(ext))
            return true;

        if (ext.Length == 0
            || string.Equals(ext, ".bin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".out", StringComparison.OrdinalIgnoreCase))
        {
            var mode = unixMode;
            if (mode is null && !OperatingSystem.IsWindows() && File.Exists(path))
            {
                try { mode = File.GetUnixFileMode(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            return mode is { } actual
                && (actual & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }

        return false;
    }

    public static async Task<SystemOpenResult> TryOpenAsync(string path, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new(false, "Path is empty.");

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(false, ex.Message);
        }

        var isDirectory = Directory.Exists(full);
        if (!isDirectory && !File.Exists(full))
            return new(false, "Path does not exist.");

        // Win32 ShellExecuteEx runs on the caller's STA thread as required by COM shell extensions (e.g. openas).
        if (OperatingSystem.IsWindows())
            return OpenWindows(full, isDirectory);

        return OperatingSystem.IsMacOS()
            ? await TryOpenWithCommandsAsync(CommandsFor("macOS", full), LaunchMacOsAsync, cancellation).ConfigureAwait(false)
            : await TryOpenWithCommandsAsync(CommandsFor("Linux", full), LaunchLinuxAsync, cancellation).ConfigureAwait(false);
    }

    public static async Task<SystemOpenResult> TryOpenWithCommandsAsync(
        IReadOnlyList<string[]> commands,
        Func<string[], CancellationToken, Task<SystemOpenResult>> launch,
        CancellationToken cancellation = default)
    {
        string? lastError = null;
        foreach (var command in commands)
        {
            try
            {
                var result = await launch(command, cancellation).ConfigureAwait(false);
                if (result.Opened || result.Cancelled)
                    return result;
                if (!string.IsNullOrWhiteSpace(result.Error))
                    lastError = result.Error;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
            {
                lastError = ex.Message;
            }
        }

        return new(false, lastError ?? "No system file handler was available.");
    }

    private static SystemOpenResult OpenWindows(string full, bool isDirectory)
    {
        var workingDirectory = isDirectory ? full : (Path.GetDirectoryName(full) ?? "");
        var result = TryShellExecute(full, workingDirectory, verb: null, out var win32Error);
        if (!result.Opened && !result.Cancelled && !isDirectory && win32Error == ErrorNoAssociation)
            return TryShellExecute(full, workingDirectory, verb: "openas", out _);
        return result;
    }

    private static SystemOpenResult TryShellExecute(string full, string workingDirectory, string? verb, out int win32Error)
    {
        win32Error = 0;
        try
        {
            var start = new ProcessStartInfo(full)
            {
                UseShellExecute = true,
                WorkingDirectory = workingDirectory,
            };
            if (verb is not null)
                start.Verb = verb;

            Process.Start(start)?.Dispose();
            return new(true);
        }
        catch (Win32Exception ex)
        {
            win32Error = ex.NativeErrorCode;
            return ex.NativeErrorCode == ErrorCancelled
                ? new(false, Cancelled: true)
                : new(false, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return new(false, ex.Message);
        }
    }

    private static ProcessStartInfo CreateCommandStartInfo(string[] command, bool redirectStderr)
    {
        var start = new ProcessStartInfo(command[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = redirectStderr,
        };
        for (var i = 1; i < command.Length; i++)
            start.ArgumentList.Add(command[i]);
        return start;
    }

    private static async Task<SystemOpenResult> LaunchMacOsAsync(string[] command, CancellationToken cancellation)
    {
        try
        {
            using var process = Process.Start(CreateCommandStartInfo(command, redirectStderr: true));
            if (process is null)
                return new(false, $"Failed to start {command[0]}.");

            var stderr = process.StandardError.ReadToEndAsync(cancellation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(MacOpenTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                try { await stderr.ConfigureAwait(false); } catch (Exception) { }
                return new(false, $"{command[0]} timed out.");
            }

            var errorText = (await stderr.ConfigureAwait(false)).Trim();
            return process.ExitCode == 0
                ? new(true)
                : new(false, errorText.Length > 0 ? errorText : $"Exit code {process.ExitCode}.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new(false, ex.Message);
        }
    }

    private static async Task<SystemOpenResult> LaunchLinuxAsync(string[] command, CancellationToken cancellation)
    {
        try
        {
            // Do not redirect stdout/stderr: some xdg-open backends wait on the launched app, and unread
            // pipes could deadlock or kill the child if we closed them early.
            using var process = Process.Start(CreateCommandStartInfo(command, redirectStderr: false));
            if (process is null)
                return new(false, $"Failed to start {command[0]}.");

            using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            probe.CancelAfter(LinuxProbeTimeout);
            try
            {
                await process.WaitForExitAsync(probe.Token).ConfigureAwait(false);
                return process.ExitCode == 0
                    ? new(true)
                    : new(false, $"{command[0]} exited with code {process.ExitCode}.");
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                // Still running past the probe window: leave the process detached and treat dispatch as opened.
                return new(true);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new(false, ex.Message);
        }
    }
}
