using System.Net;
using System.Text;
using AxmolHub.Core;
using static CheckSupport;

internal static class HostShellChecks
{
    internal static async Task RunAsync(string root, string[] args)
    {
        // The official hashes.sha256 measures out as UTF-16LE (BOM FF FE) with line format `<64hex> *<file name>`,
        // and Windows asset names are capitalised while osx/linux ones are lower-case. Read it as UTF-8 you get a
        // string with a NUL between every character, the regex matches no line at all, and the symptom is "this entry
        // is never in the checksum file". So both encodings have to pass below.
        var msiDigest = "958838ff55091e1c8705d89efed0cc7e8245a3a6ef6c0ccfae20015227108ad8";
        var zipDigest = "02fe458be20493fbdf43f61ea20610b811ee6c738ab1676c61b9cfcd1a33c860";
        var osxDigest = "64950d0f9a11f890c57199ec5e0f340f8f5fe2bbc9df43c35aed66e3d16d76bb";
        var version = HostPowerShellInstaller.FallbackVersion;
        var msiAsset = $"PowerShell-{version}-win-x64.msi";
        var hashesText = string.Join("\r\n", $"{msiDigest} *{msiAsset}", $"{zipDigest} *PowerShell-{version}-win-x64.zip", $"{osxDigest} *powershell-{version}-osx-arm64.pkg", $"deadbeef *powershell-{version}-linux-x64.tar.gz", $"fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff *PowerShell-{version}-win-arm64.msi");
        var utf16 = new byte[]
        {
            0xFF,
            0xFE
        }.Concat(Encoding.Unicode.GetBytes(hashesText)).ToArray();
        Check(HostPowerShellInstaller.ParseHashes(utf16, msiAsset) == msiDigest, "The release's UTF-16 digest file yields the Windows MSI digest");
        Check(HostPowerShellInstaller.ParseHashes(Encoding.UTF8.GetBytes(hashesText), msiAsset) == msiDigest, "The same body encoded as UTF-8 also parses (BOM detection covers both)");
        Check(HostPowerShellInstaller.ParseHashes(utf16, $"PowerShell-{version}-win-arm64.msi")is null, "A line whose digest is shorter than 64 hex digits is discarded, never used");
        Check(HostPowerShellInstaller.ParseHashes(utf16, $"powershell-{version}-osx-arm64.pkg") == osxDigest, "The lowercase osx asset name in the same file still resolves (mixed case is the official fact)");
        Check(HostPowerShellInstaller.ParseHashes(utf16, $"PowerShell-{version}-win-x86.msi")is null, "An asset the digest file does not list returns no digest");
        Check(HostPowerShellInstaller.ParseHashes(utf16, $"PowerShell-{version}-WIN-X64.MSI") == msiDigest, "Asset matching ignores case, so Hub's spelling cannot fail on capitalization alone");
        Check(HostPowerShellInstaller.WingetArguments.SequenceEqual(["install", "--id", "Microsoft.PowerShell", "--source", "winget", "--accept-source-agreements", "--accept-package-agreements", "--silent", "--disable-interactivity"]), "The winget argument list is unchanged; --disable-interactivity is required because Hub's child has no console");
        // Probe: no spawn, no network, and every status means something self-consistent. The 200ms budget is a guard
        // for the future — whoever slips `pwsh --version` into this path adds one process per page refresh.
        var probeStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var hostShell = HostPowerShell.Probe();
        var probeElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(probeStart);
        Check(probeElapsed < TimeSpan.FromMilliseconds(200), $"Probe() answers instantly with no process and no network ({probeElapsed.TotalMilliseconds:F1} ms on this host)");
        Check(hostShell.State is not HostShellState.Missing || hostShell.Executable is null, "A Missing verdict carries no path");
        Check(hostShell.Executable is null || File.Exists(hostShell.Executable), $"The pwsh path Probe reports really exists ({hostShell.Executable ?? "no pwsh on this host"})");
        Check(hostShell.State is not (HostShellState.Ready or HostShellState.TooOld) || hostShell.Version is not null, "Ready and TooOld both require a version; without one the verdict is Unknown, never a guess");
        Check(hostShell.State is not HostShellState.Unknown || hostShell.Executable is not null && hostShell.Version is null, "Unknown means found-but-unversioned, kept strictly apart from Missing");
        Check(hostShell.Installable == (hostShell.State != HostShellState.Ready), "Installable is exactly the opposite of Ready, so Unknown still offers a re-check");
        if (CommandShells.Resolve("pwsh")is not null)
            Check(hostShell.State is not HostShellState.Missing, "Probe cannot report Missing while pwsh is on PATH: Hub keeps one answer to 'is pwsh there'");
        Check(HostPowerShell.Evaluate(HostPowerShell.MinimumVersion) == HostShellState.Ready && HostPowerShell.Evaluate("7.6.6") == HostShellState.Ready && HostPowerShell.Evaluate("7.3.9") == HostShellState.TooOld && HostPowerShell.Evaluate(null) == HostShellState.Unknown, $"The version floor is {HostPowerShell.MinimumVersion}, taken from pwshi.sh's pwsh_min_ver so Hub and the engine agree");
        Check(HostPowerShell.Normalize("7.6.6.500") == "7.6.6" && HostPowerShell.Normalize("7.4.0") == "7.4.0", "The fourth FileVersion segment (7.6.6 measures 7.6.6.500) is trimmed so the UI matches `pwsh --version`");
        // ProbeVersionAsync is the only host-shell path that may start a process, so both of its promises need a
        // witness: it must not re-spawn when a version is already known, and an "found, no version" status must
        // come back decided — from the version resource on Windows, from `pwsh --version` (~190 ms measured)
        // elsewhere. Both routes have to agree with Evaluate(), or the card and the floor disagree.
        var shellRunner = new ProcessRunner(_ =>
        {
        });
        if (hostShell.Executable is { } shellPath)
        {
            var carried = new HostShellStatus(HostShellState.Ready, shellPath, "7.6.6");
            var shortStart = System.Diagnostics.Stopwatch.GetTimestamp();
            Check(await HostPowerShell.ProbeVersionAsync(shellRunner, carried) == carried && System.Diagnostics.Stopwatch.GetElapsedTime(shortStart) < TimeSpan.FromMilliseconds(80), "A status that already carries a version is returned untouched — no second process per re-check");
            var resolvedVersion = await HostPowerShell.ProbeVersionAsync(shellRunner, new HostShellStatus(HostShellState.Unknown, shellPath));
            Check(resolvedVersion.Version is not null && HostPowerShell.Evaluate(resolvedVersion.Version) == resolvedVersion.State, $"一个「找到了但没版本」的判定会被补全，且状态跟着版本走（本机 {resolvedVersion.Version} / {resolvedVersion.State}）");
        }

        Check(await HostPowerShell.ProbeVersionAsync(shellRunner, new HostShellStatus(HostShellState.Missing)) == new HostShellStatus(HostShellState.Missing), "没有可执行文件时这一步直接返回，不去起一个必然失败的进程");
        // Interactive directory terminal plans: pure cross-platform resolution with injected lookups.
        var winDir = @"C:\Projects\My Game\";
        var winPlans = TerminalLauncher.CandidatesFor(
            "Windows",
            winDir,
            resolve: name => name switch { "wt" => @"C:\Apps\wt.exe", "pwsh" => @"C:\Program Files\PowerShell\7\pwsh.exe", _ => null },
            getVariable: name => name == "ComSpec" ? @"C:\Windows\System32\cmd.exe" : null,
            fileExists: _ => true);
        Check(winPlans.Count == 4
              && winPlans[0].Executable == @"C:\Apps\wt.exe"
              && winPlans[0].Arguments.SequenceEqual(["-d", @"C:\Projects\My Game"])
              && winPlans[1].Executable == @"C:\Program Files\PowerShell\7\pwsh.exe"
              && winPlans[1].Arguments.Length == 0
              && winPlans[2].Executable.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase)
              && winPlans[3].Executable == @"C:\Windows\System32\cmd.exe",
            "Windows terminal plans prioritize wt -d (with trailing separator trimmed), then pwsh, Windows PowerShell, and ComSpec");

