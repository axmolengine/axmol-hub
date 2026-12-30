using System.IO.Compression;
using System.Text.Json;

namespace AxmolHub.Core;

public sealed class PackageManifest
{
    public List<PackageEntry> Packages { get; set; } = [];
    public static PackageManifest Read(string path) => JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException("Empty package manifest.");
}
public sealed class PackageEntry
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string Channel { get; set; } = "";
    public string Repository { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string ArchiveRoot { get; set; } = "";
    public string Destination { get; set; } = "";
    public string VerifyFile { get; set; } = "";
    public string Format { get; set; } = "zip";
    public long? DownloadBytes { get; set; }
    public long? InstalledBytes { get; set; }
    public string? ReleaseDate { get; set; }
    public bool Prerelease { get; set; }
}

public sealed class PackageInstaller(DownloadManager downloads, string root, Action<string> log)
{
    /// <param name="onExtractStarted">
    /// Called once the archive is on disk and the unzipping begins. The caller cannot infer that moment
    /// from <paramref name="progress"/>: a cached package reports nothing at all and goes straight to
    /// extraction, so "the bytes are done, now it is local work" has to come from the only side that
    /// knows. Deliberately a bare callback rather than a stage enum — this type reports a fact about its
    /// own pipeline, not how anyone chooses to display it.
    /// </param>
    public async Task<string> InstallAsync(PackageEntry package, IProgress<DownloadProgress>? progress = null, CancellationToken cancellation = default, Action? onExtractStarted = null)
        => await InstallAtAsync(package, SafePath(root, package.Destination), progress, cancellation, onExtractStarted);

