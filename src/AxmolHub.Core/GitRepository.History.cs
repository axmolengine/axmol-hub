using System.Globalization;
using System.Text;

namespace AxmolHub.Core;

/// <summary>Which starting revisions a commit history query walks.</summary>
public enum GitHistoryRefScope { Auto, All, SpecificRef }

/// <summary>Visual category of a ref decoration attached to a commit.</summary>
public enum GitRefBadgeKind { HeadBranch, HeadDetached, LocalBranch, RemoteBranch, Tag }

/// <summary>A single branch, remote, or tag badge displayed on a commit row.</summary>
public sealed record GitRefBadge(string Name, GitRefBadgeKind Kind);

/// <summary>One commit returned by <see cref="GitRepository.ReadCommitHistoryAsync"/>.</summary>
public sealed record GitHistoryCommit(
    string Id,
    string ShortId,
    IReadOnlyList<string> Parents,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthoredAt,
    DateTimeOffset CommittedAt,
    string Subject,
    string Body,
    IReadOnlyList<GitRefBadge> Refs)
{
    public bool IsMerge => Parents.Count > 1;
    public bool IsHead => Refs.Any(r => r.Kind is GitRefBadgeKind.HeadBranch or GitRefBadgeKind.HeadDetached);
}

/// <summary>Parameters for one paginated <c>git log</c> request.</summary>
public sealed record GitCommitHistoryQuery(
    int Skip = 0,
    int PageSize = 100,
    GitHistoryRefScope RefScope = GitHistoryRefScope.Auto,
    string? SpecificRef = null,
    bool FirstParentOnly = false,
    string? Search = null);

/// <summary>One page of commit history, with <see cref="HasMore"/> probed via <c>pageSize + 1</c>.</summary>
public sealed record GitCommitHistoryPage(
    GitCommitListOutcome Outcome,
    string? Root,
    IReadOnlyList<GitHistoryCommit> Commits,
    bool HasMore,
    string? Detail)
{
    /// <summary>Number of commits consumed from git's raw page so an exact-SHA prepend never skews <c>--skip</c>.</summary>
    public int RawCount { get; init; }
    public bool IsReadable => Outcome == GitCommitListOutcome.Ok;
    public static GitCommitHistoryPage Stopped(GitCommitListOutcome outcome, string? detail = null)
        => new(outcome, null, [], false, detail);
}

/// <summary>One curved or straight lane edge inside a graph cell.</summary>
public readonly record struct GitGraphEdge(int FromLane, int ToLane, int ColorIndex);

/// <summary>A continuing vertical lane rail that passes through a row without stopping at its commit node.</summary>
public readonly record struct GitGraphPassThrough(int Lane, int ColorIndex);

/// <summary>Precomputed lane drawing instructions for a single commit row.</summary>
public sealed record GitGraphRow(
    int CommitLane,
    int CommitColorIndex,
    int LaneCount,
    bool IsHead,
    bool IsMerge,
    IReadOnlyList<GitGraphEdge> Incoming,
    IReadOnlyList<GitGraphEdge> Outgoing,
    IReadOnlyList<GitGraphPassThrough> PassThrough);

/// <summary>
/// Stateful incremental commit graph lane allocator. Appending commits page-by-page yields the same layout
/// as a single pass without re-scanning earlier pages; visible lanes are capped for narrow columns.
/// </summary>
public sealed class GitGraphLayout
{
    public const int MaxVisibleLanes = 8;
    private readonly List<string?> _lanes = [];
    private readonly List<int> _colors = [];
    private int _nextColor;

    public void Reset()
    {
        _lanes.Clear();
        _colors.Clear();
        _nextColor = 0;
    }

