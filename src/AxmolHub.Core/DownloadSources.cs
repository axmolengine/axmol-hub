namespace AxmolHub.Core;

/// <summary>A release source with its organization base URL; custom sources use the saved URL.</summary>
public sealed record DownloadSource(string Id, string TextKey, string? BaseUrl = null);

// ─────────────────────────────────────────────────────────────────────────────
// Download source for engine release packages.
//
// The manifest (built-in or remote index) carries **one** URL per version, pointing at the official
// release asset. That URL is the source of truth for *what* to install; this type only answers
// *where* to fetch it from when the official host is slow or unreachable.
//
// Two rules keep this honest:
//
// 1. **The digest is never relaxed.** The mirror is expected to serve the same bytes; SHA-256
//    verification in DownloadManager stays on. A mirror that repackages the archive fails loudly
//    instead of silently installing something the manifest never described.
//
// 2. **A mirror the caller cannot apply is not "almost applied".** Organization base URLs replace
//    the official organization prefix, preserving repository names and release paths. Saved HTTPS
//    origins and {version} templates remain supported for existing custom-source settings.
// ─────────────────────────────────────────────────────────────────────────────
public static class DownloadSources
{
    public const string GitHubId = "github";
    public const string AtomGitId = "atomgit";
    public const string CustomId = "custom";

    /// <summary>Replaced with the engine version in a custom template.</summary>
    public const string VersionToken = "{version}";

    private const string GitHubBaseUrl = "https://github.com/axmolengine/";
    private const string AtomGitBaseUrl = "https://atomgit.com/simdsoft/";

    /// <summary>The list the UI offers. Adding a built-in mirror = one line here + one HubTexts entry.</summary>
    public static IReadOnlyList<DownloadSource> All { get; } =
    [
        new(GitHubId, "DownloadSourceGitHub", GitHubBaseUrl),
        new(AtomGitId, "DownloadSourceAtomGit", AtomGitBaseUrl),
        new(CustomId, "DownloadSourceCustom"),
    ];

    public static bool IsKnown(string? id) => All.Any(source => source.Id == id);

    /// <summary>Unknown values fall back to the official host: a settings file is user data, and "download from somewhere we can't resolve" is worse than "download from GitHub".</summary>
    public static string Normalize(string? id) => IsKnown(id) ? id! : GitHubId;

    public static string TextKey(string id) => All.First(source => source.Id == Normalize(id)).TextKey;

    /// <summary>The problem text key when the custom source can't be used; <c>null</c> = usable. Only <see cref="CustomId"/> can be invalid.</summary>
    public static string? Validate(string id, string? custom)
    {
        if (Normalize(id) != CustomId) return null;

        var value = (custom ?? "").Trim();
        if (value.Length == 0) return "CustomUrlRequired";

        return value.Contains(VersionToken, StringComparison.Ordinal)
            ? IsHttps(value.Replace(VersionToken, "0.0.0", StringComparison.Ordinal)) ? null : "CustomUrlInvalid"
            : IsBaseUrl(value) ? null : "CustomUrlInvalid";
    }

    /// <summary>
    /// The URL to download for one package.
    ///
    /// Built-in and custom organization base URLs preserve repository names and release paths.
    /// Existing custom origins preserve the full path; existing <c>{version}</c> templates
    /// still expand to a complete download URL.
    /// </summary>
    public static string Rewrite(string officialUrl, string version, string id, string? custom)
    {
        var url = (officialUrl ?? "").Trim();
        var source = All.First(source => source.Id == Normalize(id));
        if (source.Id == GitHubId) return url;

        var baseUrl = source.BaseUrl ?? (custom ?? "").Trim();
        if (source.Id == CustomId && baseUrl.Contains(VersionToken, StringComparison.Ordinal))
            return baseUrl.Replace(VersionToken, version, StringComparison.Ordinal);

        return RewriteBaseUrl(url, baseUrl);
    }

    /// <summary>
    /// A package pointing at the chosen source. Returns the original instance when nothing changes —
    /// the remote index manifest is **cached** across calls, so mutating a <see cref="PackageEntry"/>
    /// in place would leave the next install rewriting an already-rewritten URL.
    /// </summary>
    public static PackageEntry Apply(PackageEntry package, string id, string? custom)
    {
        var url = Rewrite(package.Url, package.Version, id, custom);
        return url == package.Url ? package : Copy(package, url);
    }

    private static PackageEntry Copy(PackageEntry package, string url) => new()
    {
        Id = package.Id,
        Version = package.Version,
        Channel = package.Channel,
        Repository = package.Repository,
        Url = url,
        Sha256 = package.Sha256,
        ArchiveRoot = package.ArchiveRoot,
        Destination = package.Destination,
        VerifyFile = package.VerifyFile,
        Format = package.Format,
        DownloadBytes = package.DownloadBytes,
        InstalledBytes = package.InstalledBytes,
        ReleaseDate = package.ReleaseDate,
        Prerelease = package.Prerelease,
    };

    /// <summary>Replaces the organization base URL while keeping the repository, release path and query.</summary>
    private static string RewriteBaseUrl(string url, string baseUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var official)
            || official.Scheme != Uri.UriSchemeHttps
            || !IsBaseUrl(baseUrl)) return url;

        var mirror = new Uri(baseUrl);
        // Saved custom origins are host proxies, so keep their existing full-path behavior.
        if (mirror.AbsolutePath is "" or "/")
            return mirror.GetLeftPart(UriPartial.Authority) + official.PathAndQuery;

        var organization = new Uri(GitHubBaseUrl);
        var path = organization.AbsolutePath.TrimEnd('/');
        if (!official.Authority.Equals(organization.Authority, StringComparison.OrdinalIgnoreCase)
            || !(official.AbsolutePath.Equals(path, StringComparison.OrdinalIgnoreCase)
                || official.AbsolutePath.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))) return url;

        return mirror.AbsoluteUri.TrimEnd('/') + official.PathAndQuery[path.Length..];
    }

    private static bool IsHttps(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static bool IsBaseUrl(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && uri.Scheme == Uri.UriSchemeHttps
           && uri.UserInfo.Length == 0
           && uri.Query.Length == 0
           && uri.Fragment.Length == 0;
}
