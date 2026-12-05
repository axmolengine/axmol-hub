namespace AxmolHub.Core;

/// <summary>
/// The installable official engine versions.
///
/// There are **two** data sources, with a clear priority:
/// <list type="number">
/// <item>The remote index <c>https://axmol.dev/versions/index.json</c> (fetched at startup, see
/// <see cref="EngineIndex"/>)</item>
/// <item>The built-in manifest shipped with the exe, <c>manifests/engine-manifest.json</c> — used when the
/// fetch fails or when not a single index entry is acceptable</item>
/// </list>
///
/// The built-in manifest is not "an older index"; it is the **offline fallback**: CI, offline machines, and
/// intranet startups must still be able to list installable versions. Falling back must be silent and
/// complete — not getting the index is normal, not a failure.
///
/// Previously this choice was **hard-coded**: <c>InstallEngineAsync</c> took "the highest version number in
/// the official-lts channel", and the button text literally printed 2.11.5. Once a second version appeared in
/// the manifest, the UI would still only install the newest one, and the rest couldn't be downloaded — while
/// the "each project pins its own engine version" premise requires older versions to be installable at any
/// time. So "which versions are installable" was moved from code into data, and the UI only picks.
/// </summary>
/// <param name="root">The Hub data root. Used to determine whether a version is already installed in this data directory.</param>
/// <param name="manifests">The directory containing the built-in engine manifest.</param>
public sealed class EngineReleases(string root, string manifests)
{
    /// <summary>The official LTS channel. Compared against each package's <c>channel</c> field in the manifest.</summary>
    public const string LtsChannel = "official-lts";

    /// <summary>The official prerelease/preview channel.</summary>
    public const string PreviewChannel = "official-preview";

    private PackageManifest? _remote;
    private IReadOnlyList<string> _remoteProblems = [];

    /// <summary>Whether the remote index is currently in use. The UI truthfully tells the user where the list comes from.</summary>
    public bool UsingRemoteIndex => _remote is not null;

    /// <summary>
    /// Adopts the remote index. When <paramref name="result"/>'s <c>Manifest</c> is null, **no state is
    /// changed** — the caller doesn't need to judge success/failure, and shouldn't do the fallback here.
    /// </summary>
    public void Adopt(EngineIndexResult result)
    {
        if (result.Manifest is not { } manifest) return;
        _remoteProblems = result.Problems;
        // Only replace the current manifest with versions that are actually installable. An empty manifest
        // would turn the Engines page into "no installable versions", far worse than "a slightly stale list".
        if (manifest.Packages.Count == 0) return;
        _remote = manifest;
    }

    /// <summary>Reasons for a failed or rejected fetch, for logging and UI hints. Can also be non-empty on success (individual versions dropped).</summary>
    public IReadOnlyList<string> Problems => _remoteProblems;

    private PackageManifest Active => _remote ?? PackageManifest.Read(Path.Combine(manifests, "engine-manifest.json"));

    /// <summary>
    /// All installable versions, ordered **newest to oldest** by version number.
    ///
    /// The sort deliberately does not use <c>StringComparer.Ordinal</c>: that would put "2.11.10" before
    /// "2.11.9" (character-by-character, "1" &lt; "9"). Today's versions are all 2.11.x so it isn't visible,
    /// but once 2.11.10 ships, the "latest LTS" would be silently chosen wrong — and the mistake wouldn't
    /// surface until the user receives an old engine and the build fails.
    /// </summary>
    public IReadOnlyList<EngineRelease> All()
    {
        var manifest = Active;
        return manifest.Packages
            .OrderByDescending(package => package.Version, Comparer<string>.Create(CompareVersions))
            .Select(package => new EngineRelease(
                package,
                Directory.Exists(PackageInstaller.SafePath(root, package.Destination))))
            .ToArray();
    }

    /// <summary>Gets one by exact version number; <c>null</c> when not in the manifest.</summary>
    public EngineRelease? Find(string version) =>
        All().FirstOrDefault(release => release.Version == version);

    /// <summary>The latest LTS. Throws when the manifest is empty — that's missing data, not a result the user can choose.</summary>
    public EngineRelease LatestLts() => All().FirstOrDefault(release => !release.IsPrerelease && release.Channel == LtsChannel)
        ?? throw new InvalidDataException("Engine manifest declares no official LTS release.");

    /// <summary>Strips any prerelease (<c>-...</c>) or build metadata (<c>+...</c>) suffix.</summary>
    public static string BaseVersion(string version)
    {
        var cut = version.IndexOfAny(['-', '+']);
        return cut < 0 ? version : version[..cut];
    }

    /// <summary>Leading major version number (e.g. 2 for "2.11.6", 3 for "3.0.0-beta1").</summary>
    public static int MajorVersion(string version)
    {
        var baseVersion = BaseVersion(version);
        var dot = baseVersion.IndexOf('.');
        var head = dot < 0 ? baseVersion : baseVersion[..dot];
        return int.TryParse(head, out var major) ? major : 0;
    }