    private async Task<string> InstallAtAsync(PackageEntry package, string destination, IProgress<DownloadProgress>? progress, CancellationToken cancellation, Action? onExtractStarted)
    {
        if (Directory.Exists(destination)) throw new IOException($"Installation directory already exists: {destination}. Import or inspect it before repair.");
        var archive = await downloads.DownloadAsync(new Uri(package.Url), package.Sha256, Path.Combine(root, "cache"), progress, cancellation);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var staging = destination + ".staging-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            if (package.Format == "zip")
            {
                onExtractStarted?.Invoke();
                await Task.Run(() => ExtractSafely(archive, staging, cancellation), cancellation);
            }
            else if (package.Format == "file") File.Copy(archive, SafePath(staging, package.VerifyFile));
            else throw new InvalidDataException($"Unsupported package format: {package.Format}");
            var contents = package.ArchiveRoot == "" ? staging : SafePath(staging, package.ArchiveRoot);
            if (package.Id.StartsWith("axmol-", StringComparison.Ordinal))
            {
                var engine = StateStore.ValidateEngine(contents, package.Channel);
                if (!EngineVersionMatches(package.Version, engine.Version, package.Prerelease, package.Channel))
                    throw new InvalidDataException("Downloaded engine version does not match manifest.");
            }
            else if (!File.Exists(SafePath(contents, package.VerifyFile))) throw new InvalidDataException("Package executable is missing.");
            StateStore.WriteJson(Path.Combine(contents, ".hub-install.json"), new { package.Id, package.Version, package.Sha256, package.Url, InstallationId = Guid.NewGuid().ToString("N") });
            cancellation.ThrowIfCancellationRequested();
            // Only publish the install directory after all validation passes; a half-installed package never becomes Installed.
            Directory.Move(contents, destination);
            log($"Installed: {destination}");
            return destination;
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
    }
    public async Task<string> RepairAsync(PackageEntry package, IProgress<DownloadProgress>? progress = null, CancellationToken cancellation = default, Action? onExtractStarted = null)
    {
        var destination = VerifyOwned(package);
        var replacement = destination + ".repair-" + Guid.NewGuid().ToString("N");
        try
        {
            await InstallAtAsync(package, replacement, progress, cancellation, onExtractStarted);
            cancellation.ThrowIfCancellationRequested();
            VerifyOwned(package);
            var backup = SafePath(root, "backups/" + package.Id + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            Directory.Move(destination, backup);
            try { Directory.Move(replacement, destination); }
            catch { Directory.Move(backup, destination); throw; }
            log($"Repaired: {destination}; previous installation retained: {backup}");
            return destination;
        }
        finally { if (Directory.Exists(replacement)) Directory.Delete(replacement, recursive: true); }
    }
    public async Task<FileOperationResult> UninstallAsync(PackageEntry package, CancellationToken cancellation = default, bool useRecycleBin = true)
    {
        cancellation.ThrowIfCancellationRequested();
        var destination = VerifyOwned(package);
        var result = await FileOperation.DeleteAsync(destination, useRecycleBin, cancellation);
        if (result.Kind == FileOperationResultKind.Succeeded)
            log($"Uninstalled: {destination}; {(useRecycleBin ? "moved to system trash" : "permanently deleted")}.");
        return result;
    }
    /// <summary>
    /// True when <paramref name="packageVersion"/> matches the <see cref="EngineEntry.Version"/> read from
    /// <c>axmolver.h.in</c>: exact match for stable releases, or base-version match for prereleases
    /// (whose header only records MAJOR.MINOR.PATCH, e.g. <c>3.0.0</c> for <c>3.0.0-beta1</c>).
    /// </summary>
    public static bool EngineVersionMatches(string packageVersion, string engineVersion, bool isPrerelease = false, string? channel = null)
        => packageVersion == engineVersion
           || ((isPrerelease
                || string.Equals(channel, EngineReleases.PreviewChannel, StringComparison.OrdinalIgnoreCase)
                || packageVersion.Contains('-'))
               && EngineReleases.BaseVersion(packageVersion) == engineVersion);

    /// <summary>
    /// Resolves a Hub-installed engine to its owned <see cref="PackageEntry"/> from its location under
    /// <c>&lt;root&gt;/engines/</c> and its <c>.hub-install.json</c> receipt. Returns <c>null</c> for
    /// imported engines, paths outside Hub's managed engines directory, or folders without a matching receipt.
    /// </summary>
    public PackageEntry? TryManagedEngine(EngineEntry engine)
    {
        if (engine.IsLocalImport || string.IsNullOrWhiteSpace(engine.Path)) return null;

        string normalizedRoot;
        string normalizedPath;
        try
        {
            normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(engine.Path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var relative = Path.GetRelativePath(normalizedRoot, normalizedPath).Replace('\\', '/');
        if (Path.IsPathRooted(relative)
            || !relative.StartsWith("engines/", StringComparison.OrdinalIgnoreCase)
            || relative.Length == "engines/".Length)
            return null;

        string destination;
        try
        {
            destination = SafePath(root, relative);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!Path.TrimEndingDirectorySeparator(destination).Equals(normalizedPath, comparison)) return null;

        var receiptPath = Path.Combine(destination, ".hub-install.json");
        if (!File.Exists(receiptPath)) return null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(receiptPath));
            var rootElement = document.RootElement;
            var id = rootElement.TryGetProperty("Id", out var idProp) ? idProp.GetString() : null;
            var version = rootElement.TryGetProperty("Version", out var versionProp) ? versionProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)
                || !id.StartsWith("axmol-", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(version)
                || !EngineVersionMatches(version, engine.Version, channel: engine.Channel))
                return null;

            return new PackageEntry
            {
                Id = id,
                Version = version,
                Channel = engine.Channel,
                Destination = relative,
                Url = rootElement.TryGetProperty("Url", out var urlProp) ? urlProp.GetString() ?? "" : "",
                Sha256 = rootElement.TryGetProperty("Sha256", out var shaProp) ? shaProp.GetString() ?? "" : "",
                Prerelease = string.Equals(engine.Channel, EngineReleases.PreviewChannel, StringComparison.OrdinalIgnoreCase)
                    || version.Contains('-'),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private string VerifyOwned(PackageEntry package)
    {
        var destination = SafePath(root, package.Destination);
        if (!Directory.Exists(destination)) throw new DirectoryNotFoundException("Managed installation is missing.");
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var directory = new DirectoryInfo(destination); directory != null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Managed installation path contains a directory link.");
            if (Path.TrimEndingDirectorySeparator(directory.FullName).Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)) break;
        }
        var receipt = Path.Combine(destination, ".hub-install.json");
        if (!File.Exists(receipt)) throw new InvalidOperationException("Only Hub-installed packages can be repaired or uninstalled. Imported folders are preserved.");
        using var document = JsonDocument.Parse(File.ReadAllText(receipt));
        if (document.RootElement.GetProperty("Id").GetString() != package.Id || document.RootElement.GetProperty("Version").GetString() != package.Version)
            throw new InvalidDataException("Installation receipt does not match the package manifest.");
        return destination;
    }
    public static string SafePath(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':')) throw new InvalidDataException("Package path must be relative.");
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(prefix, relative));
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Package path escapes installation directory.");
        return path;
    }
    public static void ExtractSafely(
        string archive,
        string root,
        CancellationToken cancellation = default,
        long maxExpandedBytes = 8L * 1024 * 1024 * 1024,
        int maxEntries = int.MaxValue,
        Func<string, bool>? skipEntry = null,
        bool skipSymlinks = false)
    {
        using var zip = ZipFile.OpenRead(archive);
        long expanded = 0;
        var entries = 0;
        foreach (var entry in zip.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            // The ZIP specification says '/', but an archive built on Windows may store '\' — the official
            // axmol-2.x release assets do, all 9198 entries of them. On Windows the two happen to be the same
            // separator, so an unnormalized name still lands in a directory there; on Linux '\' is an ordinary
            // character and the whole engine extracts as flat files literally named "axmol-2.11.5\core\..." —
            // the install then fails validation with "missing axmol/axmolver.h.in (v3) or core/axmolver.h.in
            // (v2)" and nothing on disk explains why. Normalize before SafePath resolves the path, so the
            // traversal check also sees the real components instead of a harmless-looking single file name.
            var name = entry.FullName.Replace('\\', '/');
            if (skipEntry?.Invoke(name) == true) continue;
            // Symlinks are never materialized. Callers that only need regular files (skills, whose repos often
            // carry client-compat links such as .claude-plugin -> .plugin) drop them; everyone else refuses the archive.
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000)
            {
                if (skipSymlinks) continue;
                throw new InvalidDataException("Archive symlinks are not supported.");
            }
            if (!name.EndsWith('/') && ++entries > maxEntries) throw new InvalidDataException($"Archive exceeds entry limit ({maxEntries}).");
            expanded = checked(expanded + entry.Length);
            if (expanded > maxExpandedBytes) throw new InvalidDataException($"Archive exceeds extraction limit ({maxExpandedBytes / (1024 * 1024)} MiB).");
            var path = SafePath(root, name);
            if (name.EndsWith('/')) Directory.CreateDirectory(path);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                entry.ExtractToFile(path, overwrite: false);
            }
        }
    }
}