    public GitGraphRow Append(GitHistoryCommit commit)
    {
        var incoming = new List<GitGraphEdge>();
        var outgoing = new List<GitGraphEdge>();
        var passThrough = new List<GitGraphPassThrough>();
        var seenPass = new HashSet<int>();
        var maxLane = 0;

        int Track(int lane)
        {
            var clamped = Math.Min(lane, MaxVisibleLanes - 1);
            if (clamped > maxLane) maxLane = clamped;
            return clamped;
        }

        var matching = new List<int>();
        for (var i = 0; i < _lanes.Count; i++)
            if (string.Equals(_lanes[i], commit.Id, StringComparison.Ordinal)) matching.Add(i);

        int rawLane, commitColor;
        if (matching.Count > 0)
        {
            rawLane = matching[0];
            commitColor = _colors[rawLane];
            var to = Track(rawLane);
            incoming.Add(new(to, to, commitColor));
            for (var m = 1; m < matching.Count; m++)
            {
                incoming.Add(new(Track(matching[m]), to, _colors[matching[m]]));
                _lanes[matching[m]] = null;
            }
        }
        else
        {
            rawLane = AllocateLane();
            commitColor = _nextColor++;
            _lanes[rawLane] = commit.Id;
            _colors[rawLane] = commitColor;
        }

        var visibleLane = Track(rawLane);
        for (var i = 0; i < _lanes.Count; i++)
        {
            if (i == rawLane || _lanes[i] is null) continue;
            var visible = Track(i);
            if (seenPass.Add(visible)) passThrough.Add(new(visible, _colors[i]));
        }

        if (commit.Parents.Count == 0)
        {
            _lanes[rawLane] = null;
        }
        else
        {
            ConnectParent(commit.Parents[0], isFirst: true);
            for (var p = 1; p < commit.Parents.Count; p++) ConnectParent(commit.Parents[p], isFirst: false);
        }

        void ConnectParent(string parentId, bool isFirst)
        {
            var existing = FindParentLane(parentId, isFirst ? rawLane : -1);
            if (existing >= 0)
            {
                outgoing.Add(new(visibleLane, Track(existing), isFirst ? commitColor : _colors[existing]));
                if (isFirst) _lanes[rawLane] = null;
            }
            else if (isFirst)
            {
                _lanes[rawLane] = parentId;
                outgoing.Add(new(visibleLane, visibleLane, commitColor));
            }
            else
            {
                var slot = AllocateLane();
                var color = _nextColor++;
                _lanes[slot] = parentId;
                _colors[slot] = color;
                outgoing.Add(new(visibleLane, Track(slot), color));
            }
        }

        while (_lanes.Count > 0 && _lanes[^1] is null)
        {
            _lanes.RemoveAt(_lanes.Count - 1);
            _colors.RemoveAt(_colors.Count - 1);
        }

        return new(visibleLane, commitColor, Math.Clamp(maxLane + 1, 1, MaxVisibleLanes),
            commit.IsHead, commit.IsMerge, incoming, outgoing, passThrough);
    }

    private int AllocateLane()
    {
        for (var i = 0; i < _lanes.Count; i++)
            if (_lanes[i] is null) return i;
        _lanes.Add(null);
        _colors.Add(0);
        return _lanes.Count - 1;
    }

    private int FindParentLane(string parentId, int excludeLane)
    {
        for (var i = 0; i < _lanes.Count; i++)
            if (i != excludeLane && string.Equals(_lanes[i], parentId, StringComparison.Ordinal)) return i;
        return -1;
    }
}

/// <summary>One node inside a compressed directory tree of changed files.</summary>
public sealed record GitChangedTreeNode(
    string Name, string FullPath, bool IsDirectory, GitChangedPath? File, IReadOnlyList<GitChangedTreeNode> Children);

/// <summary>Converts a flat list of changed paths into a sorted directory tree with compressed single-child folders.</summary>
public static class GitChangedPathTree
{
    private sealed class MutableNode(string name, string fullPath)
    {
        public string Name { get; } = name;
        public string FullPath { get; } = fullPath;
        public Dictionary<string, MutableNode> Dirs { get; } = new(StringComparer.Ordinal);
        public List<GitChangedPath> Files { get; } = [];
    }

