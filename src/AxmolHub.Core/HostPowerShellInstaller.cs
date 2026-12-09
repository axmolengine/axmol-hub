using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AxmolHub.Core;

/// <summary>
/// Selects the installer and the elevation prompt described before confirmation.
/// </summary>
public enum HostShellMethod
{
    Winget,
    GitHubMsi,
    UnixGuiScript,
}

public enum HostShellInstallOutcome
{
    /// <summary>Installed, and the re-probe confirms pwsh is there.</summary>
    Ready,

    /// <summary>The user answered "No" to Windows elevation.</summary>
    Declined,

    Failed,
}

public sealed record HostShellInstallResult(HostShellInstallOutcome Outcome, HostShellMethod Method, string Detail = "", int ExitCode = 0)
{
    /// <summary>Whether this result came with a completed host probe, avoiding another shell launch.</summary>
    internal HostShellStatus? VerifiedStatus { get; init; }

    public string ResultKey => Outcome switch
    {
        HostShellInstallOutcome.Ready => "HostShellReady",
        HostShellInstallOutcome.Declined => "HostShellUacDeclined",
        _ => "HostShellFailed",
    };
}

/// <summary>
/// A host installation failure with the installer outcome and the result of probing PowerShell afterward.
/// </summary>
public sealed class HostShellInstallException : Exception
{
    public HostShellInstallException(HostShellInstallResult result, HostShellStatus status) : base(result.ResultKey)
    {
        Result = result;
        Status = status;
    }

    public HostShellInstallResult Result { get; }

    /// <summary>The probe taken right after the install failed — "what the machine actually has now", which is
    /// what the user needs next to the apology.</summary>
    public HostShellStatus Status { get; }

    public string TextKey => Result.ResultKey;
}

/// <summary>
/// The resolved official Windows package. <b>No digest means unusable</b>: <see cref="DownloadManager"/>
/// hard-requires HTTPS + SHA-256, and that rule exists precisely so Hub never installs a package it cannot
/// verify. Resolution failures accumulate into <see cref="Problems"/> instead of throwing — for an offline
/// machine, failing to ask GitHub what is latest is normal, not a fault.
/// </summary>
public sealed record WindowsPowerShellPackage(string? Version, string? MsiUrl, string? Sha256, IReadOnlyList<string> Problems)
{
    public bool Usable => MsiUrl is not null && Sha256 is not null;
}

/// <summary>
/// Installs PowerShell 7 on the host. The engine's separate setup action prepares its toolchains and, on Linux,
/// may install system dependencies (see <see cref="EngineSetupService"/>).
///
/// Every road defers to how the engine officially does it — Hub invents no installer of its own:
/// <list type="bullet">
/// <item><b>Windows with winget</b>: <c>winget install Microsoft.PowerShell</c>; the elevation is winget's own.</item>
/// <item><b>Windows without winget</b>: <c>PowerShell-&lt;ver&gt;-win-&lt;arch&gt;.msi</c> from the official GitHub
/// release, verified against the <c>hashes.sha256</c> that release ships, then handed to an elevated
/// <c>msiexec</c>.</item>
/// <item><b>macOS / Linux</b>: the official upstream <c>1k/pwshi.sh</c> bootstrap with a process-local GUI sudo
/// prompt. Host installation is independent of the selected engine version.</item>
/// </list>
/// </summary>
public sealed class HostPowerShellInstaller(HttpClient http, ProcessRunner runner, DownloadManager downloads, string cacheRoot, string logRoot)
{
    public const string WingetId = "Microsoft.PowerShell";

    /// <summary>Pinned Windows MSI fallback when <c>releases/latest</c> cannot be reached.</summary>
    public const string FallbackVersion = "7.6.11";

    /// <summary>The official engine PowerShell bootstrap, shared by both Unix hosts.</summary>
    public const string BootstrapUrl = "https://raw.githubusercontent.com/axmolengine/axmol/dev/1k/pwshi.sh";

    /// <summary>All six arguments appear in <c>winget install --help</c>. <c>--disable-interactivity</c> is
    /// required, not cosmetic: Hub's child process has no console, so any confirmation prompt would park the
    /// install there forever.</summary>
    public static IReadOnlyList<string> WingetArguments { get; } =
        ["install", "--id", WingetId, "--source", "winget", "--accept-source-agreements", "--accept-package-agreements", "--silent", "--disable-interactivity"];

