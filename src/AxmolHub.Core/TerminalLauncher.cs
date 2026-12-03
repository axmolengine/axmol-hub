using System.Diagnostics;
using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>One candidate process invocation to open an interactive terminal at a directory.</summary>
public sealed record TerminalLaunchPlan(
    string Executable,
    string[] Arguments,
    string WorkingDirectory,
    bool WaitForExit = false);

/// <summary>
/// Opens a directory in an interactive system terminal without passing paths through a shell.
/// Parallels <see cref="FileManagerReveal"/>: candidate resolution is pure and testable on any host via
/// injected lookup delegates, while <see cref="TryOpenAsync"/> tries candidates in order so a broken
/// launcher (for example a disabled Windows Terminal App Execution Alias) falls through cleanly.
/// </summary>
public static class TerminalLauncher
{
    private enum LinuxDirectoryArg
    {
        None,
        WorkingDirectoryEquals,
        WorkingDirectorySeparate,
        WorkdirSeparate,
        DirectorySeparate,
        WezTermStartCwd,
    }

    private static readonly (string Name, LinuxDirectoryArg Style)[] LinuxTerminals =
    [
        ("x-terminal-emulator", LinuxDirectoryArg.None),
        ("gnome-terminal", LinuxDirectoryArg.WorkingDirectoryEquals),
        ("ptyxis", LinuxDirectoryArg.WorkingDirectoryEquals),
        ("kgx", LinuxDirectoryArg.WorkingDirectoryEquals),
        ("konsole", LinuxDirectoryArg.WorkdirSeparate),
        ("xfce4-terminal", LinuxDirectoryArg.WorkingDirectoryEquals),
        ("mate-terminal", LinuxDirectoryArg.WorkingDirectoryEquals),
        ("tilix", LinuxDirectoryArg.WorkingDirectoryEquals),
        ("lxterminal", LinuxDirectoryArg.WorkingDirectoryEquals),
        ("alacritty", LinuxDirectoryArg.WorkingDirectorySeparate),
        ("kitty", LinuxDirectoryArg.DirectorySeparate),
        ("wezterm", LinuxDirectoryArg.WezTermStartCwd),
        ("ghostty", LinuxDirectoryArg.WorkingDirectoryEquals),
        ("foot", LinuxDirectoryArg.WorkingDirectorySeparate),
        ("xterm", LinuxDirectoryArg.None),
    ];

    public static IReadOnlyList<TerminalLaunchPlan> CandidatesFor(
        string platform,
        string directory,
        Func<string, string?>? resolve = null,
        Func<string, string?>? getVariable = null,
        Func<string, bool>? fileExists = null)
    {
        resolve ??= CommandShells.Resolve;
        getVariable ??= HostEnvironment.GetVariable;
        fileExists ??= File.Exists;

        var full = NormalizeDirectory(platform, directory);
        if (string.Equals(platform, "macOS", StringComparison.OrdinalIgnoreCase))
            return [new("/usr/bin/open", ["-a", "Terminal", full], full, WaitForExit: true)];

        if (string.Equals(platform, "Windows", StringComparison.OrdinalIgnoreCase))
            return WindowsCandidates(full, resolve, getVariable, fileExists);

        return LinuxCandidates(full, resolve, getVariable, fileExists);
    }

