using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.VisualBasic.FileIO;

namespace AxmolHub.Core;

public enum FileOperationResultKind
{
    Succeeded,
    Cancelled,
    Unsupported,
    Failed,
}

public sealed record FileOperationResult(FileOperationResultKind Kind, string? Error = null);

/// <summary>Uses the host's recycle API or explicit permanent deletion, according to the confirmed choice.</summary>
public static partial class FileOperation
{

    /// <summary>Deletes only according to the confirmed policy; a failed recycle never falls back to deletion.</summary>
    public static async Task<FileOperationResult> DeleteAsync(string path, bool useRecycleBin, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (useRecycleBin) return await RecycleAsync(path, cancellation).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
                if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(path, recursive: true);
                else File.Delete(path);
            }, cancellation).ConfigureAwait(false);
            return new(FileOperationResultKind.Succeeded);
        }
        catch (OperationCanceledException ex) { return new(FileOperationResultKind.Cancelled, ex.Message); }
        catch (Exception ex) { return new(FileOperationResultKind.Failed, ex.Message); }
    }

    private static async Task<FileOperationResult> RecycleAsync(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        if (RecycleHandlerForCheck is { } handler) return await handler(path, cancellation).ConfigureAwait(false);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                await Task.Run(() =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (Directory.Exists(path))
                        FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin,
                            UICancelOption.ThrowException);
                    else
                        FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin,
                            UICancelOption.ThrowException);
                }, cancellation).ConfigureAwait(false);
                return new(FileOperationResultKind.Succeeded);
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacTrash.Move(path);
            }

            if (OperatingSystem.IsLinux())
            {
                var start = new ProcessStartInfo("gio") { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("trash");
                start.ArgumentList.Add("--");
                start.ArgumentList.Add(path);
                using var process = Process.Start(start);
                if (process is null) return new(FileOperationResultKind.Unsupported, "Could not start gio.");
                try
                {
                    await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    return new(FileOperationResultKind.Cancelled, ex.Message);
                }
                return process.ExitCode == 0
                    ? new(FileOperationResultKind.Succeeded)
                    : new(FileOperationResultKind.Failed, $"gio trash exited with code {process.ExitCode}.");
            }

            return new(FileOperationResultKind.Unsupported, "The system trash is not supported on this platform.");
        }
        catch (OperationCanceledException ex)
        {
            return new(FileOperationResultKind.Cancelled, ex.Message);
        }
        catch (PlatformNotSupportedException ex)
        {
            return new(FileOperationResultKind.Unsupported, ex.Message);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new(FileOperationResultKind.Unsupported, ex.Message);
        }
        catch (Exception ex)
        {
            return new(FileOperationResultKind.Failed, ex.Message);
        }
    }

    /// <summary>Renames a file or directory without overwriting an existing destination, supporting case-only
    /// renames on case-insensitive Windows and macOS volumes via a temporary sibling path.</summary>
    internal static void RenameWithCaseSupport(string source, string destination, bool directory)
    {
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            && string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(source, destination, StringComparison.Ordinal))
        {
            var temporary = source + "." + Guid.NewGuid().ToString("N") + ".tmp";
            RenameNoReplace(source, temporary, directory);
            try { RenameNoReplace(temporary, destination, directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                try { RenameNoReplace(temporary, source, directory); }
                catch (Exception undo) when (undo is IOException or UnauthorizedAccessException or NotSupportedException)
                { throw new IncompleteRenameException(temporary, ex); }
                throw;
            }
            return;
        }
        RenameNoReplace(source, destination, directory);
    }

    internal static void RenameNoReplace(string source, string destination, bool directory)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileWindows(source, destination))
            {
                var error = Marshal.GetLastPInvokeError();
                throw new IOException(error == 17 ? "Cross-volume moves are not supported."
                    : $"Native rename failed (OS error {error}).");
            }
            return;
        }
        int result;
        try
        {
            result = OperatingSystem.IsMacOS()
                ? RenameExclusive(source, destination, 4)
                : OperatingSystem.IsLinux() ? RenameNoReplaceLinux(-100, source, -100, destination, 1)
                : throw new NotSupportedException("Native no-replace rename is not available on this platform.");
        }
        catch (EntryPointNotFoundException ex)
        { throw new NotSupportedException("Native no-replace rename is not available on this host.", ex); }
        if (result != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException(error == 18 ? "Cross-volume moves are not supported."
                : $"Native rename failed (OS error {error}).");
        }
    }

    internal static void CreateDirectoryExclusive(string path)
    {
        var created = OperatingSystem.IsWindows() ? MakeDirectoryWindows(path, IntPtr.Zero)
            : MakeDirectoryUnix(path, 0x1ff) == 0;
        if (!created) throw new IOException($"Directory creation failed for {path} (OS error {Marshal.GetLastPInvokeError()}).");
    }

    internal static bool ExistsExact(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent)) return false;
        foreach (var item in Directory.EnumerateFileSystemEntries(parent))
        {
            if (string.Equals(Path.GetFileName(item), Path.GetFileName(path), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    internal sealed class IncompleteRenameException(string temporaryPath, Exception inner)
        : IOException($"The temporary rename could not be restored: {temporaryPath}", inner)
    {
        public string TemporaryPath { get; } = temporaryPath;
    }

    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameExclusive(string source, string destination, uint flags);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameNoReplaceLinux(int sourceDirectory, string source, int destinationDirectory,
        string destination, uint flags);

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int MakeDirectoryUnix(string path, uint mode);

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MakeDirectoryWindows(string path, IntPtr securityAttributes);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileWindows(string source, string destination);

    private static class MacTrash
    {
        private const string LibObjc = "/usr/lib/libobjc.A.dylib";

        [DllImport(LibObjc)] private static extern nint objc_getClass(string name);
        [DllImport(LibObjc)] private static extern nint sel_registerName(string name);
        [DllImport(LibObjc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
        [DllImport(LibObjc, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint argument);
        [DllImport(LibObjc, EntryPoint = "objc_msgSend")] private static extern byte Send(nint receiver, nint selector, nint first, ref nint second, ref nint third);

        public static FileOperationResult Move(string path)
        {
            var pool = Send(objc_getClass("NSAutoreleasePool"), Sel("new"));
            try
            {
                var text = String(path);
                var url = Send(objc_getClass("NSURL"), Sel("fileURLWithPath:"), text);
                var manager = Send(objc_getClass("NSFileManager"), Sel("defaultManager"));
                nint destination = 0;
                nint error = 0;
                var moved = Send(manager, Sel("trashItemAtURL:resultingItemURL:error:"), url, ref destination, ref error);
                if (moved != 0) return new(FileOperationResultKind.Succeeded);

                var message = error == 0 ? "NSFileManager could not move this item to the Trash." :
                    Utf8(Send(error, Sel("localizedDescription")));
                return new(FileOperationResultKind.Failed, message);
            }
            finally
            {
                Send(pool, Sel("drain"));
            }
        }

        private static nint Sel(string name) => sel_registerName(name);

        private static nint String(string value)
        {
            var utf8 = Marshal.StringToCoTaskMemUTF8(value);
            try
            {
                var allocated = Send(Send(objc_getClass("NSString"), Sel("alloc")), Sel("initWithUTF8String:"), utf8);
                return Send(allocated, Sel("autorelease"));
            }
            finally { Marshal.FreeCoTaskMem(utf8); }
        }

        private static string Utf8(nint value)
        {
            var bytes = Send(value, Sel("UTF8String"));
            return bytes == 0 ? "NSFileManager could not move this item to the Trash." : Marshal.PtrToStringUTF8(bytes) ?? "";
        }
    }
}