    /// <summary>Pure decision: no network, no process. <see cref="CommandShells.Resolve"/> only walks PATH.</summary>
    public HostShellMethod Plan()
    {
        if (OperatingSystem.IsWindows()) return WingetOnPath() ? HostShellMethod.Winget : HostShellMethod.GitHubMsi;
        return HostShellMethod.UnixGuiScript;
    }

    /// <summary>Whether something named winget is on PATH. <b>This is not "whether it works"</b>: the App
    /// Execution Alias can be a stub that only opens the Store, and the only honest test is asking it for a
    /// version number, which happens in <see cref="InstallAsync"/>.</summary>
    public static bool WingetOnPath() => OperatingSystem.IsWindows() && CommandShells.Resolve("winget") is not null;

    public async Task<HostShellInstallResult> InstallAsync(IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellation = default, Action<string>? onLine = null)
    {
        if (OperatingSystem.IsWindows())
        {
            var winget = CommandShells.Resolve("winget");
            // Being on PATH does not mean usable. A static rule cannot tell the two apart — measured on a
            // machine where winget works perfectly, its alias is a 0-byte reparse point, and the App Installer
            // package directory the alias would point at was not even present. So ask for a version number,
            // and pay for that process only after the user pressed Install.
            if (winget is not null && await ReportsAVersionAsync(winget, cancellation)) return await WingetAsync(winget, cancellation);
            return await GitHubMsiAsync(progress, cancellation);
        }

        return await UnixGuiScriptAsync(onLine, cancellation);
    }

    /// <summary>The sentence next to the button: which road, and what it will cost.</summary>
    public static string MethodKey(HostShellMethod method) => method switch
    {
        HostShellMethod.Winget => "HostShellMethodWinget",
        HostShellMethod.GitHubMsi => "HostShellMethodMsi",
        _ => "HostShellMethodUnixGui",
    };

    // ───────────────────────── Windows: winget ─────────────────────────

    private async Task<bool> ReportsAVersionAsync(string winget, CancellationToken cancellation)
    {
        try
        {
            var result = await runner.RunAsync(winget, ["--version"], cacheRoot,
                cancellation: cancellation, timeout: TimeSpan.FromSeconds(15), firstLineOnly: true);
            return result.Output.TrimStart().StartsWith('v');
        }
        catch (Exception ex) when (ex is TimeoutException or Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            // A timeout is exactly what "the stub quietly opened the Store" looks like. Fall back to the
            // official MSI instead of leaving the user staring at a window nobody asked for.
            runner.Write($"winget reported no version ({ex.GetType().Name}); falling back to the official GitHub MSI.");
            return false;
        }
    }

    private async Task<HostShellInstallResult> WingetAsync(string winget, CancellationToken cancellation)
    {
        // Elevation is winget's own (machine scope); wrapping it in a second runas would mean two UAC prompts.
        // While it downloads a large package it keeps printing progress, so no idle-based stall rule applies.
        var result = await runner.RunAsync(winget, WingetArguments, cacheRoot, cancellation: cancellation, timeout: ProcessRunner.Infinite);
        var text = $"{result.Output}\n{result.Error}";
        if (HostPowerShell.Probe().State == HostShellState.Missing)
        {
            // winget's HRESULT table is not decoded here. Only the retryable case earns its own sentence.
            if (result.ExitCode == 1602 || text.Contains("0x800704C7", StringComparison.OrdinalIgnoreCase))
                return new(HostShellInstallOutcome.Declined, HostShellMethod.Winget, "winget elevation was cancelled", result.ExitCode);
            return new(HostShellInstallOutcome.Failed, HostShellMethod.Winget, $"winget exit {result.ExitCode}", result.ExitCode);
        }

        // The exit code is not the verdict; the re-probe is. Same stance as EngineSetupService refusing a
        // false success when setup.ps1 exits 0 having installed nothing.
        return new(HostShellInstallOutcome.Ready, HostShellMethod.Winget, HostPowerShell.Probe().Describe(), result.ExitCode);
    }

    // ───────────────────────── Windows: official GitHub MSI ─────────────────────────

