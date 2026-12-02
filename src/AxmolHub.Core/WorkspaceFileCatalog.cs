namespace AxmolHub.Core;

/// <summary>A browser's visibility snapshot, with one lazily built filename list. Queries never enumerate disk.
/// Git supplies tracked and nonignored names; the fallback prunes local ignore rules while walking.</summary>
public sealed class WorkspaceFileCatalog
{
    private readonly WorkspaceToolScope _scope;
    private readonly string _root;
    private readonly HashSet<string>? _visible;
    private readonly WorkspaceIgnoreRules _ignore;
    private readonly object _gate = new();
    private Task<IReadOnlyList<WorkspaceDirectoryEntry>>? _files;
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private WorkspaceFileCatalog(WorkspaceToolScope scope, string root, HashSet<string>? visible)
    {
        _scope = scope;
        _root = root;
        _visible = visible;
        _ignore = new(scope, root);
    }

    public static async Task<WorkspaceFileCatalog> CreateAsync(WorkspaceToolScope scope, string root,
        CancellationToken cancellation = default)
    {
        root = Path.GetFullPath(Path.TrimEndingDirectorySeparator(root));
        var resolved = WorkspacePaths.ResolveDirectory(scope.Sandbox, root, scope.Guards);
        if (!resolved.IsAllowed) return new(scope, root, null) { Error = resolved.Verdict.ToString() };
        var runner = new ProcessRunner(_ => { });
        var names = await WorkspaceGitFiles.ReadAsync(scope, runner, root, cancellation).ConfigureAwait(false);
        HashSet<string>? visible = null;
        if (names is not null)
        {
            visible = new(PathComparer) { root };
            // Include empty nonignored directories as well; Git's cached list itself contains only files.
            var directories = await WorkspaceGitFiles.ReadAsync(scope, runner, root, cancellation, directories: true)
                .ConfigureAwait(false);
            foreach (var name in names.Concat(directories ?? []))
            {
                cancellation.ThrowIfCancellationRequested();
                var path = Path.GetFullPath(Path.Combine(root, name.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar)));
                // Preserve each listed path and its ancestors for shallow tree filtering.
                for (var current = path; current is not null && PathComparer.Compare(current, root) != 0;
                    current = Path.GetDirectoryName(current)) visible.Add(current);
            }
            // A tracked directory is a submodule, whose files must use its own ignore rules rather than vanish.
            foreach (var name in names)
            {
                var path = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
                if (!Directory.Exists(path)
                    || !WorkspacePaths.ResolveDirectory(scope.Sandbox, path, scope.Guards).IsAllowed) continue;
                var nested = await CreateAsync(scope, path, cancellation).ConfigureAwait(false);
                var children = nested._visible ?? (await nested.FilesAsync(cancellation).ConfigureAwait(false))
                    .Select(entry => entry.Path).ToHashSet(PathComparer);
                foreach (var child in children)
                    for (var current = child; current is not null && !PathComparer.Equals(current, root);
                        current = Path.GetDirectoryName(current)) visible.Add(current);
            }
        }
        return new(scope, root, visible);
    }

    public string? Error { get; private init; }

    public bool IsVisible(string path, bool directory)
    {
        if (PathComparer.Equals(path, _root)) return true;
        // Paths are checked again by the shallow reader; visibility never grants access.
        lock (_ignore) return _visible?.Contains(path) ?? !_ignore.IsIgnored(path, directory);
    }

    public bool IgnoresChange(string path)
    {
        lock (_ignore) return _visible?.Contains(path) != true && _ignore.IsIgnored(path, Directory.Exists(path));
    }

    public WorkspaceDirectoryListing Read(string directory, CancellationToken cancellation = default)
        => WorkspaceDirectoryReader.Read(_scope, directory, cancellation, IsVisible);

    public Task<IReadOnlyList<WorkspaceDirectoryEntry>> FilesAsync(CancellationToken lifetime)
    {
        lock (_gate) return _files ??= Task.Run(() =>
        {
            var files = new List<WorkspaceDirectoryEntry>();
            if (_visible is not null)
            {
                foreach (var path in _visible)
                {
                    lifetime.ThrowIfCancellationRequested();
                    if (!File.Exists(path)) continue;
                    var resolved = WorkspacePaths.ResolveRead(_scope.Sandbox, path, _scope.Guards);
                    if (resolved.IsAllowed) files.Add(new(Path.GetFileName(path), resolved.Full, false));
                }
            }
            else
            {
                var pending = new Queue<string>();
                pending.Enqueue(_root);
                while (pending.TryDequeue(out var directory))
                {
                    lifetime.ThrowIfCancellationRequested();
                    foreach (var entry in Read(directory, lifetime).Entries)
                        if (entry.IsDirectory) pending.Enqueue(entry.Path);
                        else files.Add(entry);
                }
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