        var macPlans = TerminalLauncher.CandidatesFor("macOS", "/tmp/my game/");
        Check(macPlans.Count == 1
              && macPlans[0].Executable == "/usr/bin/open"
              && macPlans[0].Arguments.SequenceEqual(["-a", "Terminal", "/tmp/my game"])
              && macPlans[0].WaitForExit,
            "macOS opens Terminal via /usr/bin/open -a Terminal without requiring Automation permissions");

        var linuxCustom = TerminalLauncher.CandidatesFor(
            "Linux",
            "/tmp/my game/",
            resolve: name => name is "kitty" or "konsole" or "x-terminal-emulator" or "wezterm" or "xterm" ? "/usr/bin/" + name : null,
            getVariable: name => name == "TERMINAL" ? "kitty" : null,
            fileExists: _ => true);
        Check(linuxCustom.Count == 5
              && linuxCustom[0].Executable == "/usr/bin/kitty" && linuxCustom[0].Arguments.SequenceEqual(["--directory", "/tmp/my game"])
              && linuxCustom[1].Executable == "/usr/bin/x-terminal-emulator" && linuxCustom[1].Arguments.Length == 0
              && linuxCustom[2].Executable == "/usr/bin/konsole" && linuxCustom[2].Arguments.SequenceEqual(["--workdir", "/tmp/my game"])
              && linuxCustom[3].Executable == "/usr/bin/wezterm" && linuxCustom[3].Arguments.SequenceEqual(["start", "--cwd", "/tmp/my game"])
              && linuxCustom[4].Executable == "/usr/bin/xterm" && linuxCustom[4].Arguments.Length == 0,
            "Linux honors $TERMINAL first without duplication and uses each emulator's working-directory convention");