    public static IReadOnlyList<GitChangedTreeNode> Build(IReadOnlyList<GitChangedPath> paths)
    {
        var root = new MutableNode("", "");
        foreach (var path in paths)
        {
            var normalized = path.RelativePath.Replace('\\', '/').Trim('/');
            if (normalized.Length == 0) continue;
            var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            var prefix = new StringBuilder();
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (prefix.Length > 0) prefix.Append('/');
                prefix.Append(parts[i]);
                if (!current.Dirs.TryGetValue(parts[i], out var child))
                    current.Dirs[parts[i]] = child = new(parts[i], prefix.ToString());
                current = child;
            }
            current.Files.Add(path);
        }
        return Finalize(root);
    }

    private static IReadOnlyList<GitChangedTreeNode> Finalize(MutableNode node)
    {
        var result = new List<GitChangedTreeNode>(node.Dirs.Count + node.Files.Count);
        foreach (var dir in node.Dirs.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            var current = dir;
            var label = current.Name;
            while (current.Dirs.Count == 1 && current.Files.Count == 0)
            {
                current = current.Dirs.Values.First();
                label += " / " + current.Name;
            }
            result.Add(new(label, current.FullPath, true, null, Finalize(current)));
        }
        foreach (var file in node.Files.OrderBy(f => Path.GetFileName(f.RelativePath.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase))
            result.Add(new(Path.GetFileName(file.RelativePath.Replace('\\', '/')), file.RelativePath, false, file, []));
        return result;
    }
}

public static partial class GitRepository
{
    private const int HistoryMaxRawBytes = 4 * 1024 * 1024;
    private const string HistoryFormat =
        "--format=%H\u001f%h\u001f%P\u001f%an\u001f%ae\u001f%at\u001f%ct\u001f%D\u001f%s\u001f%b";