    private async Task<HostShellInstallResult> GitHubMsiAsync(IProgress<DownloadProgress>? progress, CancellationToken cancellation)
    {
        // Deliberately not routed through DownloadSources: those mirrors proxy Axmol engine releases only —
        // its own comment says so — and rewriting a third-party host would silently widen a setting the user
        // made about Axmol.
        var package = await ResolveWindowsPackageAsync(http, BuildTargets.HostArch, cancellation);
        if (!package.Usable) return new(HostShellInstallOutcome.Failed, HostShellMethod.GitHubMsi, string.Join(" ", package.Problems));

        var downloaded = await downloads.DownloadAsync(new Uri(package.MsiUrl!), package.Sha256!, cacheRoot, progress, cancellation);
        // DownloadManager names every cache file <sha>.zip. msiexec reads the file's content, not its
        // extension, but this is not worth betting on: hand it a real .msi and keep the cache for reuse.
        var msi = downloaded.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ? downloaded
            : CopyAs(downloaded, downloaded[..^4] + ".msi");
        var log = Path.Combine(logRoot, $"pwsh-msi-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");

        int exitCode;
        try
        {
            // RunElevatedAsync uses UseShellExecute, so there is no stdout to read — /log is not optional,
            // without it a failure would be undiagnosable.
            exitCode = await runner.RunElevatedAsync(MsiExec(), ["/i", msi, "/quiet", "/norestart", "/log", log], cacheRoot);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 1223 = ERROR_CANCELLED: the user pressed "No" on the UAC prompt.
            return new(HostShellInstallOutcome.Declined, HostShellMethod.GitHubMsi, "UAC was declined", ex.NativeErrorCode);
        }

        // 3010 means installed but a reboot is requested — still a success.
        if (exitCode is not (0 or 3010)) return new(HostShellInstallOutcome.Failed, HostShellMethod.GitHubMsi, $"msiexec exit {exitCode}; log: {log}", exitCode);

        var after = HostPowerShell.Probe();
        // The MSI edits the machine PATH, which this already-running process will never see. Only the install
        // directory itself can confirm the result (Probe looks there, not just on PATH).
        return after.State != HostShellState.Missing
            ? new(HostShellInstallOutcome.Ready, HostShellMethod.GitHubMsi, after.Describe(), exitCode)
            : new(HostShellInstallOutcome.Failed, HostShellMethod.GitHubMsi, $"msiexec reported success but no pwsh was found; log: {log}", exitCode);
    }

    /// <summary>
    /// Resolves the official latest release's Windows installer, including its SHA-256. <b>Does not throw</b>:
    /// every failure accumulates into the returned record, because offline, blocked, and rate-limited are the
    /// normal states of a developer machine's network.
    /// </summary>
    public static async Task<WindowsPowerShellPackage> ResolveWindowsPackageAsync(HttpClient client, string arch, CancellationToken cancellation = default)
    {
        var problems = new List<string>();
        var version = await FetchLatestVersionAsync(client, cancellation);
        if (version is null)
        {
            problems.Add($"GitHub could not report the latest release; using the built-in version {FallbackVersion}.");
            version = FallbackVersion;
        }

        var asset = $"PowerShell-{version}-win-{arch}.msi";
        var download = $"https://github.com/{Repository}/releases/download/v{version}/{asset}";
        // The digest file is fetched from the release's fixed download URL rather than from the API's
        // asset field: one less thing to parse, and it redirects (still HTTPS) to the same object store
        // DownloadManager re-verifies.
        var hashes = await FetchBytesAsync(client, $"https://github.com/{Repository}/releases/download/v{version}/hashes.sha256", cancellation);
        if (hashes.Bytes is null)
        {
            problems.Add($"Resolved version {version} but could not read its digest file ({string.Join(" ", hashes.Problems)}); Hub does not install a package it cannot verify.");
            return new(version, null, null, problems);
        }

        var digest = ParseHashes(hashes.Bytes, asset);
        if (digest is null) problems.Add($"The digest file has no line for {asset}.");
        return new(version, digest is null ? null : download, digest, problems);
    }

    private const string Repository = "PowerShell/PowerShell";

