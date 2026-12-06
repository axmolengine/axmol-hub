namespace AxmolHub.Core;

/// <summary>A structured, single-level listing for the workspace browser. Every child goes through the same
/// sandbox authorization as the text tools; enumeration never follows links or opens a protected subtree.</summary>
public sealed record WorkspaceDirectoryEntry(string Name, string Path, bool IsDirectory, bool IsIgnored = false);
public sealed record WorkspaceDirectoryListing(IReadOnlyList<WorkspaceDirectoryEntry> Entries, string? Error);
public sealed record WorkspaceFileSearch(IReadOnlyList<WorkspaceDirectoryEntry> Entries, string? Error, bool Truncated);

public static class WorkspaceDirectoryReader
{
    private static readonly EnumerationOptions DirectEntries = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = true,
    };

    public static WorkspaceDirectoryListing Read(WorkspaceToolScope scope, string path,
        CancellationToken cancellationToken = default, Func<string, bool, bool>? isIgnored = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = WorkspacePaths.ResolveDirectory(scope.Sandbox, path, scope.Guards);
        if (!directory.IsAllowed) return new([], directory.Verdict.ToString());
        try
        {
            var entries = new List<WorkspaceDirectoryEntry>();
            foreach (var info in new DirectoryInfo(directory.Full).EnumerateFileSystemInfos("*", DirectEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = info.Attributes;
                if (attributes == (FileAttributes)(-1)) continue;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                var fullPath = Path.TrimEndingDirectorySeparator(info.FullName);
                if (!WorkspacePaths.IsAllowedChild(scope.Sandbox, fullPath, isDirectory, attributes, scope.Guards))
                    continue;
                var ignored = isIgnored?.Invoke(fullPath, isDirectory) == true;
                entries.Add(new(info.Name, fullPath, isDirectory, ignored));
            }
            return new(entries.OrderByDescending(entry => entry.IsDirectory)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToArray(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new([], ex.Message);
        }
    }
}