        Check(TerminalLauncher.CandidatesFor("Linux", "/tmp/my game", _ => null, _ => null, _ => false).Count == 0,
            "Linux returns no candidates when no terminal emulator exists on PATH");

        if (OperatingSystem.IsWindows())
        {
            var planned = HostPowerShellInstaller.WingetOnPath();
            using var planClient = new HttpClient(new FixtureHandler(utf16));
            var planInstaller = new HostPowerShellInstaller(planClient, new ProcessRunner(_ =>
            {
            }), new DownloadManager(planClient, _ =>
            {
            }), root, root);
            Check(planInstaller.Plan() == (planned ? HostShellMethod.Winget : HostShellMethod.GitHubMsi), "Windows plans winget when it is on PATH and the official MSI when it is not (this host: " + (planned ? "winget present" : "no winget") + ")");
        }
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            using var planClient = new HttpClient(new FixtureHandler(utf16));
            var planInstaller = new HostPowerShellInstaller(planClient, shellRunner, new DownloadManager(planClient, _ => { }), root, root);
            Check(planInstaller.Plan() == HostShellMethod.UnixGuiScript,
                "Unix PowerShell installation uses the managed GUI bootstrap");
            await CheckLinuxBootstrapAsync(root, shellRunner);
        }

        // Official package resolution: every failure lands in Problems instead of throwing (offline / rate-limited /
        // blocked is the normal case), and **no digest means no URL** — DownloadManager hard-requires HTTPS+SHA-256,
        // so this must never open a "download without a digest" hole for it.
        using (var hashesOnly = new HttpClient(new FixtureHandler(utf16)))
        {
            // A single fixture: the API request also receives this UTF-16 text → JSON parsing fails → falls back to the
            // built-in version, while the hashes request still receives it → the digests do resolve. That exercises
            // exactly the "must still be installable when the API is unavailable" path.
            var package = await HostPowerShellInstaller.ResolveWindowsPackageAsync(hashesOnly, "x64");
            Check(package.Version == version, "Falls back to the built-in MSI version " + version + " when the GitHub API cannot be reached");
            Check(package.Usable && package.MsiUrl!.EndsWith(msiAsset, StringComparison.Ordinal), "The fallback version still arrives with a digest and a URL: " + package.MsiUrl);
            Check(package.Problems.Count > 0, "Falling back is itself reported, so nobody thinks an outdated pin was the latest release");
        }

        using (var noDigest = new HttpClient(new FixtureHandler(Encoding.UTF8.GetBytes($$"""{"tag_name":"v9.9.9","assets":[]}"""))))
        {
            var package = await HostPowerShellInstaller.ResolveWindowsPackageAsync(noDigest, "x64");
            Check(package.Version == "9.9.9", "When the API answers, tag_name becomes the version (leading v stripped)");
            Check(!package.Usable && package.MsiUrl is null && package.Sha256 is null, "No digest means no URL: Hub never installs a package it cannot verify");
            Check(package.Problems.Count > 0, "The reason lands in Problems, where the UI turns it into one sentence");
        }

        using (var rateLimited = new HttpClient(new StatusCodeHandler(HttpStatusCode.Forbidden)))
        {
            var package = await HostPowerShellInstaller.ResolveWindowsPackageAsync(rateLimited, "x64");
            Check(!package.Usable && package.Problems.Count > 0, "A 403 from api.github.com (no User-Agent, or rate-limited) goes to Problems instead of throwing");
        }

        // HostEnvironment: dynamic NUL-framed shell output parsing drops startup chatter, subshell internals, and
        // secret-shaped variables while keeping arbitrary user toolchain variables; expands Unix tilde entries and
        // fills workspace engine fallbacks safely.
        var framed = "welcome banner\n\0AxmolHub.HostEnv\0"
            + "PATH=/opt/axmol/tools/cmdline:~/.dotnet/tools\0"
            + "AX_ROOT=/opt/axmol\0"
            + "VCPKG_ROOT=/opt/vcpkg\0"
            + "SHLVL=2\0"
            + "PWD=/tmp\0"
            + "OPENAI_API_KEY=sk-secret-must-drop\0"
            + "GITHUB_TOKEN=ghp-secret-must-drop\0"
            + "AxmolHub.HostEnv.End\0";
        var parsedEnv = HostEnvironment.ParseShellOutput(framed);
        Check(parsedEnv is not null
              && parsedEnv.Path == "/opt/axmol/tools/cmdline:~/.dotnet/tools"
              && parsedEnv.Variables.TryGetValue("AX_ROOT", out var parsedAxRoot) && parsedAxRoot == "/opt/axmol"
              && parsedEnv.Variables.TryGetValue("VCPKG_ROOT", out var parsedVcpkg) && parsedVcpkg == "/opt/vcpkg"
              && !parsedEnv.Variables.ContainsKey("SHLVL")
              && !parsedEnv.Variables.ContainsKey("PWD")
              && !parsedEnv.Variables.ContainsKey("OPENAI_API_KEY")
              && !parsedEnv.Variables.ContainsKey("GITHUB_TOKEN"),
            "HostEnvironment.ParseShellOutput dynamically keeps user toolchain variables while dropping shell internals and secrets");
        Check(HostEnvironment.ParseShellOutput("chatter without marker") is null
              && HostEnvironment.ParseShellOutput("\0AxmolHub.HostEnv\0PATH=/usr/bin\0") is null,
            "HostEnvironment.ParseShellOutput rejects incomplete or markerless shell output");
        var mergedUnix = HostEnvironment.MergePathSegments(
            ["/opt/axmol/tools/cmdline:~/.dotnet/tools", "/usr/bin:/opt/axmol/tools/cmdline"],
            ["/usr/local/share/dotnet", "/Users/dev/.dotnet/tools"],
            ignoreCase: false, home: "/Users/dev", separatorOverride: ':');
        Check(mergedUnix == "/opt/axmol/tools/cmdline:/Users/dev/.dotnet/tools:/usr/bin:/usr/local/share/dotnet",
            "HostEnvironment.MergePathSegments expands ~/ entries, preserves priority order, and deduplicates");

        var fakeEngine = Path.Combine(root, "fake-engine");
        var fakeCmdline = Path.Combine(fakeEngine, "tools", "cmdline");
        Directory.CreateDirectory(fakeCmdline);
        var childEnv = new Dictionary<string, string?>(StringComparer.Ordinal) { ["PATH"] = "/usr/bin" };
        HostEnvironment.ApplyWorkspaceEngine(childEnv, fakeEngine);
        Check(childEnv["PATH"]!.Contains(fakeCmdline, StringComparison.Ordinal) && childEnv["AX_ROOT"] == fakeEngine,
            "HostEnvironment.ApplyWorkspaceEngine appends tools/cmdline and fills unset AX_ROOT");

        // Exercise the real prompt and process wiring with a fake sudo so no package manager or
        // password dialog can run. String checks cannot catch a misplaced automatic yes.
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && hostShell.Executable is { } pwsh)
            await CheckLinuxSetupAsync(root, pwsh);

        var setupStateRoot = Path.Combine(root, "setup-receipt-test");
        if (Directory.Exists(setupStateRoot)) Directory.Delete(setupStateRoot, recursive: true);
        var setupService = new EngineSetupService(new EngineCommandLine(shellRunner), setupStateRoot);
        var engineNoSlash = new EngineEntry("3.0.0", fakeEngine.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), "release");
        var engineWithSlash = new EngineEntry("3.0.0", engineNoSlash.Path + Path.DirectorySeparatorChar, "release");
        Check(!setupService.IsLinuxInitialized(engineNoSlash, "machine-a"),
            "Linux system dependencies are not assumed installed without a receipt");
        setupService.WriteLinuxReceipt(engineNoSlash, "machine-a");
        Check(setupService.IsLinuxInitialized(engineWithSlash, "machine-a")
              && !setupService.IsLinuxInitialized(engineNoSlash, "machine-b"),
            "A Linux receipt matches the same engine with a trailing separator but not a different machine");

        Console.WriteLine($"{count} host-shell checks passed. No installers or password dialogs were run.");
    }

    private static async Task CheckLinuxBootstrapAsync(string root, ProcessRunner runner)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var bootstrap = Path.Combine(root, "PowerShell bootstrap.sh");
        var sudo = Path.Combine(root, "bootstrap-sudo");
        File.WriteAllText(bootstrap, """
            sudo_cmd=$(command -v sudo)
            $sudo_cmd dpkg -i "$HOME/.1kiss/powershell_fixture.deb"
            $sudo_cmd apt install -f --allow-unauthenticated --yes powershell
            printf '%s\n' continued
            """ + "\n");
        File.WriteAllText(sudo, """
            #!/bin/sh
            [ -x "$SUDO_ASKPASS" ] && [ -f "$AX_HUB_SETUP_ACTIVE" ] || exit 4
            if [ "$*" = "-A DEBIAN_FRONTEND=noninteractive /usr/bin/dpkg --unpack $HOME/.1kiss/powershell_fixture.deb" ]; then
                printf '%s\n' package-unpacked
                exit 0
            fi
            [ "$*" = '-A DEBIAN_FRONTEND=noninteractive /usr/bin/apt-get install -f --yes powershell -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold' ] || exit 3
            printf '%s\n' package-started
            for attempt in 1 2 3 4 5; do
                if [ -e "$AX_HUB_SETUP_STOP" ]; then
                    printf '%s\n' package-finished
                    exit 0
                fi
                /bin/sleep 1
            done
            exit 5
            """ + "\n");
        File.SetUnixFileMode(sudo, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var unpacked = false;
        var finished = false;
        var continued = false;
        var cancelled = false;
        try
        {
            await UnixSetupSession.RunPowerShellBootstrapAsync(runner, sudo, stop.Token, localFixture: bootstrap, onLine: line =>
            {
                if (line == "package-unpacked") unpacked = true;
                if (line == "package-started") stop.Cancel();
                if (line == "package-finished") finished = true;
                if (line == "continued") continued = true;
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { cancelled = true; }
        Check(unpacked && cancelled && finished && !continued,
            "Linux's bootstrap resolves GUI sudo, preserves apt verification, and waits for package management on cancel");

        var macSudo = Path.Combine(root, "mac-sudo");
        File.WriteAllText(macSudo, "#!/bin/sh\nprintf 'sudo %s\\n' \"$*\"\n");
        File.SetUnixFileMode(macSudo, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var macOk = await UnixSetupSession.RunPowerShellBootstrapAsync(runner, macSudo, CancellationToken.None,
            scriptContent: "sudo xattr -rd com.apple.quarantine \"$HOME/.1kiss/powershell-7.6.10-osx-arm64.pkg\"\n"
                + "sudo installer -pkg \"$HOME/.1kiss/powershell-7.6.10-osx-arm64.pkg\" -target /\n");
        var macTraversal = await UnixSetupSession.RunPowerShellBootstrapAsync(runner, macSudo, CancellationToken.None,
            scriptContent: "sudo installer -pkg \"$HOME/.1kiss/powershell-7.6.10/../../evil.pkg\" -target /\n");
        Check(macOk.ExitCode == 0 && macOk.Output.Contains("/usr/sbin/installer -pkg", StringComparison.Ordinal)
              && macTraversal.ExitCode == 2 && !macTraversal.Output.Contains("/usr/sbin/installer", StringComparison.Ordinal),
            "Unix bootstrap runs downloaded script content directly and restricts macOS installer paths");
    }

    private static async Task CheckLinuxSetupAsync(string root, string pwsh)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var setup = Path.Combine(root, "fake-engine", "setup.ps1");
        var sudo = Path.Combine(root, "fake-sudo");
        const string fixture = """
            param([switch]$hub)
            Write-Host 'Are want remove host windows path from WSL? (Y/n)' -NoNewline
            $wsl = Read-Host
            Write-Host 'Install Axmol Linux dependencies (one-time)? (y/N)' -NoNewline
            $depends = Read-Host
            if ($depends -eq 'y' -and $args[1] -ne 'manual') { sudo apt-get install --allow-unauthenticated --yes example-package }
            if ($args[1] -eq 'helper') { sudo apt-get install -y unzip }
            if ($args[1] -eq 'unexpected') { sudo mv /tmp/a /etc/wsl.conf }
            Write-Output "setup=$hub, $wsl/$depends [$($args -join '|')]"
            """;
        File.WriteAllText(setup, TextEol.ToLf(fixture));
        File.WriteAllText(sudo, "#!/bin/sh\nprintf 'sudo %s\\n' \"$*\"\n");
        File.SetUnixFileMode(sudo, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var runner = new ProcessRunner(_ => { });
        const string platform = "cli’s 'target'";
        var (first, installed) = await UnixSetupSession.RunLinuxSetupAsync(runner, pwsh, setup,
            new SetupOptions(platform), true, sudo, CancellationToken.None);
        Check(first.ExitCode == 0 && installed && first.Output.Contains($"setup=True, n/y [-p|{platform}]", StringComparison.Ordinal)
              && first.Output.Contains("sudo -A -v", StringComparison.Ordinal)
              && first.Output.Contains("sudo -A DEBIAN_FRONTEND=noninteractive /usr/bin/apt-get install --yes example-package", StringComparison.Ordinal),
            "Linux only accepts the dependency prompt, verifies packages and passes the CLI platform verbatim. " + first.Error.Trim());

        var (repeat, repeatedInstall) = await UnixSetupSession.RunLinuxSetupAsync(runner, pwsh, setup,
            new SetupOptions(), false, sudo, CancellationToken.None);
        var (manual, manualInstall) = await UnixSetupSession.RunLinuxSetupAsync(runner, pwsh, setup,
            new SetupOptions("manual"), true, sudo, CancellationToken.None);
        Check(repeat.ExitCode == 0 && !repeatedInstall && repeat.Output.Contains("setup=True, n/n []", StringComparison.Ordinal)
              && !repeat.Output.Contains("sudo -A", StringComparison.Ordinal) && manual.ExitCode == 0 && !manualInstall,
            "Default setup omits the platform; repeated setup does not authenticate or earn a receipt without installing dependencies");

        var (helper, helperMarked) = await UnixSetupSession.RunLinuxSetupAsync(runner, pwsh, setup,
            new SetupOptions("helper"), false, sudo, CancellationToken.None);
        var (unexpected, unexpectedMarked) = await UnixSetupSession.RunLinuxSetupAsync(runner, pwsh, setup,
            new SetupOptions("unexpected"), false, sudo, CancellationToken.None);
        Check(helper.ExitCode == 0 && !helperMarked
              && helper.Output.Contains("sudo -A DEBIAN_FRONTEND=noninteractive /usr/bin/apt-get install -y unzip", StringComparison.Ordinal)
              && unexpected.ExitCode != 0 && !unexpectedMarked && !unexpected.Output.Contains("sudo -A", StringComparison.Ordinal),
            "Repeated Linux setup permits 1kiss helper packages without writing a dependency receipt and still rejects unexpected sudo commands");

        File.WriteAllText(sudo, """
            #!/bin/sh
            [ "$2" != -v ] || exit 0
            printf '%s\n' package-started
            for attempt in 1 2 3 4 5; do
                if [ -e "$AX_HUB_SETUP_STOP" ]; then
                    printf '%s\n' package-finished
                    exit 0
                fi
                /bin/sleep 1
            done
            exit 3
            """ + "\n");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var finished = false;
        var setupContinued = false;
        var cancelled = false;
        try
        {
            await UnixSetupSession.RunLinuxSetupAsync(runner, pwsh, setup, new SetupOptions(platform), true, sudo, stop.Token,
                line =>
                {
                    if (line == "package-started") stop.Cancel();
                    if (line == "package-finished") finished = true;
                    if (line.StartsWith("setup=", StringComparison.Ordinal)) setupContinued = true;
                });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { cancelled = true; }
        Check(cancelled && finished && !setupContinued,
            "Stopping Linux setup waits for the active system package command and does not continue setup");

        File.WriteAllText(setup, TextEol.ToLf(fixture.Replace("Are want remove host windows path from WSL? (Y/n)",
            "Unrecognized setup prompt (Y/n)", StringComparison.Ordinal)));
        var (unknown, unknownInstall) = await UnixSetupSession.RunLinuxSetupAsync(runner, pwsh, setup,
            new SetupOptions(platform), true, sudo, CancellationToken.None);
        Check(unknown.ExitCode != 0 && !unknownInstall && !unknown.Output.Contains("sudo -A", StringComparison.Ordinal),
            "An unknown Linux setup prompt is rejected before authenticating");

        File.WriteAllText(setup, "param([switch]$updateAdt)\nWrite-Output 'legacy setup ran'\n");
        var (legacy, legacyInstall) = await UnixSetupSession.RunLinuxSetupAsync(runner, pwsh, setup,
            new SetupOptions(platform), true, sudo, CancellationToken.None);
        Check(legacy.ExitCode == 2 && legacy.Error.Trim() == EngineCommandLine.UnsupportedSetupMessage
              && !legacyInstall && !legacy.Output.Contains("legacy setup ran", StringComparison.Ordinal),
            "An engine without -hub is rejected before any setup code can run");
    }
}