    private static readonly Regex DigestLine = new(@"^([0-9a-fA-F]{64})\s+\*?(.+?)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>
    /// Reads the <c>hashes.sha256</c> a release ships. Measured facts about that file: it is
    /// <b>UTF-16LE (BOM FF FE)</b>, each line is <c>&lt;64 hex&gt; *&lt;file name&gt;</c> (the <c>*</c> is git's
    /// binary marker), Windows asset names start with a capital P while osx/linux ones do not. So decoding is
    /// left to BOM detection and matching ignores case. Reading it as UTF-8 yields a string with a NUL between
    /// every character, no line matches, and the symptom is "the digest file has no line for this asset"
    /// forever, on a machine that is actually fine.
    /// </summary>
    public static string? ParseHashes(byte[] body, string assetName)
    {
        var text = Decode(body);
        foreach (Match match in DigestLine.Matches(text))
        {
            if (string.Equals(Path.GetFileName(match.Groups[2].Value.Trim()), assetName, StringComparison.OrdinalIgnoreCase))
            {
                return match.Groups[1].Value.ToLowerInvariant();
            }
        }

        return null;
    }

    private static string Decode(byte[] body)
    {
        // detectEncodingFromByteOrderMarks lets .NET switch to UTF-16 on its own — the only way this file reads correctly.
        using var reader = new StreamReader(new MemoryStream(body), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>Reads only <c>tag_name</c>. Returns null when the API is unreachable; the caller decides the fallback.</summary>
    private static async Task<string?> FetchLatestVersionAsync(HttpClient client, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        // api.github.com answers 403 to every request without a User-Agent.
        request.Headers.UserAgent.ParseAdd(AxmolHubUserAgent.Value);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            var tag = document.RootElement.TryGetProperty("tag_name", out var value) ? value.GetString() : null;
            return string.IsNullOrWhiteSpace(tag) ? null : tag.TrimStart('v', 'V');
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<(byte[]? Bytes, IReadOnlyList<string> Problems)> FetchBytesAsync(HttpClient client, string url, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(AxmolHubUserAgent.Value);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return (null, [$"HTTP {(int)response.StatusCode}"]);
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps) return (null, ["The download was redirected to an insecure URL."]);
            var declared = response.Content.Headers.ContentLength;
            // The digest file is a few dozen KB; a 1 MiB cap means "this is not the data we are reading".
            if (declared > EngineIndex.MaxBytes) return (null, [$"Response too large ({declared} bytes)."]);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, timeout.Token);
            return (buffer.ToArray(), []);
        }
        catch (Exception ex)
        {
            return (null, [ex.Message]);
        }
    }

    /// <summary>The 64-bit msiexec from the system directory: a 32-bit one would install the wrong package.</summary>
    private static string MsiExec() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");

    private static string CopyAs(string source, string target)
    {
        if (!File.Exists(target)) File.Copy(source, target);
        return target;
    }

    private async Task<HostShellInstallResult> UnixGuiScriptAsync(Action<string>? onLine, CancellationToken cancellation)
    {
        runner.Write("Downloading the PowerShell bootstrap: " + BootstrapUrl);
        var downloaded = await FetchBytesAsync(http, BootstrapUrl, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (downloaded.Bytes is null)
        {
            var reason = string.Join(" ", downloaded.Problems);
            var message = reason.Length > 0 ? $"Could not download {BootstrapUrl}: {reason}" : $"Could not download {BootstrapUrl}.";
            return new(HostShellInstallOutcome.Failed, HostShellMethod.UnixGuiScript, message, 1);
        }

        runner.Write("Running the PowerShell bootstrap with GUI sudo: " + BootstrapUrl);
        var result = await UnixSetupSession.RunPowerShellBootstrapAsync(runner,
            UnixSetupSession.ResolveSystemTool("sudo"), cancellation,
            scriptContent: Decode(downloaded.Bytes), onLine: onLine).ConfigureAwait(false);
        await HostEnvironment.RefreshAsync(cancellation).ConfigureAwait(false);
        var status = await HostPowerShell.ProbeVersionAsync(runner, HostPowerShell.Probe(), cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var ready = result.ExitCode == 0 && status.State == HostShellState.Ready;
        var detail = result.Error.Trim();
        if (detail.Length == 0 && result.ExitCode != 0) detail = $"PowerShell bootstrap exited with code {result.ExitCode}.";
        return new(ready ? HostShellInstallOutcome.Ready : HostShellInstallOutcome.Failed,
            HostShellMethod.UnixGuiScript, detail, result.ExitCode) { VerifiedStatus = status };
    }
}
