namespace AxmolHub.Core;

public sealed record WorkspaceFileActionResult(
    bool Succeeded,
    string? Path = null,
    string? ErrorKey = null,
    string? Detail = null);

/// <summary>Authorized workspace file tree mutations. All paths go through <see cref="WorkspacePaths"/>
/// and reuse the exclusive creation and no-replace rename primitives in <see cref="FileOperation"/>.</summary>
public static class WorkspaceFileActions
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public static bool CanCreateIn(WorkspaceToolScope scope, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var resolved = WorkspacePaths.ResolveDirectory(scope.Sandbox, directory, scope.Guards);
        return resolved.IsAllowed && !resolved.ReadOnly && !WorkspacePaths.IsProtected(resolved.Full, scope.Guards);
    }

    public static bool CanManage(WorkspaceToolScope scope, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return WorkspacePaths.ResolveManage(scope.Sandbox, path, scope.Guards).IsAllowed;
    }

    /// <summary>Validates a single entry name or relative subpath, returning a localization error key on refusal.</summary>
    public static string? ValidateRelativeName(string? input, bool allowSubpaths, out string[] segments)
    {
        segments = [];
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0) return "WorkspaceNameInvalid";

        if (!allowSubpaths)
        {
            if (trimmed.IndexOfAny(['/', '\\']) >= 0) return "WorkspaceNameInvalid";
            if (!IsValidSegment(trimmed)) return "WorkspaceNameInvalid";
            segments = [trimmed];
            return null;
        }

        if (trimmed[0] is '/' or '\\' || Path.IsPathRooted(trimmed)) return "WorkspaceNameInvalid";
        var parts = trimmed.Split(['/', '\\'], StringSplitOptions.None);
        if (parts.Length == 0) return "WorkspaceNameInvalid";
        for (var i = 0; i < parts.Length; i++)
        {
            var segment = parts[i];
            if (!IsValidSegment(segment)) return "WorkspaceNameInvalid";
        }
        segments = parts;
        return null;
    }

    private static bool IsValidSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or "..") return false;
        if (segment.IndexOfAny(InvalidFileNameChars) >= 0) return false;
        foreach (var ch in segment)
        {
            if (char.IsControl(ch)) return false;
        }
        if (OperatingSystem.IsWindows() && (segment[^1] is ' ' or '.')) return false;
        return true;
    }

    /// <summary>Checks whether creating a file or directory at <paramref name="relativeName"/> under
    /// <paramref name="parentDirectory"/> is permitted, returning a localization key if refused.</summary>
    public static string? ValidateCreateTarget(
        WorkspaceToolScope scope,
        string parentDirectory,
        string? relativeName,
        bool isDirectory)
        => PrepareCreate(scope, parentDirectory, relativeName, isDirectory, out _, out _);

    public static WorkspaceFileActionResult CreateFile(
        WorkspaceToolScope scope,
        string parentDirectory,
        string relativeName)
    {
        var error = PrepareCreate(scope, parentDirectory, relativeName, isDirectory: false, out var target, out var missingParents);
        if (error is not null) return new(false, ErrorKey: error);

        var createdParents = new List<string>(missingParents.Count);
        try
        {
            foreach (var parent in missingParents)
            {
                if (!WorkspacePaths.ResolveManage(scope.Sandbox, parent, scope.Guards).IsAllowed
                    || File.Exists(parent) || Directory.Exists(parent))
                {
                    RollbackCreatedDirectories(scope, createdParents);
                    return new(false, ErrorKey: File.Exists(parent) || Directory.Exists(parent)
                        ? "WorkspaceNameExists"
                        : "WorkspaceActionRefused");
                }
                FileOperation.CreateDirectoryExclusive(parent);
                createdParents.Add(parent);
            }

            if (!WorkspacePaths.ResolveWrite(scope.Sandbox, target, scope.Guards).IsAllowed
                || !WorkspacePaths.ResolveManage(scope.Sandbox, target, scope.Guards).IsAllowed)
            {
                RollbackCreatedDirectories(scope, createdParents);
                return new(false, ErrorKey: "WorkspaceActionRefused");
            }

            using (new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            return new(true, target);
        }
        catch (IOException ex) when (File.Exists(target) || Directory.Exists(target))
        {
            RollbackCreatedDirectories(scope, createdParents);
            return new(false, ErrorKey: "WorkspaceNameExists", Detail: ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            RollbackCreatedDirectories(scope, createdParents);
            return new(false, ErrorKey: "OperationFailed", Detail: ex.Message);
        }
    }

    public static WorkspaceFileActionResult CreateDirectory(
        WorkspaceToolScope scope,
        string parentDirectory,
        string relativeName)
    {
        var error = PrepareCreate(scope, parentDirectory, relativeName, isDirectory: true, out var target, out var missingParents);
        if (error is not null) return new(false, ErrorKey: error);

        var created = new List<string>(missingParents.Count + 1);
        try
        {
            foreach (var directory in missingParents.Append(target))
            {
                if (!WorkspacePaths.ResolveManage(scope.Sandbox, directory, scope.Guards).IsAllowed
                    || File.Exists(directory) || Directory.Exists(directory))
                {
                    RollbackCreatedDirectories(scope, created);
                    return new(false, ErrorKey: File.Exists(directory) || Directory.Exists(directory)
                        ? "WorkspaceNameExists"
                        : "WorkspaceActionRefused");
                }
                FileOperation.CreateDirectoryExclusive(directory);
                created.Add(directory);
            }
            return new(true, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            RollbackCreatedDirectories(scope, created);
            return new(false, ErrorKey: "OperationFailed", Detail: ex.Message);
        }
    }

    /// <summary>Checks whether renaming <paramref name="sourcePath"/> to <paramref name="newName"/> in the same
    /// directory is permitted, returning a localization key if refused. An unchanged name returns null.</summary>
    public static string? ValidateRenameTarget(WorkspaceToolScope scope, string sourcePath, string? newName)
        => PrepareRename(scope, sourcePath, newName, out _, out _, out _, out _);

    public static WorkspaceFileActionResult Rename(WorkspaceToolScope scope, string sourcePath, string newName)
    {
        var error = PrepareRename(scope, sourcePath, newName, out var source, out var destination, out var isDirectory, out var unchanged);
        if (error is not null) return new(false, ErrorKey: error);
        if (unchanged) return new(true, source);

        TextFile.WriteLease? lease = null;
        try
        {
            if (!isDirectory) lease = TextFile.AcquireWrite(source);

            var recheck = PrepareRename(scope, sourcePath, newName, out var checkedSource, out var checkedDest, out var checkedDir, out var checkedUnchanged);
            if (recheck is not null) return new(false, ErrorKey: recheck);
            if (checkedUnchanged) return new(true, checkedSource);

            FileOperation.RenameWithCaseSupport(checkedSource, checkedDest, checkedDir);
            return new(true, checkedDest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(false, ErrorKey: "OperationFailed", Detail: ex.Message);
        }
        finally
        {
            lease?.Dispose();
        }
    }

    public static async Task<FileOperationResult> DeleteAsync(
        WorkspaceToolScope scope,
        string path,
        bool useRecycleBin,
        CancellationToken cancellation = default)
    {
        var resolved = WorkspacePaths.ResolveManage(scope.Sandbox, path, scope.Guards);
        if (!resolved.IsAllowed)
            return new(FileOperationResultKind.Failed, WorkspacePaths.ResultFor(resolved.Verdict, resolved.Display));

        try
        {
            var attributes = File.GetAttributes(resolved.Full);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return new(FileOperationResultKind.Failed, "Refused: links and special files cannot be deleted from the file tree.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(FileOperationResultKind.Succeeded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(FileOperationResultKind.Failed, ex.Message);
        }

        return await FileOperation.DeleteAsync(resolved.Full, useRecycleBin, cancellation).ConfigureAwait(false);
    }

    private static string? PrepareCreate(
        WorkspaceToolScope scope,
        string parentDirectory,
        string? relativeName,
        bool isDirectory,
        out string target,
        out List<string> missingParents)
    {
        target = "";
        missingParents = [];
        var nameError = ValidateRelativeName(relativeName, allowSubpaths: true, out var segments);
        if (nameError is not null) return nameError;

        var parent = WorkspacePaths.ResolveDirectory(scope.Sandbox, parentDirectory, scope.Guards);
        if (!parent.IsAllowed || parent.ReadOnly || WorkspacePaths.IsProtected(parent.Full, scope.Guards))
            return "WorkspaceActionRefused";

        var current = parent.Full;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (File.Exists(current)) return "WorkspaceNameExists";
            if (Directory.Exists(current))
            {
                var existing = WorkspacePaths.ResolveDirectory(scope.Sandbox, current, scope.Guards);
                if (!existing.IsAllowed || existing.ReadOnly || WorkspacePaths.IsProtected(existing.Full, scope.Guards))
                    return "WorkspaceActionRefused";
                continue;
            }
            var allowedParent = WorkspacePaths.ResolveManage(scope.Sandbox, current, scope.Guards);
            if (!allowedParent.IsAllowed) return "WorkspaceActionRefused";
            missingParents.Add(allowedParent.Full);
        }

        var candidate = Path.Combine(current, segments[^1]);
        var managed = WorkspacePaths.ResolveManage(scope.Sandbox, candidate, scope.Guards);
        if (!managed.IsAllowed) return "WorkspaceActionRefused";
        if (!isDirectory && !WorkspacePaths.ResolveWrite(scope.Sandbox, candidate, scope.Guards).IsAllowed)
            return "WorkspaceActionRefused";
        if (File.Exists(managed.Full) || Directory.Exists(managed.Full))
            return "WorkspaceNameExists";

        target = managed.Full;
        return null;
    }

    private static string? PrepareRename(
        WorkspaceToolScope scope,
        string sourcePath,
        string? rawNewName,
        out string source,
        out string destination,
        out bool isDirectory,
        out bool unchanged)
    {
        source = "";
        destination = "";
        isDirectory = false;
        unchanged = false;

        var nameError = ValidateRelativeName(rawNewName, allowSubpaths: false, out var segments);
        if (nameError is not null) return nameError;

        var src = WorkspacePaths.ResolveManage(scope.Sandbox, sourcePath, scope.Guards);
        if (!src.IsAllowed) return "WorkspaceActionRefused";
        if (!File.Exists(src.Full) && !Directory.Exists(src.Full)) return "WorkspaceEntryMissing";

        try
        {
            var attributes = File.GetAttributes(src.Full);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return "WorkspaceActionRefused";
            isDirectory = (attributes & FileAttributes.Directory) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "WorkspaceActionRefused";
        }

        var parent = Path.GetDirectoryName(src.Full);
        if (string.IsNullOrEmpty(parent)) return "WorkspaceActionRefused";

        var candidate = Path.Combine(parent, segments[0]);
        var dst = WorkspacePaths.ResolveManage(scope.Sandbox, candidate, scope.Guards);
        if (!dst.IsAllowed) return "WorkspaceActionRefused";

        source = src.Full;
        destination = dst.Full;
        if (string.Equals(source, destination, StringComparison.Ordinal))
        {
            unchanged = true;
            return null;
        }

        if (File.Exists(destination) || Directory.Exists(destination))
        {
            // A case-only rename on Windows/macOS refers to the same directory entry unless an exact match exists.
            if (!string.Equals(source, destination, PathComparison) || FileOperation.ExistsExact(destination))
                return "WorkspaceNameExists";
        }

        return null;
    }

    private static void RollbackCreatedDirectories(WorkspaceToolScope scope, List<string> created)
    {
        for (var i = created.Count - 1; i >= 0; i--)
        {
            try
            {
                if (WorkspacePaths.ResolveManage(scope.Sandbox, created[i], scope.Guards).IsAllowed)
                    Directory.Delete(created[i], false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
