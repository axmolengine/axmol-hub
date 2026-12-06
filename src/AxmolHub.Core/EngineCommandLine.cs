namespace AxmolHub.Core;

/// <summary>
/// The **single entry point** from the Hub to the engine command line.
///
/// Invocation rule: <c>axmol [subcmd] args</c>. Hub invokes the engine's own
/// <c>tools/cmdline/axmol.ps1</c> directly through an encoded inline command. This initializes UTF-8
/// before the host writes anything and preserves colon-bearing dash values through pwsh's CLI parser.
///
/// The key difference from before the rework: **no longer builds its own build environment**. Previously the
/// Hub hand-assembled <c>INCLUDE</c>/<c>LIB</c>/<c>PATH</c> in C# (standing in for vcvars) and pinned the
/// tools in its own data root; now the environment inherits the parent process, and the toolchain is prepared
/// by the engine's own setup/1kiss — both system VS and the engine tree's <c>tools/external</c> are located by
/// the engine. The Hub only maps arguments and judges results.
/// </summary>
public sealed class EngineCommandLine(ProcessRunner runner)
{
    /// <summary>Use the engine's supported pwsh version on Windows, never fall back to Windows PowerShell 5.1.</summary>
    private async Task<string> ShellAsync(CancellationToken cancellation)
    {
        var status = HostPowerShell.Probe();
        if (OperatingSystem.IsWindows() && status.State == HostShellState.Unknown)
            status = await HostPowerShell.ProbeVersionAsync(runner, status, cancellation).ConfigureAwait(false);
        if (status.Executable is null || (OperatingSystem.IsWindows() && status.State != HostShellState.Ready))
            throw new PowerShellRequiredException($"PowerShell 7 (pwsh {HostPowerShell.MinimumVersion} or later) is required to run Axmol. {status.Describe()}");
        return status.Executable;
    }

    private static string CommandScript(EngineEntry engine) => Path.Combine(engine.Path, "tools", "cmdline", "axmol.ps1");

    public async Task<ProcessResult> RunAsync(EngineEntry engine, AxmolInvocation invocation, string workingDirectory,
        CancellationToken cancellation = default, TimeSpan? timeout = null, IReadOnlyDictionary<string, string>? environment = null,
        Action<string>? onLine = null, Action<string, string>? onCommand = null)
    {
        await HostEnvironment.EnsureAsync(cancellation).ConfigureAwait(false);
        StateStore.ValidateEngine(engine.Path, engine.Channel);
        var arguments = new List<string> { "-NonInteractive" };
        if (OperatingSystem.IsWindows()) arguments.AddRange(["-ExecutionPolicy", "Bypass"]);
        // Initialize UTF-8 before the first host write: changing it inside the engine is too late
        // once PowerShell has cached its host writer's encoding. Reuse the inline invocation for all
        // arguments; -File (and -CommandWithArgs) splits colon-bearing dash values such as -DROOT=C:\\SDK.
        // Encoded commands otherwise serialize information records (Write-Host) as CLIXML on stderr.
        arguments.AddRange(["-OutputFormat", "Text", "-EncodedCommand",
            Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(
                CommandShell.Utf8Preamble + ";" + InlineInvocation(invocation)))]);
        var overrides = new Dictionary<string, string>();
        if (environment is not null)
            foreach (var entry in environment) overrides[entry.Key] = entry.Value;
        overrides["AX_ROOT"] = engine.Path;
        overrides["AX_HUB_ENGINE_ENTRY"] = CommandScript(engine);
        if (!Directory.Exists(Path.Combine(engine.Path, ".git")))
        {
            // Release ZIPs have no git history. The engine probes git and otherwise leaves its
            // failed exit code in LASTEXITCODE, even after a successful PowerShell-only command.
            // Keep the old wrapper's process-local git masking without touching the host PATH.
            var separator = Path.PathSeparator;
            var path = overrides.TryGetValue("PATH", out var suppliedPath) ? suppliedPath : HostEnvironment.PathValue;
            overrides["PATH"] = string.Join(separator, path.Split(separator, StringSplitOptions.RemoveEmptyEntries)
                .Where(directory => !File.Exists(Path.Combine(directory, "git.exe"))
                                    && !File.Exists(Path.Combine(directory, "git"))));
        }