    /// <summary>
    /// Reads one page of repository commit history without <c>--topo-order</c> so initial rendering stays
    /// O(pageSize) even on repositories with tens of thousands of commits.
    /// </summary>
    public static async Task<GitCommitHistoryPage> ReadCommitHistoryAsync(
        string? workspaceRoot, GitCommitHistoryQuery query, ProcessRunner runner,
        IReadOnlyList<string>? sensitiveValues = null, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return GitCommitHistoryPage.Stopped(GitCommitListOutcome.NoWorkspace);
        if (CommandShells.Resolve("git") is not { } git) return GitCommitHistoryPage.Stopped(GitCommitListOutcome.GitMissing);
        var workspace = Path.GetFullPath(workspaceRoot);
        if (!Directory.Exists(workspace)) return GitCommitHistoryPage.Stopped(GitCommitListOutcome.NoWorkspace, workspace);

        var pageSize = Math.Clamp(query.PageSize, 1, 500);
        var skip = Math.Max(0, query.Skip);
        try
        {
            var root = await ReadToplevelAsync(git, runner, workspace, sensitiveValues, cancellation).ConfigureAwait(false);
            if (root is null)
            {
                var probe = await runner.RunAsync(git, ["rev-parse", "--verify", "--quiet", "HEAD"], workspace,
                    timeout: ReadIdleTimeout, sensitiveValues: sensitiveValues, cancellation: cancellation).ConfigureAwait(false);
                return GitCommitHistoryPage.Stopped(
                    await ClassifyAsync(git, runner, workspace, probe, sensitiveValues, cancellation).ConfigureAwait(false),
                    FirstText(probe.Error, probe.Output));
            }

            var revisions = new List<string>();
            if (query.RefScope == GitHistoryRefScope.All)
            {
                revisions.Add("--all");
            }
            else if (query.RefScope == GitHistoryRefScope.SpecificRef)
            {
                var spec = (query.SpecificRef ?? "").Trim();
                if (spec.Length == 0) return GitCommitHistoryPage.Stopped(GitCommitListOutcome.Failed, "No branch or ref was selected.");
                var oid = await ResolveCommitOidAsync(git, runner, root, spec, sensitiveValues, cancellation).ConfigureAwait(false);
                if (oid is null) return GitCommitHistoryPage.Stopped(GitCommitListOutcome.Failed, "The selected branch or ref could not be resolved.");
                revisions.Add(oid);
            }
            else
            {
                var headOid = await ResolveCommitOidAsync(git, runner, root, "HEAD", sensitiveValues, cancellation).ConfigureAwait(false);
                if (headOid is null) return new(GitCommitListOutcome.NoCommits, root, [], false, null);
                revisions.Add(headOid);
                var branch = await ReadBranchNameAsync(git, runner, root, sensitiveValues, cancellation).ConfigureAwait(false);
                if (await ResolveUpstreamAsync(git, runner, root, branch, sensitiveValues, cancellation).ConfigureAwait(false) is { Length: > 0 } upstream
                    && await ResolveCommitOidAsync(git, runner, root, upstream, sensitiveValues, cancellation).ConfigureAwait(false) is { } upOid
                    && upOid != headOid)
                    revisions.Add(upOid);
            }

            var search = (query.Search ?? "").Trim();
            string? grepFilter = null, authorFilter = null, fileFilter = null;
            GitHistoryCommit? exactSha = null;
            if (search.StartsWith("author:", StringComparison.OrdinalIgnoreCase))
            {
                var value = search["author:".Length..].Trim();
                if (value.Length > 0) authorFilter = value;
            }
            else if (search.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                var value = search["file:".Length..].Trim().Replace('\\', '/');
                if (value.Length > 0)
                {
                    if (value.Contains('\0') || FullPathInside(root, value) is null)
                        return new(GitCommitListOutcome.Ok, root, [], false, null);
                    fileFilter = value;
                }
            }
            else if (search.Length > 0)
            {
                grepFilter = search;
                if (skip == 0 && search.Length is >= 4 and <= 64 && search.All(Uri.IsHexDigit)
                    && await ResolveCommitOidAsync(git, runner, root, search, sensitiveValues, cancellation).ConfigureAwait(false) is { } oid)
                    exactSha = (await RunHistoryLogAsync(git, runner, root, ["-n", "1", oid, "--"], 1024 * 1024, sensitiveValues, cancellation).ConfigureAwait(false)).Commits.FirstOrDefault();
            }

            var args = new List<string> { "-n", (pageSize + 1).ToString(CultureInfo.InvariantCulture) };
            if (skip > 0) args.Add("--skip=" + skip.ToString(CultureInfo.InvariantCulture));
            if (query.FirstParentOnly) args.Add("--first-parent");
            if (grepFilter is not null) args.AddRange(["--grep=" + grepFilter, "--regexp-ignore-case", "--fixed-strings"]);
            if (authorFilter is not null) args.AddRange(["--author=" + authorFilter, "--regexp-ignore-case", "--fixed-strings"]);
            args.AddRange(revisions);
            args.Add("--");
            if (fileFilter is not null) args.Add(fileFilter);

            var (ok, parsed, truncated, error) = await RunHistoryLogAsync(git, runner, root, args, HistoryMaxRawBytes, sensitiveValues, cancellation).ConfigureAwait(false);
            if (!ok)
            {
                if (error?.Contains("does not have any commits yet", StringComparison.OrdinalIgnoreCase) == true)
                    return new(GitCommitListOutcome.NoCommits, root, [], false, null);
                if (exactSha is not null) return new(GitCommitListOutcome.Ok, root, [exactSha], false, null);
                return new(GitCommitListOutcome.Failed, root, [], false, error);
            }

            var commits = new List<GitHistoryCommit>(pageSize);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (exactSha is not null && seen.Add(exactSha.Id)) commits.Add(exactSha);
            var consumed = 0;
            for (var i = 0; i < parsed.Count && commits.Count < pageSize; i++)
            {
                consumed = i + 1;
                if (seen.Add(parsed[i].Id)) commits.Add(parsed[i]);
            }
            var hasMore = truncated || parsed.Count > consumed;

            return new(GitCommitListOutcome.Ok, root, commits, hasMore, null) { RawCount = consumed };
        }
        catch (OperationCanceledException) { throw; }
        catch (IdleTimeoutException stalled) { return GitCommitHistoryPage.Stopped(GitCommitListOutcome.Failed, Stalled(stalled)); }
        catch (Exception ex) { return GitCommitHistoryPage.Stopped(GitCommitListOutcome.Failed, ex.Message); }
    }

