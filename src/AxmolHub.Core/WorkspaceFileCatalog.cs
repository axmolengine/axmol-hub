using System.Security;

namespace AxmolHub.Core;

/// <summary>A lazily built search index of non-ignored workspace files for the file filter and command palette.
/// Git supplies tracked and non-ignored names in a single stage query; the non-Git fallback prunes local ignore
/// rules while walking.</summary>
public sealed class WorkspaceFileCatalog
{
    private readonly WorkspaceToolScope _scope;
    private readonly string _root;
    private readonly IReadOnlyList<string>? _gitFiles;
    private readonly WorkspaceIgnoreRules _ignore;
    private readonly object _gate = new();
    private Task<IReadOnlyList<WorkspaceDirectoryEntry>>? _files;
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private WorkspaceFileCatalog(WorkspaceToolScope scope, string root, IReadOnlyList<string>? gitFiles)
    {
        _scope = scope;
        _root = root;
        _gitFiles = gitFiles;
        _ignore = new(scope, root);
    }

    public static async Task<WorkspaceFileCatalog> CreateAsync(WorkspaceToolScope scope, string root,
        CancellationToken cancellation = default)
    {
        root = Path.GetFullPath(Path.TrimEndingDirectorySeparator(root));
        var resolved = WorkspacePaths.ResolveDirectory(scope.Sandbox, root, scope.Guards);
        if (!resolved.IsAllowed) return new(scope, root, null) { Error = resolved.Verdict.ToString() };
        var runner = new ProcessRunner(_ => { });
        var seenRepos = new HashSet<string>(PathComparer) { root };
        var gitFiles = await CollectGitFilesAsync(scope, runner, root, seenRepos, cancellation).ConfigureAwait(false);
        return new(scope, root, gitFiles);
    }