    public static async Task<bool> TryOpenAsync(
        string directory,
        string? engineRoot = null,
        Action<string>? log = null,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return false;

        if (!OperatingSystem.IsWindows())
            await HostEnvironment.EnsureAsync(cancellation).ConfigureAwait(false);

        var platform = OperatingSystem.IsMacOS() ? "macOS"
            : OperatingSystem.IsWindows() ? "Windows"
            : "Linux";

        foreach (var plan in CandidatesFor(platform, directory))
        {
            if (await TryLaunchAsync(plan, engineRoot, log, cancellation).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    private static List<TerminalLaunchPlan> WindowsCandidates(
        string full,
        Func<string, string?> resolve,
        Func<string, string?> getVariable,
        Func<string, bool> fileExists)
    {
        var plans = new List<TerminalLaunchPlan>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? executable, string[] arguments)
        {
            if (string.IsNullOrWhiteSpace(executable) || !seen.Add(executable)) return;
            plans.Add(new(executable, arguments, full));
        }

        Add(resolve("wt"), ["-d", full]);
        Add(resolve("pwsh"), []);

        var windowsPowerShell = OperatingSystem.IsWindows()
            ? WindowsShell.PowerShell
            : @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
        if (fileExists(windowsPowerShell))
            Add(windowsPowerShell, []);

        var comSpec = getVariable("ComSpec");
        if (!string.IsNullOrWhiteSpace(comSpec) && fileExists(comSpec))
            Add(comSpec, []);
        else
            Add(resolve("cmd"), []);

        return plans;
    }

    private static List<TerminalLaunchPlan> LinuxCandidates(
        string full,
        Func<string, string?> resolve,
        Func<string, string?> getVariable,
        Func<string, bool> fileExists)
    {
        var plans = new List<TerminalLaunchPlan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string executable, LinuxDirectoryArg style)
        {
            if (!seen.Add(executable)) return;
            plans.Add(new(executable, LinuxArguments(style, full), full));
        }

        var configured = getVariable("TERMINAL")?.Trim();
        if (!string.IsNullOrEmpty(configured))
        {
            var resolved = configured.Contains('/')
                ? (fileExists(configured) ? configured : null)
                : resolve(configured);
            if (resolved is not null)
            {
                var baseName = Path.GetFileName(resolved);
                var style = LinuxDirectoryArg.None;
                foreach (var entry in LinuxTerminals)
                {
                    if (string.Equals(entry.Name, baseName, StringComparison.Ordinal))
                    {
                        style = entry.Style;
                        break;
                    }
                }
                Add(resolved, style);
            }
        }

        foreach (var (name, style) in LinuxTerminals)
        {
            if (resolve(name) is { } found)
                Add(found, style);
        }

        return plans;
    }

    private static string[] LinuxArguments(LinuxDirectoryArg style, string full) => style switch
    {
        LinuxDirectoryArg.WorkingDirectoryEquals => ["--working-directory=" + full],
        LinuxDirectoryArg.WorkingDirectorySeparate => ["--working-directory", full],
        LinuxDirectoryArg.WorkdirSeparate => ["--workdir", full],
        LinuxDirectoryArg.DirectorySeparate => ["--directory", full],
        LinuxDirectoryArg.WezTermStartCwd => ["start", "--cwd", full],
        _ => [],
    };

    private static string NormalizeDirectory(string platform, string directory)
    {
        if (string.Equals(platform, "Windows", StringComparison.OrdinalIgnoreCase))
        {
            if (OperatingSystem.IsWindows())
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            return directory.Length > 3 && (directory.EndsWith('\\') || directory.EndsWith('/'))
                ? directory.TrimEnd('\\', '/')
                : directory;
        }

        var full = OperatingSystem.IsWindows() ? directory : Path.GetFullPath(directory);
        return Path.TrimEndingDirectorySeparator(full);
    }

    private static async Task<bool> TryLaunchAsync(
        TerminalLaunchPlan plan,
        string? engineRoot,
        Action<string>? log,
        CancellationToken cancellation)
    {
        try
        {
            var start = new ProcessStartInfo(plan.Executable)
            {
                WorkingDirectory = plan.WorkingDirectory,
                UseShellExecute = false,
                // Must stay false so Windows console shells (pwsh/powershell/cmd) allocate a visible window.
                CreateNoWindow = false,
                RedirectStandardOutput = plan.WaitForExit,
                RedirectStandardError = plan.WaitForExit,
            };
            foreach (var argument in plan.Arguments)
                start.ArgumentList.Add(argument);

            if (!OperatingSystem.IsWindows())
                HostEnvironment.ApplyTo(start.Environment);
            if (!string.IsNullOrWhiteSpace(engineRoot))
                HostEnvironment.ApplyWorkspaceEngine(start.Environment, engineRoot);

            log?.Invoke($"Open terminal: {plan.Executable} {string.Join(" ", start.ArgumentList.Select(a => JsonSerializer.Serialize(a)))}; cwd={plan.WorkingDirectory}");

            using var process = Process.Start(start);
            if (process is null) return false;
            if (!plan.WaitForExit) return true;

            var stdout = process.StandardOutput.ReadToEndAsync(cancellation);
            var stderr = process.StandardError.ReadToEndAsync(cancellation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return false;
            }
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }
}
