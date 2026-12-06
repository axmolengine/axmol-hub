using System.Text;

namespace AxmolHub.Core;

/// <summary>Provides process-local GUI sudo for Unix engine setup and host PowerShell installation.</summary>
internal sealed class UnixSetupSession : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("axmolhub-setup-").FullName;

    private string AskpassPath => Path.Combine(_directory, "askpass.sh");
    private string StopPath => Path.Combine(_directory, "stop");
    private string ActivePath => Path.Combine(_directory, "sudo-active");
    private string InstalledPath => Path.Combine(_directory, "packages-installed");

    // Never search the inherited or engine-modified PATH for a program that will read a password.
    internal static string? ResolveSystemTool(string name)
        => new[] { "/usr/bin/", "/bin/" }.Select(path => path + name).FirstOrDefault(File.Exists);

    public static async Task<(ProcessResult Process, bool LinuxDependenciesInstalled)> RunLinuxSetupAsync(
        ProcessRunner runner, string shell, string setupScript, SetupOptions options, bool firstRun, string? sudo,
        CancellationToken cancellation, Action<string>? onLine = null, Action<string, string>? onCommand = null)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        cancellation.ThrowIfCancellationRequested();
        using var session = new UnixSetupSession();
        var environment = await session.PrepareAskpassAsync(sudo, LinuxPasswordCommand(), cancellation).ConfigureAwait(false);
        setupScript = Path.GetFullPath(setupScript);
        var workingDirectory = Path.GetDirectoryName(setupScript)!;
        environment["AX_ROOT"] = workingDirectory;
        environment["AX_HUB_SETUP_PATH"] = setupScript;
        environment["AX_HUB_SETUP_PLATFORM"] = options.Platform ?? "";
        environment["AX_HUB_SETUP_INSTALLED"] = session.InstalledPath;
        var command = CommandShell.Utf8Preamble + "\n" + EngineCommandLine.SetupScriptInspection + "\n" + PowerShellPreamble
            + "\ntry {\n    $global:LASTEXITCODE = 0\n    & ($axHubAst.GetScriptBlock()) -hub"
            + (options.Platform is { Length: > 0 } ? " -p $env:AX_HUB_SETUP_PLATFORM" : "")
            + (options.UpdateAdt ? " -updateAdt" : "")
            + "\n    if (!$?) { if ($LASTEXITCODE) { exit $LASTEXITCODE }; exit 1 }\n} catch {\n    [Console]::Error.WriteLine($_.ToString())\n    exit 1\n}\nexit 0";
        var arguments = new[] { "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(TextEol.ToLf(command))) };
        runner.Write($"axmol setup: Linux system dependencies {(firstRun ? "requested" : "already initialized; skipped")}.");
        onCommand?.Invoke(TextEol.ToLf(shell + " " + string.Join(' ', arguments.Select(
            argument => System.Text.Json.JsonSerializer.Serialize(argument)))), TextEol.ToLf(workingDirectory));
        var process = await runner.RunAsync(shell, arguments, workingDirectory, cancellation: cancellation,
            overrides: environment, onLine: onLine, standardInput: firstRun ? "y\n" : "n\n",
            deferStop: () => session.RequestStop(runner, onLine)).ConfigureAwait(false);
        return (process, File.Exists(session.InstalledPath));
    }

    internal static async Task<ProcessResult> RunPowerShellBootstrapAsync(ProcessRunner runner,
        string? sudo, CancellationToken cancellation, string? localFixture = null, string? scriptContent = null,
        Action<string>? onLine = null)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        cancellation.ThrowIfCancellationRequested();
        using var session = new UnixSetupSession();
        string bootstrapPath;
        if (localFixture is { Length: > 0 })
        {
            bootstrapPath = localFixture;
        }
        else if (scriptContent is not null)
        {
            bootstrapPath = Path.Combine(session._directory, "pwshi.sh");
            await File.WriteAllTextAsync(bootstrapPath, TextEol.ToLf(scriptContent), new UTF8Encoding(false), cancellation).ConfigureAwait(false);
        }
        else
        {
            throw new ArgumentException("Either localFixture or scriptContent is required.");
        }

        var passwordCommand = OperatingSystem.IsMacOS() ? MacOsPasswordCommand : LinuxPasswordCommand();
        var environment = await session.PrepareAskpassAsync(sudo, passwordCommand, cancellation).ConfigureAwait(false);
        return await runner.RunAsync("/bin/bash", ["-p", "-c", BootstrapCommand, "axmolhub-pwsh", bootstrapPath],
            session._directory, cancellation: cancellation, overrides: environment, onLine: onLine,
            deferStop: () => session.RequestStop(runner, onLine)).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, string>> PrepareAskpassAsync(string? sudo, string passwordCommand, CancellationToken cancellation)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // A successful dialog writes only to sudo's private pipe, never to Hub. Check the stop request
        // again before releasing its response, in case the user cancelled while the dialog was open.
        var script = "#!/bin/sh\nset +x\nPATH=/usr/bin:/bin\nexport PATH\n[ ! -e \"$AX_HUB_SETUP_STOP\" ] || exit 1\n"
            + "answer=$(\n" + passwordCommand + "\n) || exit $?\n"
            + "[ ! -e \"$AX_HUB_SETUP_STOP\" ] || exit 1\nprintf '%s\\n' \"$answer\"\n";
        await File.WriteAllTextAsync(AskpassPath, TextEol.ToLf(script), cancellation).ConfigureAwait(false);
        File.SetUnixFileMode(AskpassPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new()
        {
            ["AX_HUB_SETUP_SUDO"] = sudo ?? "",
            ["AX_HUB_SETUP_STOP"] = StopPath,
            ["AX_HUB_SETUP_ACTIVE"] = ActivePath,
            ["SUDO_ASKPASS"] = AskpassPath,
        };
    }

    private static string LinuxPasswordCommand()
    {
        var timeout = ResolveSystemTool("timeout");
        if (timeout is null) return "echo 'Axmol Hub: install coreutils timeout to use sudo GUI authentication.' >&2\nexit 1";
        var zenity = ResolveSystemTool("zenity");
        var kdialog = ResolveSystemTool("kdialog");
        var dialog = zenity is not null ? $"{zenity} --entry --hide-text --title='Axmol Hub' --text=\"$1\""
            : kdialog is not null ? $"{kdialog} --title 'Axmol Hub' --password \"$1\"" : null;
        return dialog is null
            ? "echo 'Axmol Hub: install zenity or kdialog to use sudo GUI authentication.' >&2\nexit 1"
            : $"exec {timeout} --kill-after=5s 120s {dialog} </dev/null";
    }

    private const string MacOsPasswordCommand = """
        exec /usr/bin/osascript - "$1" <<'APPLESCRIPT'
        on run argv
            set answer to display dialog (item 1 of argv) with title "Axmol Hub — Install PowerShell 7" default answer "" buttons {"Cancel", "OK"} default button "OK" cancel button "Cancel" giving up after 120 with hidden answer
            if gave up of answer then error number -128
            return text returned of answer
        end run
        APPLESCRIPT
        """;

    // Source the bootstrap so its direct sudo calls and Linux's `command -v sudo` both resolve to the
    // same function. The engine owns the downloads and package decisions; this only vets and runs sudo.
    private const string BootstrapCommand = """
        PATH=/usr/bin:/bin:/usr/sbin:/sbin:/usr/local/bin:/opt/homebrew/bin
        export PATH
        sudo() {
            case "$1:$2:$#" in
                xattr:-rd:4)
                    case "$3:$4" in
                        com.apple.quarantine:"$HOME"/.1kiss/powershell-*.pkg)
                            case "${4#"$HOME"/.1kiss/}" in */*) exit 2 ;; esac
                            set -- /usr/bin/xattr "$2" "$3" "$4" ;;
                        *) exit 2 ;;
                    esac ;;
                installer:-pkg:5)
                    case "$3:$4:$5" in
                        "$HOME"/.1kiss/powershell-*.pkg:-target:/)
                            case "${3#"$HOME"/.1kiss/}" in */*) exit 2 ;; esac
                            set -- /usr/sbin/installer "$2" "$3" "$4" "$5" ;;
                        *) exit 2 ;;
                    esac ;;
                apt-get:update:2) set -- /usr/bin/apt-get update ;;
                apt-get:install:4)
                    [ "$3:$4" = '-y:curl' ] || exit 2
                    set -- DEBIAN_FRONTEND=noninteractive /usr/bin/apt-get install -y curl ;;
                dpkg:-i:3)
                    case "$3" in
                        "$HOME"/.1kiss/powershell_*.deb)
                            case "${3#"$HOME"/.1kiss/}" in */*) exit 2 ;; esac
                            # Let the following apt fix-broken step resolve dependencies and configure PowerShell.
                            set -- DEBIAN_FRONTEND=noninteractive /usr/bin/dpkg --unpack "$3" ;;
                        "$HOME"/.1kiss/libicu*.deb)
                            case "${3#"$HOME"/.1kiss/}" in */*) exit 2 ;; esac
                            set -- DEBIAN_FRONTEND=noninteractive /usr/bin/dpkg --force-confdef --force-confold -i "$3" ;;
                        *) exit 2 ;;
                    esac ;;
                apt:install:5|apt:install:6)
                    # Do not carry --allow-unauthenticated from older engine bootstraps.
                    case "$*" in
                        'apt install -f --yes powershell'|'apt install -f --allow-unauthenticated --yes powershell') ;;
                        *) exit 2 ;;
                    esac
                    set -- DEBIAN_FRONTEND=noninteractive /usr/bin/apt-get install -f --yes powershell \
                        -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold ;;
                ln:-s:4)
                    [ "$3:$4" = "$HOME/.1kiss/powershell/pwsh:/usr/local/bin/pwsh" ] || exit 2
                    set -- /usr/bin/ln -s "$3" "$4" ;;
                *) printf '%s\n' 'Axmol Hub: unexpected privileged PowerShell bootstrap command.' >&2; exit 2 ;;
            esac
            if [ -z "$AX_HUB_SETUP_SUDO" ]; then
                printf '%s\n' 'Axmol Hub: installing PowerShell requires system sudo.' >&2
                exit 1
            fi
            local status=0
            : > "$AX_HUB_SETUP_ACTIVE" || exit 1
            if [ ! -e "$AX_HUB_SETUP_STOP" ]; then
                "$AX_HUB_SETUP_SUDO" -A "$@" </dev/null || status=$?
            fi
            /bin/rm -f "$AX_HUB_SETUP_ACTIVE" || exit 1
            [ ! -e "$AX_HUB_SETUP_STOP" ] || exit 1
            [ "$status" -eq 0 ] || exit "$status"
        }
        bootstrap=$1
        set --
        . "$bootstrap"
        """;

    // The child publishes the active flag before checking our stop flag. Either it sees the stop
    // request and never launches sudo, or we see sudo is active and wait for it to return.
    private bool RequestStop(ProcessRunner runner, Action<string>? onLine)
    {
        try { using var stop = File.Create(StopPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            runner.Write("Could not signal Unix setup to stop safely: " + ex.Message);
        }
        if (!File.Exists(ActivePath)) return false;
        const string message = "Waiting for sudo to return before stopping setup.";
        runner.Write(message);
        onLine?.Invoke(message);
        return true;
    }

    private const string PowerShellPreamble = """
        # Consume the one Hub answer before running anything that could read stdin. Bind yes to the
        # reviewed prompt's source location, not to the order Read-Host calls happen to run in.
        $axHubFirst = [Console]::ReadLine() -ceq 'y'
        $axHubDependencyPrompt = 'Install Axmol Linux dependencies (one-time)? (y/N)'
        $axHubOptionalPrompts = @(
            'Are want add tsinghua mirror for speed up package install in china region? (y/N)'
            'Are want remove host windows path from WSL? (Y/n)'
            'Are want disable systemd to solve Arch WSL graphics issue? (Y/n)'
        )
        $axHubReads = $axHubAst.FindAll({
            param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and
                ($node.GetCommandName() -split '\\')[-1] -eq 'Read-Host'
        }, $true)
        $axHubPrompts = @{}
        foreach ($read in $axHubReads) {
            $statement = $read.Parent.Parent
            if ($read.GetCommandName() -ne 'Read-Host' -or $read.CommandElements.Count -ne 1 -or $read.Parent.PipelineElements.Count -ne 1 -or
                $statement -isnot [System.Management.Automation.Language.AssignmentStatementAst]) { continue }
            $statements = $statement.Parent.Statements
            if ($null -eq $statements -or ($index = $statements.IndexOf($statement)) -le 0) { continue }
            $previous = $statements[$index - 1]
            if ($previous -isnot [System.Management.Automation.Language.PipelineAst] -or $previous.PipelineElements.Count -ne 1) { continue }
            $write = $previous.PipelineElements[0]
            if ($write -isnot [System.Management.Automation.Language.CommandAst] -or $write.GetCommandName() -ne 'Write-Host' -or
                $write.CommandElements.Count -ne 3 -or $write.CommandElements[2].ParameterName -ne 'NoNewline' -or
                $write.CommandElements[1] -isnot [System.Management.Automation.Language.StringConstantExpressionAst]) { continue }
            $prompt = $write.CommandElements[1].Value.TrimEnd()
            if ($prompt -ceq $axHubDependencyPrompt -or $prompt -cin $axHubOptionalPrompts) {
                $axHubPrompts["$($read.Extent.StartLineNumber):$($read.Extent.StartColumnNumber)"] = $prompt
            }
        }
        $axHubDependencyQuestions = @($axHubPrompts.Values | Where-Object { $_ -ceq $axHubDependencyPrompt }).Count
        if ($axHubPrompts.Count -ne $axHubReads.Count -or $axHubDependencyQuestions -gt 1) {
            [Console]::Error.WriteLine('Axmol Hub: unrecognized setup prompts. Run setup.ps1 -hub in a terminal to answer them yourself.')
            exit 2
        }
        $axHubState = @{ Accepted = $false }
        function Read-Host {
            $prompt = $axHubPrompts["$($MyInvocation.ScriptLineNumber):$($MyInvocation.OffsetInLine)"]
            if ($MyInvocation.ScriptName -cne $axHubAst.Extent.File -or !$prompt) {
                throw 'Axmol Hub: unrecognized setup prompt. Run setup.ps1 -hub in a terminal to answer it yourself.'
            }
            if ($prompt -ceq $axHubDependencyPrompt -and $axHubFirst -and !$axHubState.Accepted) {
                $axHubState.Accepted = $true
                Write-Host 'y'
                return 'y'
            }
            Write-Host 'n'
            return 'n'
        }

        function Invoke-AxHubSudo {
            if (!$env:AX_HUB_SETUP_SUDO) { throw 'Axmol Hub: Linux dependency setup requires system sudo.' }
            [IO.File]::WriteAllText($env:AX_HUB_SETUP_ACTIVE, '')
            try {
                if ([IO.File]::Exists($env:AX_HUB_SETUP_STOP)) { throw 'Axmol Hub: setup stopped before running sudo.' }
                & $env:AX_HUB_SETUP_SUDO -A @args
                if ($LASTEXITCODE -ne 0) { throw "Axmol Hub: sudo failed (exit $LASTEXITCODE); authentication or the system package command did not complete." }
            } finally {
                [IO.File]::Delete($env:AX_HUB_SETUP_ACTIVE)
            }
            # Check after clearing the flag: any stop that saw us active must be observed here.
            if ([IO.File]::Exists($env:AX_HUB_SETUP_STOP)) { throw 'Axmol Hub: setup stopped after sudo returned.' }
        }

        # Package installation is the only elevation handled here. In particular, answering no to a
        # mirror or WSL prompt cannot accidentally authorize a sudo command in those branches.
        # 1k/1kiss.ps1 may still install small host helper packages (unzip, p7zip-full, nasm) on
        # later runs after setup.ps1's one-time Linux dependency prompt has already been skipped.
        function sudo {
            $action = "$($args[0]) $($args[1])"
            $installs = $action -cin @('apt-get install', 'pacman -S', 'dnf install')
            $helperInstall = ($args.Length -eq 4 -and $action -ceq 'apt-get install' -and $args[2] -ceq '-y' -and $args[3] -cin @('unzip', 'p7zip-full', 'nasm')) -or
                ($args.Length -eq 5 -and $action -ceq 'pacman -S' -and $args[2] -ceq '--needed' -and $args[3] -ceq '--noconfirm' -and $args[4] -ceq 'unzip')
            if (!$helperInstall -and (!$axHubState.Accepted -or (!$installs -and $action -cne 'apt-get update'))) {
                throw 'Axmol Hub: unexpected privileged setup command. Run setup.ps1 -hub in a terminal to review it.'
            }
            $packageTool = "/usr/bin/$($args[0])"
            $packageArgs = $args[1..($args.Length - 1)]
            if ($action -ceq 'apt-get install') {
                # Keep apt's package verification on, and do not wait for debconf or dpkg input.
                $aptArgs = @($packageArgs | Where-Object { $_ -cne '--allow-unauthenticated' })
                Invoke-AxHubSudo 'DEBIAN_FRONTEND=noninteractive' $packageTool @aptArgs -o 'Dpkg::Options::=--force-confdef' -o 'Dpkg::Options::=--force-confold'
            } else {
                Invoke-AxHubSudo $packageTool @packageArgs
            }
            if ($installs -and !$helperInstall) { [IO.File]::WriteAllText($env:AX_HUB_SETUP_INSTALLED, '') }
        }

        if ($axHubFirst -and $axHubDependencyQuestions -eq 1) {
            try { Invoke-AxHubSudo -v }
            catch {
                [Console]::Error.WriteLine('Axmol Hub: sudo validation did not complete. Setup was not started. ' + $_.Exception.Message)
                exit 1
            }
        }
        """;

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