        var shell = await ShellAsync(cancellation).ConfigureAwait(false);
        runner.Write("axmol: " + invocation);
        onCommand?.Invoke(TextEol.ToLf(invocation.ToString()), TextEol.ToLf(workingDirectory));
        // environment: null = inherit the parent environment plus the shared macOS host PATH. The engine depends
        // on system VS / its own tools/external. When environment is passed it acts only as an **override**
        // (e.g. ANDROID_SERIAL to select a device), not as a rebuilt environment.
        // The timeout semantics = how long with no output before judging a stall (default 10 minutes), not a
        // wall-clock cap on the whole command; compiling the whole engine never times out as long as it keeps
        // printing, so don't pass an arbitrary 2-hour total here.
        var result = await runner.RunAsync(shell, arguments, workingDirectory,
            environment: null, cancellation, timeout, overrides: overrides, onLine: onLine).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ProcessFailedException($"{invocation.CommandName} failed (exit {result.ExitCode}).",
                result.ExitCode, result.Output, result.Error);
        }

        return result;
    }

    private static string InlineInvocation(AxmolInvocation invocation)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        var tokens = new List<string>();
        if (invocation.ExplicitSubCommand is { } subCommand) tokens.Add(Quote(subCommand));
        var expectsValue = false;
        foreach (var value in invocation.Arguments)
        {
            var isOption = !expectsValue && value.StartsWith('-')
                && value.TrimStart('-') is { Length: > 0 } name && name.All(char.IsLetterOrDigit);
            tokens.Add(isOption ? value : Quote(value));
            expectsValue = isOption && value is "-p" or "-d" or "-l" or "-m" or "-a" or "-cc"
                or "-xc" or "-xb" or "-sdk" or "-t";
        }
        return "& $env:AX_HUB_ENGINE_ENTRY " + string.Join(' ', tokens) + "; exit $LASTEXITCODE";
    }

    internal const string UnsupportedSetupMessage = "This engine setup.ps1 does not support -hub.";

    // Inspect the top-level parameter, not comments or a nested function's parameters.
    internal const string SetupScriptInspection = $$"""
        $axHubTokens = $null; $axHubErrors = $null
        $axHubAst = [System.Management.Automation.Language.Parser]::ParseFile($env:AX_HUB_SETUP_PATH, [ref]$axHubTokens, [ref]$axHubErrors)
        if ($axHubErrors.Count -gt 0) {
            [Console]::Error.WriteLine(($axHubErrors -join "`n"))
            exit 2
        }
        if ($null -eq $axHubAst.ParamBlock -or 'hub' -notin @($axHubAst.ParamBlock.Parameters.Name.VariablePath.UserPath)) {
            [Console]::Error.WriteLine('{{UnsupportedSetupMessage}}')
            exit 2
        }
        """;

    /// <summary>
    /// Runs the engine's official setup with <c>-hub</c>, which keeps AX_ROOT and PATH process-local.
    /// Returns the exit status and original output for the service to classify. On Linux it also reports
    /// whether a system package install actually completed, not just whether the whole script exited 0.
    /// </summary>
    internal async Task<(ProcessResult Process, bool LinuxDependenciesInstalled)> RunSetupAsync(
        EngineEntry engine, SetupOptions options, bool linuxFirstRun, CancellationToken cancellation,
        Action<string>? onLine, Action<string, string>? onCommand)
    {
        await HostEnvironment.EnsureAsync(cancellation).ConfigureAwait(false);
        StateStore.ValidateEngine(engine.Path, engine.Channel);
        var shell = await ShellAsync(cancellation).ConfigureAwait(false);
        var setupScript = Path.Combine(engine.Path, "setup.ps1");
        if (OperatingSystem.IsLinux())
            return await UnixSetupSession.RunLinuxSetupAsync(runner, shell, setupScript, options, linuxFirstRun,
                UnixSetupSession.ResolveSystemTool("sudo"), cancellation, onLine, onCommand).ConfigureAwait(false);

        var prefix = new List<string> { "-NonInteractive" };
        if (OperatingSystem.IsWindows()) prefix.AddRange(["-ExecutionPolicy", "Bypass"]);
        var environment = new Dictionary<string, string> { ["AX_ROOT"] = engine.Path, ["AX_HUB_SETUP_PATH"] = setupScript };
        var inspection = await runner.RunAsync(shell, prefix.Concat(["-NoProfile", "-Command", SetupScriptInspection]), engine.Path,
            environment: null, cancellation, overrides: environment).ConfigureAwait(false);
        if (inspection.ExitCode != 0) return (inspection, false);

        environment.Remove("AX_HUB_SETUP_PATH");
        var arguments = prefix.Concat(SetupScriptArguments(setupScript, options)).ToArray();
        runner.Write($"axmol setup: {string.Join(' ', arguments)}");
        onCommand?.Invoke(TextEol.ToLf(shell + " " + string.Join(" ", arguments.Select(
            argument => System.Text.Json.JsonSerializer.Serialize(argument)))), TextEol.ToLf(engine.Path));
        var result = await runner.RunAsync(shell, arguments, engine.Path, environment: null, cancellation,
            overrides: environment, onLine: onLine).ConfigureAwait(false);
        return (result, false);
    }

    /// <summary>Builds arguments for the engine's setup script, including its no-persistent-AX_ROOT switch.</summary>
    public static IReadOnlyList<string> SetupScriptArguments(string setupScript, SetupOptions options)
    {
        var arguments = new List<string> { "-File", setupScript, "-hub" };
        if (options.Platform is { Length: > 0 } platform) arguments.AddRange(["-p", platform]);
        if (options.UpdateAdt) arguments.Add("-updateAdt");
        return arguments;
    }
}

internal sealed class PowerShellRequiredException(string message) : InvalidOperationException(message);
