using System.IO.Compression;
using System.Text.RegularExpressions;

namespace AxmolHub.Core;

public enum RemoteSkillSourceKind { Archive, SkillMarkdown }

public sealed record RemoteSkillTarget(
    RemoteSkillSourceKind Kind,
    string DisplaySource,
    IReadOnlyList<string> CandidateUrls,
    string? SubPath = null,
    string? FallbackSkillId = null);

public sealed record RemoteSkillCandidate(
    string Id,
    string Description,
    string SourceDirectory,
    string SkillMarkdown,
    int FileCount,
    long TotalBytes,
    IReadOnlyList<string> ScriptFiles);

public sealed class RemoteSkillPreview : IDisposable
{
    private readonly string _stagingRoot;
    private int _disposed;

    internal RemoteSkillPreview(string stagingRoot, string displaySource, IReadOnlyList<RemoteSkillCandidate> candidates)
    {
        _stagingRoot = stagingRoot;
        DisplaySource = displaySource;
        Candidates = candidates;
    }

    public string DisplaySource { get; }
    public IReadOnlyList<RemoteSkillCandidate> Candidates { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            SkillStore.TryDeleteDirectory(_stagingRoot);
    }
}

public sealed record RemoteSkillFetchResult(RemoteSkillPreview? Preview, string? Error)
{
    public bool Succeeded => Preview is not null && string.IsNullOrEmpty(Error);
}

/// <summary>
/// Fetches and inspects remote Agent Skills from HTTPS URLs or GitHub repository shorthands,
/// staging candidates in an isolated temp folder for review before delegating install to <see cref="SkillStore"/>.
/// </summary>
public static partial class SkillRemoteInstaller
{
    // Repository archives (such as multi-skill monorepos) can be larger than one skill;
    // each discovered candidate still enforces SkillStore.MaxImportBytes and MaxImportFiles.
    public const int MaxArchiveDownloadBytes = 30 * 1024 * 1024;
    private const long MaxArchiveExpandedBytes = 64L * 1024 * 1024;
    private const int MaxArchiveEntries = 4000;
    private const int MaxDiscoveredSkills = 60;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(45);