    private static async Task<string?> ResolveCommitOidAsync(string git, ProcessRunner runner, string root,
        string revSpec, IReadOnlyList<string>? sensitiveValues, CancellationToken cancellation)
    {
        var result = await runner.RunAsync(git, ["rev-parse", "--verify", "--quiet", "--end-of-options", revSpec + "^{commit}"],
            root, timeout: ReadIdleTimeout, sensitiveValues: sensitiveValues, cancellation: cancellation).ConfigureAwait(false);
        var oid = result.Output.Trim();
        return result.ExitCode == 0 && oid.Length is 40 or 64 ? oid : null;
    }

    private static async Task<(bool Ok, List<GitHistoryCommit> Commits, bool Truncated, string? Error)> RunHistoryLogAsync(
        string git, ProcessRunner runner, string root, IEnumerable<string> tailArgs, int maxBytes,
        IReadOnlyList<string>? sensitiveValues, CancellationToken cancellation)
    {
        var args = new List<string>(BaseArguments) { "log", "--decorate=full", "-z", HistoryFormat };
        args.AddRange(tailArgs);
        var raw = new RawStdoutCapture(maxBytes);
        var log = await runner.RunAsync(git, args, root, timeout: ReadIdleTimeout,
            sensitiveValues: sensitiveValues, cancellation: cancellation, rawStdout: raw).ConfigureAwait(false);
        if (log.ExitCode != 0)
            return (false, [], false, FirstText(log.Error, log.Output));
        return (true, ParseHistoryOutput(Encoding.UTF8.GetString(raw.Bytes())), raw.Truncated, null);
    }

    private static List<GitHistoryCommit> ParseHistoryOutput(string output)
    {
        var commits = new List<GitHistoryCommit>();
        foreach (var rawRecord in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var record = rawRecord.TrimStart('\r', '\n');
            if (record.Length == 0) continue;
            var f = record.Split(FieldSeparator, 10);
            if (f.Length < 10 || f[0].Length is not (40 or 64)) continue;
            if (!long.TryParse(f[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var authoredSec)
                || !long.TryParse(f[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var committedSec)) continue;
            commits.Add(new(f[0], f[1], f[2].Split(' ', StringSplitOptions.RemoveEmptyEntries), f[3], f[4],
                DateTimeOffset.FromUnixTimeSeconds(authoredSec).ToLocalTime(),
                DateTimeOffset.FromUnixTimeSeconds(committedSec).ToLocalTime(),
                f[8], f[9].TrimEnd('\r', '\n'), ParseDecorations(f[7])));
        }
        return commits;
    }

    private static IReadOnlyList<GitRefBadge> ParseDecorations(string decorations)
    {
        if (string.IsNullOrWhiteSpace(decorations)) return [];
        var badges = new List<GitRefBadge>();
        foreach (var raw in decorations.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            GitRefBadge? badge = raw switch
            {
                "HEAD" => new("HEAD", GitRefBadgeKind.HeadDetached),
                _ when raw.StartsWith("HEAD -> ", StringComparison.Ordinal) => StripPrefix(raw, "HEAD -> ", "refs/heads/", GitRefBadgeKind.HeadBranch),
                _ when raw.StartsWith("tag: ", StringComparison.Ordinal) => StripPrefix(raw, "tag: ", "refs/tags/", GitRefBadgeKind.Tag),
                _ when raw.StartsWith("refs/heads/", StringComparison.Ordinal) => StripPrefix(raw, "refs/heads/", null, GitRefBadgeKind.LocalBranch),
                _ when raw.StartsWith("refs/remotes/", StringComparison.Ordinal) && !raw.Contains(" -> ", StringComparison.Ordinal) && !raw.EndsWith("/HEAD", StringComparison.Ordinal)
                    => StripPrefix(raw, "refs/remotes/", null, GitRefBadgeKind.RemoteBranch),
                _ => null,
            };
            if (badge is not null) badges.Add(badge);
        }
        badges.Sort((a, b) => a.Kind.CompareTo(b.Kind));
        return badges;

        static GitRefBadge? StripPrefix(string value, string p1, string? p2, GitRefBadgeKind kind)
        {
            var s = value[p1.Length..];
            if (p2 is not null && s.StartsWith(p2, StringComparison.Ordinal)) s = s[p2.Length..];
            return s.Length > 0 ? new(s, kind) : null;
        }
    }
}
