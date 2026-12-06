using System.Text;

namespace AxmolHub.Core;

public sealed record WorkspaceGitIndex(IReadOnlyList<string> Files, IReadOnlyList<string> Submodules);

/// <summary>The native Git view of a working directory, shared by the map and file search catalog. Null is a failed
/// read; an empty list is a valid answer. Raw NUL output preserves filenames without logging every path.</summary>
public static class WorkspaceGitFiles
{
    public static Task<IReadOnlyList<string>?> ReadAsync(WorkspaceToolScope scope, ProcessRunner runner,
        string root, CancellationToken cancellation = default)
        => RunLsFilesAsync(scope, runner, root, includeStage: false, cancellation);

    /// <summary>Reads tracked non-symlink files, non-ignored untracked files, and tracked submodules (mode 160000)
    /// in a single Git invocation so callers never need to stat every file to locate submodules.</summary>
    public static async Task<WorkspaceGitIndex?> ReadIndexAsync(WorkspaceToolScope scope, ProcessRunner runner,
        string root, CancellationToken cancellation = default)
    {
        var records = await RunLsFilesAsync(scope, runner, root, includeStage: true, cancellation)
            .ConfigureAwait(false);
        if (records is null) return null;

        var files = new List<string>(records.Count);
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        var submodules = new List<string>();
        var seenSubmodules = new HashSet<string>(StringComparer.Ordinal);

        foreach (var record in records)
        {
            cancellation.ThrowIfCancellationRequested();
            if (TryParseStageEntry(record, out var mode, out var path))
            {
                if (path.Length == 0) continue;
                if (mode == "160000")
                {
                    if (seenSubmodules.Add(path)) submodules.Add(path);
                }
                else if (mode != "120000")
                {
                    if (seenFiles.Add(path)) files.Add(path);
                }
            }
            else if (record.Length > 0 && seenFiles.Add(record))
            {
                files.Add(record);
            }
        }

        return new(files, submodules);
    }

    private static async Task<IReadOnlyList<string>?> RunLsFilesAsync(WorkspaceToolScope scope, ProcessRunner runner,
        string root, bool includeStage, CancellationToken cancellation)
    {
        if (CommandShells.Resolve("git") is not { } git) return null;
        try
        {
            var arguments = new List<string>
            {
                "-c", "core.quotepath=false", "-c", "core.fsmonitor=false", "--no-optional-locks", "--no-pager",
                "ls-files", "--cached", "--others", "--exclude-standard", "-z",
            };
            if (includeStage) arguments.Add("--stage");
            var raw = new RawStdoutCapture(32 * 1024 * 1024);
            var result = await runner.RunAsync(git, arguments, root, cancellation: cancellation,
                timeout: GitRepository.ReadIdleTimeout, sensitiveValues: scope.SensitiveValues, rawStdout: raw)
                .ConfigureAwait(false);
            if (result.ExitCode != 0 || raw.Truncated) return null;
            return GitRepository.SplitNulFields(Encoding.UTF8.GetString(raw.Bytes()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static bool TryParseStageEntry(string record, out string mode, out string path)
    {
        mode = "";
        path = "";
        var tab = record.IndexOf('\t');
        // Stage header format: "<6-digit octal mode> <40- or 64-char hex oid> <stage 0-3>\t<path>".
        if (tab is not (49 or 73) || record[6] != ' ' || record[tab - 2] != ' '
            || record[tab - 1] is < '0' or > '3')
            return false;

        for (var i = 0; i < 6; i++)
            if (record[i] is < '0' or > '7') return false;
        for (var i = 7; i < tab - 2; i++)
            if (!char.IsAsciiHexDigit(record[i])) return false;

        mode = record[..6];
        path = record[(tab + 1)..];
        return true;
    }
}