    /// <summary>
    /// Partitions releases into the three picker tabs:
    /// <list type="bullet">
    /// <item><b>Stable</b>: the latest 1 non-prerelease version per major version.</item>
    /// <item><b>Preview</b>: all prerelease versions.</item>
    /// <item><b>Archived</b>: all older non-prerelease versions.</item>
    /// </list>
    /// </summary>
    public static EngineReleasePartitions Partition(IReadOnlyList<EngineRelease> releases)
    {
        var ordered = releases
            .OrderByDescending(release => release.Version, Comparer<string>.Create(CompareVersions))
            .ToArray();
        var preview = ordered.Where(release => release.IsPrerelease).ToArray();
        var nonPrerelease = ordered.Where(release => !release.IsPrerelease).ToArray();

        var stable = new List<EngineRelease>();
        var archived = new List<EngineRelease>();
        var seenMajors = new HashSet<int>();
        foreach (var release in nonPrerelease)
        {
            if (seenMajors.Add(release.Major)) stable.Add(release);
            else archived.Add(release);
        }

        return new EngineReleasePartitions(stable, preview, archived);
    }

    /// <summary>Compares version numbers segment by segment as integers, with SemVer prerelease precedence
    /// (stable &gt; prerelease for the same base version, and natural alphanumeric ordering within prerelease tags).</summary>
    public static int CompareVersions(string left, string right)
    {
        var a = Segments(BaseVersion(left));
        var b = Segments(BaseVersion(right));
        for (var index = 0; index < Math.Max(a.Length, b.Length); index++)
        {
            var difference = Segment(a, index).CompareTo(Segment(b, index));
            if (difference != 0) return difference;
        }

        var leftPre = PrereleaseTag(left);
        var rightPre = PrereleaseTag(right);
        if (leftPre is null && rightPre is null) return 0;
        if (leftPre is null) return 1;
        if (rightPre is null) return -1;
        return ComparePrerelease(leftPre, rightPre);
    }

    private static string? PrereleaseTag(string version)
    {
        var plus = version.IndexOf('+');
        var withoutBuild = plus < 0 ? version : version[..plus];
        var dash = withoutBuild.IndexOf('-');
        return dash < 0 || dash == withoutBuild.Length - 1 ? null : withoutBuild[(dash + 1)..];
    }

    private static int ComparePrerelease(string left, string right)
    {
        var leftParts = SplitAlphanumeric(left);
        var rightParts = SplitAlphanumeric(right);
        for (var i = 0; i < Math.Min(leftParts.Count, rightParts.Count); i++)
        {
            var a = leftParts[i];
            var b = rightParts[i];
            var aNum = int.TryParse(a, out var ai);
            var bNum = int.TryParse(b, out var bi);
            int cmp = aNum && bNum ? ai.CompareTo(bi) : StringComparer.OrdinalIgnoreCase.Compare(a, b);
            if (cmp != 0) return cmp;
        }
        return leftParts.Count.CompareTo(rightParts.Count);
    }

    private static List<string> SplitAlphanumeric(string value)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < value.Length)
        {
            if (value[i] is '.' or '-') { i++; continue; }
            var start = i;
            var digit = char.IsDigit(value[i]);
            while (i < value.Length && value[i] is not ('.' or '-') && char.IsDigit(value[i]) == digit) i++;
            tokens.Add(value[start..i]);
        }
        return tokens;
    }

    private static int[] Segments(string version) => version.Split('.')
        .Select(part => int.TryParse(part, out var number) ? number : 0).ToArray();

    private static int Segment(int[] segments, int index) => index < segments.Length ? segments[index] : 0;
}

/// <summary>Partitioned engine releases for the Stable, Preview, and Archive tabs.</summary>
public sealed record EngineReleasePartitions(
    IReadOnlyList<EngineRelease> Stable,
    IReadOnlyList<EngineRelease> Preview,
    IReadOnlyList<EngineRelease> Archived);

/// <summary>One engine version in the manifest and its local installation status.</summary>
public sealed record EngineRelease(PackageEntry Package, bool Installed)
{
    public string Version => Package.Version;
    public string Channel => Package.Channel;
    public string? ReleaseDate => Package.ReleaseDate;
    public bool IsPrerelease => Package.Prerelease
        || string.Equals(Channel, EngineReleases.PreviewChannel, StringComparison.OrdinalIgnoreCase)
        || Version.Contains('-');
    public bool IsLts => !IsPrerelease
        && string.Equals(Channel, EngineReleases.LtsChannel, StringComparison.OrdinalIgnoreCase);
    public int Major => EngineReleases.MajorVersion(Version);

    /// <summary>Short badge text for a preview release (e.g. "v3 beta1" for "3.0.0-beta1").</summary>
    public string PreviewTagLabel
    {
        get
        {
            var dash = Version.IndexOf('-');
            if (dash > 0 && dash < Version.Length - 1)
            {
                var suffix = Version[(dash + 1)..];
                var plus = suffix.IndexOf('+');
                if (plus >= 0) suffix = suffix[..plus];
                return $"v{Major} {suffix}";
            }
            return $"v{Version}";
        }
    }

    /// <summary>GitHub release notes URL for this version.</summary>
    public string ReleaseNotesUrl
    {
        get
        {
            var repo = string.IsNullOrWhiteSpace(Package.Repository)
                ? "https://github.com/axmolengine/axmol"
                : Package.Repository.Trim().TrimEnd('/');
            return $"{repo}/releases/tag/v{Version}";
        }
    }

    /// <summary>Compact identifier for the version list.</summary>
    public override string ToString() => $"{Version} · {Channel}";
}
