using System.Text.RegularExpressions;

namespace AxmolHub.Core;

public static partial class GitRepository
{
    private static readonly TimeSpan CloneIdleTimeout = TimeSpan.FromMinutes(3);
    private static readonly Regex CloneProgressLine = new(
        @"^([^:]+):\s*(\d{1,3})%(?:\s*\((\d+)/(\d+)\))?",
        RegexOptions.CultureInvariant);

    /// <summary>What one <c>git clone --progress</c> phase line measured: the percentage git printed for
    /// the phase it is in, and the completed/total item count behind that percentage when git printed one.</summary>
    public readonly record struct CloneProgress(string StageKey, int Percent, long? Current, long? Total);

    private static readonly string[] NetworkFailureMarkers =
    [
        "could not resolve host", "could not resolve hostname", "could not resolve proxy", "failed to connect",
        "connection refused", "connection timed out", "operation timed out", "network is unreachable", "connection reset",
        "SSL certificate problem", "certificate verification failed", "TLS connection",
    ];

    /// <summary>Validates a remote Git clone URL and extracts a safe default directory name from it.
    /// Accepts only <c>https://</c>, <c>http://</c>, <c>ssh://</c>, <c>git://</c> and SCP-like SSH URLs so
    /// unsafe schemes such as <c>ext::</c> or <c>file://</c> and option-shaped values (<c>-...</c>) are rejected.</summary>
    public static bool TryParseCloneFolderName(string? url, out string folderName)
    {
        folderName = "";
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.Trim();
        if (trimmed.StartsWith('-') || trimmed.IndexOf('\\') >= 0
            || trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return false;

        string pathPart;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.Scheme.ToLowerInvariant() is "https" or "http" or "ssh" or "git")
        {
            if (string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
                return false;
            pathPart = Uri.UnescapeDataString(uri.AbsolutePath);
        }
        else if (ScpPushUrl.IsMatch(trimmed))
        {
            var colon = trimmed.IndexOf(':');
            if (colon < 0 || colon + 1 >= trimmed.Length) return false;
            pathPart = trimmed[(colon + 1)..];
        }
        else
        {
            return false;
        }

        var segments = pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        var candidate = segments[^1];
        if (candidate.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            candidate = candidate[..^4];
        if (string.IsNullOrWhiteSpace(candidate) || candidate is "." or ".."
            || candidate.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || candidate.EndsWith('.') || candidate.EndsWith(' ')
            || candidate.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;

        folderName = candidate;
        return true;
    }

    /// <summary>Parses a single <c>git clone --progress</c> line into the phase percentage and item count git
    /// printed, or null for a line that reports no local progress. Server-side <c>remote:</c> phases are
    /// deliberately ignored: their counts describe the uploader, not what this clone has received or written.</summary>
    public static CloneProgress? ParseCloneProgress(string? line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        var text = line.StartsWith("stderr: ", StringComparison.Ordinal) ? line[8..] : line;
        CloneProgress? latest = null;
        foreach (var segment in text.Split('\r', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = CloneProgressLine.Match(segment.TrimStart());
            if (!candidate.Success
                || !int.TryParse(candidate.Groups[2].Value, out var percent) || percent is < 0 or > 100)
                continue;
            var stageKey = candidate.Groups[1].Value switch
            {
                "Receiving objects" => "GitReceivingObjects",
                "Resolving deltas" => "GitResolvingDeltas",
                "Updating files" => "GitUpdatingFiles",
                "Checking out files" => "GitCheckingOutFiles",
                _ => null,
            };
            if (stageKey is null) continue;

            long? current = null, total = null;
            if (candidate.Groups[3].Success
                && long.TryParse(candidate.Groups[3].Value, out var done)
                && long.TryParse(candidate.Groups[4].Value, out var count) && count > 0)
            {
                current = done;
                total = count;
            }
            latest = new CloneProgress(stageKey, percent, current, total);
        }
        return latest;
    }

    /// <summary>Returns the canonical public GitHub HTTPS URL when <paramref name="url"/> targets github.com over HTTPS
    /// without embedded credentials, query, or fragment; otherwise null.</summary>
    public static string? GitHubCloneUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var match = GitHubPushUrl.Match(url.Trim());
        if (!match.Success) return null;
        var path = match.Groups["repo"].Value;
        var name = path[(path.IndexOf('/') + 1)..];
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name is "" or "." or ".." ? null : GitHubOrigin + "/" + path;
    }

    /// <summary>Clones <paramref name="url"/> into a new directory at <paramref name="targetDirectory"/>.</summary>
    public static async Task<GitCommitResult> CloneAsync(string url, string targetDirectory,
        ProcessRunner runner, Action<string>? onLine = null, string? gitHubToken = null,
        CancellationToken cancellation = default)
    {
        var trimmed = (url ?? "").Trim();
        if (!TryParseCloneFolderName(trimmed, out _))
            return new(false, "clone-invalid-url", null);
        if (CommandShells.Resolve("git") is not { } git)
            return new(false, "git-missing", null);

        string fullTarget;
        string? parent;
        try
        {
            if (!Path.IsPathRooted(targetDirectory))
                return new(false, "clone-invalid-target", null);
            fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
            parent = Path.GetDirectoryName(fullTarget);
            if (string.IsNullOrWhiteSpace(parent))
                return new(false, "clone-invalid-target", null);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(false, "clone-invalid-target", ex.Message);
        }

        if (Directory.Exists(fullTarget) || File.Exists(fullTarget))
            return new(false, "clone-target-exists", fullTarget);

        try
        {
            Directory.CreateDirectory(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, "clone-failed", ex.Message);
        }

        var sensitive = new List<string>();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) && !string.IsNullOrEmpty(parsed.UserInfo))
        {
            sensitive.Add(parsed.UserInfo);
            var colon = parsed.UserInfo.IndexOf(':');
            if (colon >= 0 && colon + 1 < parsed.UserInfo.Length)
                sensitive.Add(parsed.UserInfo[(colon + 1)..]);
        }

        var args = new List<string> { "--no-pager" };
        var environment = PushEnvironment(nonInteractive: false);
        // Never hang waiting for stdin in a redirected child process, while still allowing desktop credential managers.
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GIT_ALLOW_PROTOCOL"] = "https:http:ssh:git";

        var credentialUrl = OperatingSystem.IsLinux() && gitHubToken is not null ? GitHubCloneUrl(trimmed) : null;
        await using var cache = credentialUrl is null ? null : new GitPushCredentialCache(git);
        if (cache is not null && credentialUrl is { } githubUrl)
        {
            environment["GIT_ASKPASS"] = "";
            environment["GCM_INTERACTIVE"] = "0";
            environment["GIT_ALLOW_PROTOCOL"] = "https";
            args.AddRange(cache.GitOptions(githubUrl));
            args.AddRange(["-c", $"http.{githubUrl}.sslVerify=true", "-c", $"http.{githubUrl}.extraHeader="]);
            sensitive.Add(gitHubToken!);
            if (await cache.TryStoreAsync(githubUrl, gitHubToken!, cancellation).ConfigureAwait(false) is { })
                return new(false, "git-auth-bridge", null);
        }

        args.AddRange(["clone", "--progress", "--", trimmed, fullTarget]);

        try
        {
            var result = await runner.RunAsync(git, args, parent,
                timeout: CloneIdleTimeout,
                overrides: environment,
                sensitiveValues: sensitive.Count > 0 ? sensitive : null,
                cancellation: cancellation,
                onLine: onLine,
                unsetEnvironment: ["GIT_CURL_VERBOSE", "GIT_SSL_NO_VERIFY"]).ConfigureAwait(false);
            if (result.ExitCode == 0 && Directory.Exists(fullTarget))
                return new(true, null, fullTarget);

            await CleanupPartialCloneAsync(fullTarget).ConfigureAwait(false);
            var combined = (result.Error + "\n" + result.Output).Trim();
            var isSsh = trimmed.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) || ScpPushUrl.IsMatch(trimmed);
            var key = ClassifyCloneFailure(isSsh, combined);
            return new(false, key, FirstText(result.Error, result.Output));
        }
        catch (OperationCanceledException)
        {
            await CleanupPartialCloneAsync(fullTarget).ConfigureAwait(false);
            throw;
        }
        catch (IdleTimeoutException)
        {
            await CleanupPartialCloneAsync(fullTarget).ConfigureAwait(false);
            return new(false, "clone-timeout", null);
        }
        catch (Exception ex)
        {
            await CleanupPartialCloneAsync(fullTarget).ConfigureAwait(false);
            return new(false, "clone-failed", ex.Message);
        }
    }