    private static async Task<List<string>?> CollectGitFilesAsync(WorkspaceToolScope scope, ProcessRunner runner,
        string root, HashSet<string> seenRepos, CancellationToken cancellation)
    {
        var index = await WorkspaceGitFiles.ReadIndexAsync(scope, runner, root, cancellation).ConfigureAwait(false);
        if (index is null) return null;

        var collected = new List<string>(index.Files.Count);
        foreach (var name in index.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            collected.Add(Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar))));
        }

        // Submodules appear as mode 160000 gitlinks and evaluate ignore rules inside their own repository.
        foreach (var submodule in index.Submodules)
        {
            cancellation.ThrowIfCancellationRequested();
            var subPath = Path.GetFullPath(Path.Combine(root, submodule.Replace('/', Path.DirectorySeparatorChar)));
            if (!seenRepos.Add(subPath)) continue;
            if (!WorkspacePaths.ResolveDirectory(scope.Sandbox, subPath, scope.Guards).IsAllowed) continue;

            var subGit = Path.Combine(subPath, ".git");
            List<string>? nested = Directory.Exists(subGit) || File.Exists(subGit)
                ? await CollectGitFilesAsync(scope, runner, subPath, seenRepos, cancellation).ConfigureAwait(false)
                : null;
            if (nested is not null)
            {
                collected.AddRange(nested);
                continue;
            }

            foreach (var entry in WalkNonIgnoredFiles(scope, subPath, new(scope, subPath), cancellation))
                collected.Add(entry.Path);
        }

        return collected;
    }

    private static List<WorkspaceDirectoryEntry> WalkNonIgnoredFiles(WorkspaceToolScope scope, string root,
        WorkspaceIgnoreRules ignore, CancellationToken cancellation)
    {
        var files = new List<WorkspaceDirectoryEntry>();
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var directory))
        {
            cancellation.ThrowIfCancellationRequested();
            var listing = WorkspaceDirectoryReader.Read(scope, directory, cancellation,
                isIgnored: ignore.ForDirectory(directory));
            foreach (var entry in listing.Entries)
            {
                if (entry.IsIgnored) continue;
                if (entry.IsDirectory) pending.Enqueue(entry.Path);
                else files.Add(entry);
            }
        }
        return files;
    }

    public string? Error { get; private init; }

    public Task<IReadOnlyList<WorkspaceDirectoryEntry>> FilesAsync(CancellationToken lifetime)
    {
        lock (_gate) return _files ??= Task.Run(() =>
        {
            List<WorkspaceDirectoryEntry> files;
            if (_gitFiles is not null)
            {
                files = new List<WorkspaceDirectoryEntry>(_gitFiles.Count);
                var seen = new HashSet<string>(PathComparer);
                var allowedDirs = new Dictionary<string, bool>(PathComparer) { [_root] = true };

                bool IsDirectoryAllowed(string directory)
                {
                    if (allowedDirs.TryGetValue(directory, out var cached)) return cached;
                    var parent = Path.GetDirectoryName(directory);
                    if (parent is not null && !PathComparer.Equals(directory, _root) && !IsDirectoryAllowed(parent))
                    {
                        allowedDirs[directory] = false;
                        return false;
                    }
                    var allowed = WorkspacePaths.ResolveDirectory(_scope.Sandbox, directory, _scope.Guards).IsAllowed;
                    allowedDirs[directory] = allowed;
                    return allowed;
                }

                foreach (var path in _gitFiles)
                {
                    lifetime.ThrowIfCancellationRequested();
                    if (!seen.Add(path)) continue;
                    var parent = Path.GetDirectoryName(path);
                    if (parent is null || !IsDirectoryAllowed(parent)) continue;
                    FileAttributes attributes;
                    try
                    {
                        attributes = new FileInfo(path).Attributes;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
                    {
                        continue;
                    }
                    if (attributes == (FileAttributes)(-1) || (attributes & FileAttributes.Directory) != 0) continue;
                    if (!WorkspacePaths.IsAllowedChild(_scope.Sandbox, path, isDirectory: false, attributes, _scope.Guards))
                        continue;
                    files.Add(new(Path.GetFileName(path), path, false));
                }
            }
            else
            {
                files = WalkNonIgnoredFiles(_scope, _root, _ignore, lifetime);
            }

            return (IReadOnlyList<WorkspaceDirectoryEntry>)files
                .OrderBy(entry => Path.GetRelativePath(_root, entry.Path).Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        }, lifetime);
    }

    public static WorkspaceFileSearch Search(IReadOnlyList<WorkspaceDirectoryEntry> files, string query,
        CancellationToken cancellation = default, int limit = 200)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        var found = new List<WorkspaceDirectoryEntry>();
        foreach (var entry in files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            if (found.Count == limit) return new(found, null, true);
            found.Add(entry);
        }
        return new(found, null, false);
    }

    /// <summary>
    /// Ranked fuzzy/path search for the command palette. Matches filename prefixes, word boundaries,
    /// relative-path multi-token queries (e.g. <c>views/glob</c>), and filename subsequences (e.g. <c>mwc</c>).
    /// </summary>
    public static WorkspaceRankedFileSearch SearchRanked(
        IReadOnlyList<WorkspaceDirectoryEntry> files,
        string root,
        string rawQuery,
        CancellationToken cancellation = default,
        int limit = 50)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        var trimmed = (rawQuery ?? "").Trim();
        if (trimmed.Length == 0)
        {
            var take = Math.Min(limit, files.Count);
            var slice = new WorkspaceRankedFileMatch[take];
            for (var i = 0; i < take; i++)
            {
                var entry = files[i];
                var rel = NormalizeRelativePath(root, entry.Path);
                slice[i] = new WorkspaceRankedFileMatch(entry.Name, entry.Path, rel, ParentDirectory(rel), 0);
            }
            return new WorkspaceRankedFileSearch(slice, files.Count);
        }

        var tokens = trimmed
            .Replace('\\', '/')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return new WorkspaceRankedFileSearch([], 0);

        var scored = new List<(WorkspaceRankedFileMatch Match, int Order)>();
        for (var i = 0; i < files.Count; i++)
        {
            if ((i & 63) == 0) cancellation.ThrowIfCancellationRequested();
            var entry = files[i];
            var rel = NormalizeRelativePath(root, entry.Path);
            var score = ScoreFile(entry.Name, rel, tokens);
            if (score <= 0) continue;
            scored.Add((new WorkspaceRankedFileMatch(entry.Name, entry.Path, rel, ParentDirectory(rel), score), i));
        }

        if (scored.Count == 0) return new WorkspaceRankedFileSearch([], 0);

        var ordered = scored
            .OrderByDescending(item => item.Match.Score)
            .ThenBy(item => item.Match.RelativePath.Length)
            .ThenBy(item => item.Order)
            .Take(limit)
            .Select(item => item.Match)
            .ToArray();

        return new WorkspaceRankedFileSearch(ordered, scored.Count);
    }

    private static int ScoreFile(string name, string relativePath, string[] tokens)
    {
        var total = 0;
        foreach (var token in tokens)
        {
            var tokenScore = ScoreFileToken(name, relativePath, token);
            if (tokenScore <= 0) return 0;
            total += tokenScore;
        }
        return total;
    }

    private static int ScoreFileToken(string name, string relativePath, string token)
    {
        var hasSlash = token.Contains('/');
        if (!hasSlash)
        {
            if (name.Equals(token, StringComparison.OrdinalIgnoreCase)) return 140;
            if (name.StartsWith(token, StringComparison.OrdinalIgnoreCase)) return 115;
            if (ContainsBoundary(name, token)) return 95;
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase)) return 80;
        }

        if (relativePath.StartsWith(token, StringComparison.OrdinalIgnoreCase)) return 75;
        if (ContainsBoundary(relativePath, token)) return 65;
        if (relativePath.Contains(token, StringComparison.OrdinalIgnoreCase)) return 55;

        if (!hasSlash && token.Length >= 2)
        {
            var fuzzyName = ScoreSubsequence(name, token);
            if (fuzzyName > 0) return 30 + fuzzyName;
        }

        if (token.Length >= 3)
        {
            var fuzzyPath = ScoreSubsequence(relativePath, token);
            if (fuzzyPath > 0) return 15 + fuzzyPath;
        }

        return 0;
    }

    private static bool ContainsBoundary(string text, string token)
    {
        var at = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        while (at >= 0)
        {
            if (at == 0) return true;
            var prev = text[at - 1];
            if (!char.IsLetterOrDigit(prev) || (char.IsLower(prev) && char.IsUpper(text[at])))
                return true;
            at = text.IndexOf(token, at + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static int ScoreSubsequence(string text, string pattern)
    {
        var pi = 0;
        var score = 0;
        var consecutive = 0;
        for (var ti = 0; ti < text.Length && pi < pattern.Length; ti++)
        {
            if (char.ToUpperInvariant(text[ti]) == char.ToUpperInvariant(pattern[pi]))
            {
                consecutive++;
                score += consecutive >= 2 ? 4 : 1;
                if (ti == 0 || !char.IsLetterOrDigit(text[ti - 1])
                    || (char.IsLower(text[ti - 1]) && char.IsUpper(text[ti])))
                {
                    score += 5;
                }
                pi++;
            }
            else
            {
                consecutive = 0;
            }
        }

        return pi == pattern.Length ? Math.Min(score, 40) : 0;
    }

    private static string NormalizeRelativePath(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        return relative.Replace('\\', '/');
    }

    private static string ParentDirectory(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash > 0 ? relativePath[..slash] : "";
    }
}

public sealed record WorkspaceRankedFileMatch(
    string Name,
    string FullPath,
    string RelativePath,
    string DirectoryLabel,
    int Score);

public sealed record WorkspaceRankedFileSearch(
    IReadOnlyList<WorkspaceRankedFileMatch> Matches,
    int TotalMatches);
