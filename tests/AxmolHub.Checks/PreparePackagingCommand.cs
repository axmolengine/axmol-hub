using System.Security.Cryptography;
using System.Text.Json;
using AxmolHub.Core;

internal static class PreparePackagingCommand
{
    private sealed class PackagingManifestDocument
    {
        public List<PackageEntry> Packages { get; set; } = [];
        public NsisToolEntry? Nsis { get; set; }
    }

    private sealed class NsisToolEntry
    {
        public string Id { get; set; } = "";
        public string Version { get; set; } = "";
        public string FileName { get; set; } = "";
        public string ArchiveRoot { get; set; } = "";
        public string VerifyFile { get; set; } = "";
        public string Sha256 { get; set; } = "";
    }

    internal static async Task RunAsync(string root, string[] args)
    {
        var manifestPath = Path.GetFullPath("installer/packaging-manifest.json");
        var document = JsonSerializer.Deserialize<PackagingManifestDocument>(
            File.ReadAllText(manifestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Empty packaging manifest.");

        var vpkManifest = document.Packages.Single(package => string.Equals(package.Id, "vpk", StringComparison.OrdinalIgnoreCase));
        using var clientEntry = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        await PrepareVpkAsync(root, vpkManifest, clientEntry);

        if (OperatingSystem.IsWindows())
        {
            var nsisManifest = document.Nsis
                ?? throw new InvalidDataException("Missing 'nsis' tool entry in installer/packaging-manifest.json.");
            await PrepareNsisAsync(root, args, nsisManifest, clientEntry);
        }
    }

    private static async Task PrepareVpkAsync(string root, PackageEntry manifest, HttpClient clientEntry)
    {
        var destination = Path.Combine(root, "vpk");
        var tool = Path.Combine(destination, OperatingSystem.IsWindows() ? "vpk.exe" : "vpk");
        if (IsReceiptValid(destination, tool, manifest.Id, manifest.Version, manifest.Sha256))
        {
            Console.WriteLine("Packaging tool ready (cached): " + tool);
            return;
        }

        var runnerEntry = new ProcessRunner(Console.WriteLine);
        // DownloadManager only returns a path when the digest matches, so what is installed below is verified content.
        var archive = await new DownloadManager(clientEntry, Console.WriteLine).DownloadAsync(new Uri(manifest.Url), manifest.Sha256, Path.Combine(root, "cache"));
        // A NuGet folder source requires the <id>.<version>.nupkg naming, while the cache names files by digest.
        var feed = Path.Combine(root, "feed");
        Directory.CreateDirectory(feed);
        var package = Path.Combine(feed, manifest.Id + "." + manifest.Version + ".nupkg");
        File.Copy(archive, package, overwrite: true);
        // dotnet tool install errors out when the tool already exists, so clear it first to keep the prepare step repeatable.
        if (Directory.Exists(destination))
            Directory.Delete(destination, true);
        var install = await runnerEntry.RunAsync("dotnet", ["tool", "install", manifest.Id, "--tool-path", destination, "--version", manifest.Version, "--add-source", feed], root);
        if (install.ExitCode != 0 || !File.Exists(tool))
            throw new IOException("Private packaging tool preparation failed.");
        StateStore.WriteJson(Path.Combine(destination, ".hub-install.json"), new { manifest.Id, manifest.Version, manifest.Url, manifest.Sha256 });
        Console.WriteLine("Packaging tool ready: " + tool);
    }

    private static async Task PrepareNsisAsync(string root, string[] args, NsisToolEntry manifest, HttpClient clientEntry)
    {
        var destination = Path.Combine(root, "nsis");
        var tool = PackageInstaller.SafePath(destination, manifest.VerifyFile);
        if (IsReceiptValid(destination, tool, manifest.Id, manifest.Version, manifest.Sha256))
        {
            Console.WriteLine("NSIS packaging tool ready (cached): " + tool);
            return;
        }

        var cacheDir = Path.Combine(root, "cache");
        Directory.CreateDirectory(cacheDir);
        var cachedNamedArchive = Path.Combine(cacheDir, manifest.FileName);
        var cachedDigestArchive = Path.Combine(cacheDir, manifest.Sha256.ToLowerInvariant() + ".pkg");

        var archive = await ResolveVerifiedNsisArchiveAsync(args, manifest, clientEntry, cacheDir, cachedNamedArchive, cachedDigestArchive);
        var staging = destination + ".staging-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            PackageInstaller.ExtractSafely(archive, staging);
            var contents = string.IsNullOrWhiteSpace(manifest.ArchiveRoot)
                ? staging
                : PackageInstaller.SafePath(staging, manifest.ArchiveRoot);
            if (!File.Exists(PackageInstaller.SafePath(contents, manifest.VerifyFile)))
                throw new InvalidDataException($"NSIS archive is missing expected executable: {manifest.VerifyFile}");
            StateStore.WriteJson(Path.Combine(contents, ".hub-install.json"), new { manifest.Id, manifest.Version, manifest.FileName, manifest.Sha256 });
            if (Directory.Exists(destination))
                Directory.Delete(destination, true);
            Directory.Move(contents, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, true);
        }

        if (!File.Exists(tool))
            throw new IOException("Pinned NSIS tool preparation failed.");
        Console.WriteLine("NSIS packaging tool ready: " + tool);
    }

    private static async Task<string> ResolveVerifiedNsisArchiveAsync(
        string[] args,
        NsisToolEntry manifest,
        HttpClient clientEntry,
        string cacheDir,
        string cachedNamedArchive,
        string cachedDigestArchive)
    {
        var explicitArchive = ParseOptionValue(args, "--nsis-archive");
        if (string.IsNullOrWhiteSpace(explicitArchive))
            explicitArchive = Environment.GetEnvironmentVariable("HUB_NSIS_ARCHIVE");

        if (!string.IsNullOrWhiteSpace(explicitArchive))
        {
            var fullPath = Path.GetFullPath(explicitArchive);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Specified NSIS archive does not exist: {fullPath}", fullPath);
            await AssertSha256Async(fullPath, manifest.Sha256);
            if (!string.Equals(fullPath, cachedNamedArchive, StringComparison.OrdinalIgnoreCase))
                File.Copy(fullPath, cachedNamedArchive, overwrite: true);
            return cachedNamedArchive;
        }

        if (File.Exists(cachedNamedArchive))
        {
            await AssertSha256Async(cachedNamedArchive, manifest.Sha256);
            return cachedNamedArchive;
        }

        if (File.Exists(cachedDigestArchive))
        {
            await AssertSha256Async(cachedDigestArchive, manifest.Sha256);
            return cachedDigestArchive;
        }

        var archiveUrl = Environment.GetEnvironmentVariable("HUB_NSIS_ARCHIVE_URL");
        if (!string.IsNullOrWhiteSpace(archiveUrl))
        {
            var downloaded = await new DownloadManager(clientEntry, Console.WriteLine)
                .DownloadAsync(new Uri(archiveUrl.Trim()), manifest.Sha256, cacheDir);
            File.Copy(downloaded, cachedNamedArchive, overwrite: true);
            return cachedNamedArchive;
        }

        throw new FileNotFoundException(
            $"Missing pinned NSIS archive '{manifest.FileName}' (expected SHA-256: {manifest.Sha256}). " +
            $"Place it at '{cachedNamedArchive}', pass --nsis-archive <path> (or HUB_NSIS_ARCHIVE), " +
            "or set HUB_NSIS_ARCHIVE_URL in CI to a controlled archive URL.",
            cachedNamedArchive);
    }

    private static string? ParseOptionValue(string[] args, string option)
    {
        for (var index = 0; index < args.Length; index++)
        {
            if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
                return args[index + 1];
            if (args[index].StartsWith(option + "=", StringComparison.OrdinalIgnoreCase))
                return args[index][(option.Length + 1)..];
        }
        return null;
    }

    private static async Task AssertSha256Async(string filePath, string expectedSha256)
    {
        await using var stream = File.OpenRead(filePath);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
        if (!string.Equals(digest, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 mismatch for '{filePath}': expected {expectedSha256}, got {digest}.");
    }

    private static bool IsReceiptValid(string destination, string verifyFile, string id, string version, string sha256)
    {
        var receipt = Path.Combine(destination, ".hub-install.json");
        if (!File.Exists(verifyFile) || !File.Exists(receipt))
            return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(receipt));
            var root = document.RootElement;
            return string.Equals(root.GetProperty("Id").GetString(), id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(root.GetProperty("Version").GetString(), version, StringComparison.Ordinal)
                && string.Equals(root.GetProperty("Sha256").GetString(), sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