    // Flag script/binary extensions during pre-install review so users spot bundled executables before enabling.
    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sh", ".bash", ".zsh", ".fish", ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".vbs", ".wsf",
        ".py", ".pyw", ".js", ".mjs", ".cjs", ".ts", ".mts", ".cts", ".rb", ".pl", ".php", ".lua",
        ".exe", ".dll", ".so", ".dylib", ".bin", ".jar", ".com", ".appimage",
    };

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex RepoSegmentRegex();

    public static bool TryParseTarget(string? rawInput, out RemoteSkillTarget? target, out string error)
    {
        target = null;
        var input = (rawInput ?? "").Trim();
        if (input.Length == 0)
            return Fail("Enter a GitHub repository/folder URL, owner/repo shorthand, .zip URL, or SKILL.md HTTPS link.", out error);

        if (input.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out var uri))
                return Fail("Invalid URL format.", out error);
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return Fail("Only HTTPS URLs are supported.", out error);
            if (!string.IsNullOrEmpty(uri.UserInfo))
                return Fail("URLs with embedded credentials are not supported.", out error);
            return TryParseHttpsUri(uri, out target, out error);
        }

        if (input.StartsWith("git@", StringComparison.OrdinalIgnoreCase) || input.Contains(':', StringComparison.Ordinal))
            return Fail("Only HTTPS URLs or GitHub owner/repo shorthands are supported.", out error);

        var normalized = input.Trim('/');
        if (normalized.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate("https://" + normalized, UriKind.Absolute, out var ghUri))
            return TryParseHttpsUri(ghUri, out target, out error);

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return Fail("Enter a valid HTTPS URL or GitHub shorthand (for example owner/repo or owner/repo/skills/my-skill).", out error);

        return TryBuildGitHubArchiveTarget(parts[0], parts[1], gitRef: null, parts.Length > 2 ? parts[2..] : null, out target, out error);
    }

    public static Task<RemoteSkillFetchResult> FetchPreviewAsync(
        HttpClient client, string? rawInput, CancellationToken cancellationToken = default)
        => TryParseTarget(rawInput, out var target, out var error) && target is not null
            ? FetchPreviewAsync(client, target, cancellationToken)
            : Task.FromResult(new RemoteSkillFetchResult(null, error));

    public static async Task<RemoteSkillFetchResult> FetchPreviewAsync(
        HttpClient client, RemoteSkillTarget target, CancellationToken cancellationToken = default)
    {
        var (bytes, fetchError) = await DownloadFirstAvailableAsync(client, target, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
            return new(null, fetchError ?? "Failed to download skill package.");

        var stagingRoot = Path.Combine(Path.GetTempPath(), "axmolhub-skill-remote-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stagingRoot);
            var ok = target.Kind == RemoteSkillSourceKind.SkillMarkdown
                ? TryStageSingleMarkdown(stagingRoot, bytes, target.FallbackSkillId, out var candidates, out var inspectError)
                : TryStageArchive(stagingRoot, bytes, target, cancellationToken, out candidates, out inspectError);
            if (!ok)
            {
                SkillStore.TryDeleteDirectory(stagingRoot);
                return new(null, inspectError);
            }
            return new(new RemoteSkillPreview(stagingRoot, target.DisplaySource, candidates), null);
        }
        catch (OperationCanceledException)
        {
            SkillStore.TryDeleteDirectory(stagingRoot);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            SkillStore.TryDeleteDirectory(stagingRoot);
            return new(null, $"Failed to inspect skill package: {ex.Message}");
        }
    }

    public static SkillImportResult InstallCandidate(
        string dataRoot, RemoteSkillCandidate candidate, bool allowOverwrite = false)
        => SkillStore.ImportFolder(
            dataRoot,
            candidate.SourceDirectory,
            expectedOverwriteId: allowOverwrite ? candidate.Id : null,
            fallbackIdSource: candidate.Id);

    private static bool TryParseHttpsUri(Uri uri, out RemoteSkillTarget? target, out string error)
    {
        target = null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();

        if (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) && segments.Length >= 2)
        {
            var (owner, repo) = (segments[0], StripGitSuffix(segments[1]));
            if (IsValidRepoSegment(owner) && IsValidRepoSegment(repo))
            {
                if (segments.Length == 2)
                    return TryBuildGitHubArchiveTarget(owner, repo, gitRef: null, rawSubPath: null, out target, out error);

                if (string.Equals(segments[2], "tree", StringComparison.OrdinalIgnoreCase) && segments.Length >= 4)
                    return TryBuildGitHubArchiveTarget(owner, repo, segments[3], segments.Length > 4 ? segments[4..] : null, out target, out error);

                if (string.Equals(segments[2], "blob", StringComparison.OrdinalIgnoreCase) && segments.Length >= 5)
                    return TryBuildGitHubBlobTarget(owner, repo, segments[3], segments[4..], out target, out error);
            }
        }

        var last = segments.Length > 0 ? segments[^1] : "";
        var display = $"{uri.Host}{uri.AbsolutePath}";
        if (string.Equals(last, SkillStore.SkillFileName, StringComparison.OrdinalIgnoreCase))
        {
            target = new(RemoteSkillSourceKind.SkillMarkdown, display, [uri.AbsoluteUri],
                FallbackSkillId: segments.Length >= 2 ? segments[^2] : null);
            error = "";
            return true;
        }

        var fallbackId = last.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(last) : last;
        target = new(RemoteSkillSourceKind.Archive, display, [uri.AbsoluteUri],
            FallbackSkillId: string.IsNullOrWhiteSpace(fallbackId) ? null : fallbackId);
        error = "";
        return true;
    }

    private static bool TryBuildGitHubArchiveTarget(
        string owner, string rawRepo, string? gitRef, IEnumerable<string>? rawSubPath,
        out RemoteSkillTarget? target, out string error)
    {
        target = null;
        var repo = StripGitSuffix(rawRepo);
        if (!IsValidRepoSegment(owner) || !IsValidRepoSegment(repo))
            return Fail("Invalid GitHub owner or repository name.", out error);
        if (gitRef is not null && !IsValidGitRef(gitRef))
            return Fail("Invalid GitHub branch, tag, or commit reference.", out error);

        string? subPath = null;
        if (rawSubPath is not null && !TryNormalizeSubPath(rawSubPath, out subPath, out error))
            return false;

        var (o, r) = (Uri.EscapeDataString(owner), Uri.EscapeDataString(repo));
        // Hit codeload directly first to bypass github.com's frontend redirect (which is more prone to 502s).
        string[] urls = gitRef is null
            ? [
                $"https://codeload.github.com/{o}/{r}/zip/HEAD",
                $"https://codeload.github.com/{o}/{r}/zip/refs/heads/main",
                $"https://codeload.github.com/{o}/{r}/zip/refs/heads/master",
                $"https://github.com/{o}/{r}/archive/HEAD.zip",
            ]
            : [
                $"https://codeload.github.com/{o}/{r}/zip/refs/heads/{Uri.EscapeDataString(gitRef)}",
                $"https://codeload.github.com/{o}/{r}/zip/refs/tags/{Uri.EscapeDataString(gitRef)}",
                $"https://codeload.github.com/{o}/{r}/zip/{Uri.EscapeDataString(gitRef)}",
            ];

        var display = subPath is null ? $"github.com/{owner}/{repo}" : $"github.com/{owner}/{repo}/{subPath}";
        if (gitRef is not null) display += $" ({gitRef})";
        target = new(RemoteSkillSourceKind.Archive, display, urls, subPath, subPath is not null ? Path.GetFileName(subPath) : repo);
        error = "";
        return true;
    }

    private static bool TryBuildGitHubBlobTarget(
        string owner, string repo, string gitRef, IEnumerable<string> rawBlobPath,
        out RemoteSkillTarget? target, out string error)
    {
        target = null;
        if (!IsValidGitRef(gitRef))
            return Fail("Invalid GitHub branch, tag, or commit reference.", out error);
        if (!TryNormalizeSubPath(rawBlobPath, out var blobPath, out error) || blobPath is null)
            return false;

        var escapedPath = string.Join('/', blobPath.Split('/').Select(Uri.EscapeDataString));
        var rawUrl = $"https://raw.githubusercontent.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/{Uri.EscapeDataString(gitRef)}/{escapedPath}";
        var fileName = Path.GetFileName(blobPath);

        if (string.Equals(fileName, SkillStore.SkillFileName, StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(blobPath)?.Replace('\\', '/');
            target = new(RemoteSkillSourceKind.SkillMarkdown, $"github.com/{owner}/{repo}/{blobPath}", [rawUrl],
                FallbackSkillId: !string.IsNullOrEmpty(parent) ? Path.GetFileName(parent) : repo);
            error = "";
            return true;
        }
        if (blobPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            target = new(RemoteSkillSourceKind.Archive, $"github.com/{owner}/{repo}/{blobPath}", [rawUrl],
                FallbackSkillId: Path.GetFileNameWithoutExtension(blobPath));
            error = "";
            return true;
        }
        return Fail("GitHub file URL must point to a SKILL.md file, a .zip archive, or a repository folder (/tree/...).", out error);
    }

    private static async Task<(byte[]? Bytes, string? Error)> DownloadFirstAvailableAsync(
        HttpClient client, RemoteSkillTarget target, CancellationToken cancellationToken)
    {
        var maxBytes = target.Kind == RemoteSkillSourceKind.SkillMarkdown ? SkillStore.MaxReadFileBytes : MaxArchiveDownloadBytes;
        string? lastError = null;
        for (var i = 0; i < target.CandidateUrls.Count; i++)
        {
            var url = target.CandidateUrls[i];
            var (bytes, error) = await BoundedHttpsDownload.FetchAsync(client, url, maxBytes, FetchTimeout, cancellationToken).ConfigureAwait(false);
            if (bytes is not null) return (bytes, null);

            lastError = error;
            // Retry a single-URL target once on transient 5xx gateway errors; for multi-URL targets,
            // fall through to alternate archive endpoints on 404 or transient 5xx.
            if (IsTransientGatewayError(error) && target.CandidateUrls.Count == 1)
            {
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                (bytes, error) = await BoundedHttpsDownload.FetchAsync(client, url, maxBytes, FetchTimeout, cancellationToken).ConfigureAwait(false);
                return bytes is not null ? (bytes, null) : (null, error ?? lastError);
            }

            if ((error != "HTTP 404 (not found)" && !IsTransientGatewayError(error)) || i + 1 >= target.CandidateUrls.Count)
                break;
        }
        return (null, lastError ?? "Download failed.");
    }

    private static bool TryStageSingleMarkdown(
        string stagingRoot, byte[] bytes, string? fallbackSkillId,
        out IReadOnlyList<RemoteSkillCandidate> candidates, out string error)
    {
        candidates = [];
        var skillDir = Path.Combine(stagingRoot, "single");
        Directory.CreateDirectory(skillDir);
        File.WriteAllBytes(Path.Combine(skillDir, SkillStore.SkillFileName), bytes);

        if (!SkillStore.TryInspectImportDirectory(skillDir, fallbackSkillId, out var inspected, out error, allowUnwrapSingleChild: false)
            || inspected is null)
            return false;

        candidates = [ToCandidate(inspected)];
        error = "";
        return true;
    }

    private static bool TryStageArchive(
        string stagingRoot, byte[] bytes, RemoteSkillTarget target, CancellationToken cancellationToken,
        out IReadOnlyList<RemoteSkillCandidate> candidates, out string error)
    {
        candidates = [];
        if (bytes.Length < 4 || bytes[0] != 0x50 || bytes[1] != 0x4B || bytes[2] is not (0x03 or 0x05 or 0x07) || bytes[3] is not (0x04 or 0x06 or 0x08))
            return Fail("Downloaded file is not a valid ZIP archive. Pass a GitHub repository/folder URL, a .zip archive, or a direct SKILL.md link.", out error);

        var zipPath = Path.Combine(stagingRoot, "archive.zip");
        var extractRoot = Path.Combine(stagingRoot, "extracted");
        File.WriteAllBytes(zipPath, bytes);
        Directory.CreateDirectory(extractRoot);

        string? resolvedSubPath = null;
        try
        {
            resolvedSubPath = target.SubPath is not null ? ResolveArchiveSubPath(zipPath, target.SubPath) : null;
            var requiredPrefix = resolvedSubPath is not null ? resolvedSubPath + "/" : null;
            PackageInstaller.ExtractSafely(
                zipPath, extractRoot, cancellation: cancellationToken,
                maxExpandedBytes: MaxArchiveExpandedBytes, maxEntries: MaxArchiveEntries,
                skipEntry: name => SkillStore.IsIgnoredArchiveEntry(name) || !MatchesPrefix(name, resolvedSubPath, requiredPrefix),
                skipSymlinks: true);
        }
        finally
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
        }

        var searchRoot = resolvedSubPath is not null ? PackageInstaller.SafePath(extractRoot, resolvedSubPath) : extractRoot;
        if (!Directory.Exists(searchRoot))
            return Fail($"Folder '{target.SubPath}' was not found in the repository archive.", out error);

        var discovered = DiscoverSkillDirectories(searchRoot);
        if (discovered.Count == 0)
            return Fail($"No {SkillStore.SkillFileName} file was found in the downloaded archive.", out error);

        var results = new List<RemoteSkillCandidate>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        string? firstFailure = null;
        foreach (var dir in discovered)
        {
            var fallback = string.Equals(dir, searchRoot, StringComparison.OrdinalIgnoreCase)
                ? target.FallbackSkillId ?? Path.GetFileName(dir)
                : Path.GetFileName(dir);
            if (!SkillStore.TryInspectImportDirectory(dir, fallback, out var inspected, out var inspectErr, allowUnwrapSingleChild: false)
                || inspected is null)
            {
                firstFailure ??= inspectErr;
                continue;
            }
            if (seenIds.Add(inspected.SkillId))
                results.Add(ToCandidate(inspected));
        }

        if (results.Count == 0)
            return Fail(firstFailure ?? "No valid skill was found in the archive.", out error);

        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
        candidates = results;
        error = "";
        return true;
    }

    private static RemoteSkillCandidate ToCandidate(SkillStore.ImportCandidateInspection inspected)
    {
        var scripts = inspected.Files
            .Select(f => f.Relative)
            .Where(rel => !string.Equals(rel, SkillStore.SkillFileName, StringComparison.OrdinalIgnoreCase)
                          && ScriptExtensions.Contains(Path.GetExtension(rel)))
            .OrderBy(rel => rel, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new(inspected.SkillId, inspected.Description, inspected.CandidateRoot, inspected.NormalizedSkillMarkdown,
            inspected.Files.Count, inspected.TotalBytes, scripts);
    }

    private static IReadOnlyList<string> DiscoverSkillDirectories(string root)
    {
        if (File.Exists(Path.Combine(root, SkillStore.SkillFileName))) return [root];

        var found = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0 && found.Count < MaxDiscoveredSkills)
        {
            string[] subDirs;
            try { subDirs = Directory.GetDirectories(queue.Dequeue()).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var sub in subDirs)
            {
                if (found.Count >= MaxDiscoveredSkills) break;
                var name = Path.GetFileName(sub);
                // Keep hidden catalog folders like skills/.curated/ discoverable while skipping VCS/IDE/build noise.
                if (WorkspacePaths.IsExcludedDirectory(name)
                    || name is ".github" or ".vscode" or "__MACOSX" or ".svn" or ".hg"
                    || SkillStore.IsReparsePoint(sub))
                    continue;

                // Stop descending once a directory is itself a skill so nested sample SKILL.md files are not split out.
                if (File.Exists(Path.Combine(sub, SkillStore.SkillFileName))) found.Add(sub);
                else queue.Enqueue(sub);
            }
        }
        return found;
    }

    private static string ResolveArchiveSubPath(string zipPath, string subPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        string? singleTop = null;
        var hasSingleTop = true;
        var directPrefix = subPath + "/";
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (name.Length == 0 || SkillStore.IsIgnoredArchiveEntry(name)) continue;
            if (name.StartsWith(directPrefix, StringComparison.OrdinalIgnoreCase)) return subPath;

            var slash = name.IndexOf('/');
            if (slash <= 0) { hasSingleTop = false; continue; }
            var first = name[..slash];
            if (singleTop is null) singleTop = first;
            else if (!string.Equals(singleTop, first, StringComparison.Ordinal)) hasSingleTop = false;
        }
        return hasSingleTop && singleTop is not null ? $"{singleTop}/{subPath}" : subPath;
    }

    private static bool MatchesPrefix(string normalizedName, string? subPath, string? prefix)
    {
        if (prefix is null) return true;
        var trimmed = normalizedName.TrimStart('/');
        return string.Equals(trimmed.TrimEnd('/'), subPath, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryNormalizeSubPath(IEnumerable<string> rawSegments, out string? subPath, out string error)
    {
        subPath = null;
        var cleaned = new List<string>();
        foreach (var raw in rawSegments)
        {
            var seg = raw.Trim();
            if (seg.Length == 0) continue;
            if (seg is "." or ".." || seg.Contains('\\') || seg.Contains(':'))
                return Fail("Subpath contains invalid path segments.", out error);
            cleaned.Add(seg);
        }
        if (cleaned.Count == 0) return Fail("Subpath is empty.", out error);
        subPath = string.Join('/', cleaned);
        error = "";
        return true;
    }

    private static bool IsTransientGatewayError(string? error) => error is "HTTP 500" or "HTTP 502" or "HTTP 503" or "HTTP 504";
    private static string StripGitSuffix(string repo) => repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) && repo.Length > 4 ? repo[..^4] : repo;
    private static bool IsValidGitRef(string value)
        => !string.IsNullOrWhiteSpace(value) && value is not "." and not ".." && !value.Contains('/') && !value.Contains('\\');
    private static bool IsValidRepoSegment(string value) => value.Length is > 0 and <= 100 && value is not "." and not ".." && RepoSegmentRegex().IsMatch(value);
    private static bool Fail(string message, out string error) { error = message; return false; }
}