    private static string ClassifyCloneFailure(bool isSsh, string output)
    {
        bool Has(params string[] markers) => markers.Any(marker => output.Contains(marker, StringComparison.OrdinalIgnoreCase));
        if (isSsh && Has("permission denied", "host key verification failed")) return "push-ssh-auth";
        if (Has(NetworkFailureMarkers)) return "push-network";
        if (Has("Authentication failed", "could not read Username", "could not read Password",
            "requested URL returned error: 401", "requested URL returned error: 403"))
            return "push-auth";
        return "clone-failed";
    }

    private static async Task CleanupPartialCloneAsync(string targetDirectory)
    {
        if (!Directory.Exists(targetDirectory)) return;

        var pathToDelete = targetDirectory;
        var parent = Path.GetDirectoryName(targetDirectory);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            var trashPath = Path.Combine(
                parent,
                "." + Path.GetFileName(targetDirectory) + ".axmol-cleanup-" + Guid.NewGuid().ToString("N")[..8]);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Directory.Move(targetDirectory, trashPath);
                    pathToDelete = trashPath;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (!OperatingSystem.IsWindows() || attempt >= 2) break;
                    await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        // Wait briefly so small/test repos are removed before CloneAsync returns, while huge cancelled clones
        // settle promptly and finish deleting in the background instead of stalling the task row.
        var cleanup = Task.Run(() => DeleteDirectoryBestEffort(pathToDelete));
        await Task.WhenAny(cleanup, Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None))
            .ConfigureAwait(false);
    }

    private static void DeleteDirectoryBestEffort(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        var isReparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;
        if (isDirectory && !isReparsePoint)
        {
            try
            {
                foreach (var child in Directory.EnumerateFileSystemEntries(path))
                    DeleteDirectoryBestEffort(child);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var maxAttempts = OperatingSystem.IsWindows() ? 3 : 1;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                // Git marks .git/objects/pack/* read-only on Windows, which makes recursive Directory.Delete fail.
                if (OperatingSystem.IsWindows() && !isReparsePoint && (attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                if (isDirectory) Directory.Delete(path, recursive: false);
                else File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt + 1 >= maxAttempts) return;
                Thread.Sleep(50);
            }
        }
    }
}
