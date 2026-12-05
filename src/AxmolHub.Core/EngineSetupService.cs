namespace AxmolHub.Core;

/// <summary>Options passed to the official <c>setup.ps1</c>.</summary>
public sealed record SetupOptions(string? Platform = null, bool UpdateAdt = false);

/// <summary>
/// The outcome of environment preparation.
///
/// Deliberately **does not** invent criteria on the Hub side: only the outcomes that can be traced to
/// verbatim engine-script text are classified separately; everything else falls into
/// <see cref="Failed"/> and leaves the engine's original text for the user to read.
/// </summary>
public enum SetupOutcome
{
    Success,

    /// <summary>Developer Mode is off on Windows 10+. After setup.ps1 opens the settings page it **<c>exit 0</c>** — the exit code is a false success.</summary>
    DeveloperModeBlocked,

    /// <summary>Requires elevation (changing the execution policy / installing tools); the UAC prompt was not accepted.</summary>
    NeedsElevation,

    /// <summary>PowerShell is needed to run setup.</summary>
    NeedsPowerShell,

    /// <summary>The script lacks the switch that prevents persistent environment changes.</summary>
    UnsupportedHubSetup,

    Cancelled,
    Failed,
}

public sealed record SetupResult(SetupOutcome Outcome, int ExitCode, string Output, string Error)
{
    public bool Succeeded => Outcome == SetupOutcome.Success;

    public string Describe() => Outcome switch
    {
        SetupOutcome.Success => "Engine setup completed.",
        SetupOutcome.DeveloperModeBlocked => "Windows Developer Mode is off. setup.ps1 opened the settings page and exited 0 without preparing tools. Enable it and run setup again.",
        SetupOutcome.NeedsElevation => "setup.ps1 needs elevation (execution policy or tool install) and the UAC prompt was not accepted.",
        SetupOutcome.NeedsPowerShell => "setup.ps1 needs PowerShell 7 (pwsh) on this host before it can prepare tools.",
        SetupOutcome.UnsupportedHubSetup => EngineCommandLine.UnsupportedSetupMessage + " Update the engine before running setup from Hub.",
        SetupOutcome.Cancelled => "Engine setup was cancelled.",
        _ => $"Engine setup failed (exit {ExitCode}).",
    };
}

/// <summary>
/// Environment preparation — the only implementation is **running the engine's own <c>setup.ps1</c>**.
///
/// The Hub does not download or install any toolchain: installation is the responsibility of
/// <c>1k/1kiss.ps1</c>, landing in <c>&lt;engine&gt;/tools/external</c>, with version source of truth
/// <see cref="BuildProfile"/>. All this does is three things: run the command, **classify the outcome
/// correctly**, and leave the original text for the user.
///
/// The one exception sits outside the engine tree and is a precondition of this class rather than part of it:
/// the host's own PowerShell (<see cref="HostPowerShellInstaller"/>). <c>setup.ps1</c> needs pwsh to exist
/// before it can do anything. Installation, if needed, is a separate confirmed operation before <see cref="RunAsync"/>.
/// </summary>
public sealed class EngineSetupService(EngineCommandLine commandLine, string stateRoot)
{
    // The two markers below are taken from verbatim setup.ps1 text, not guessed:
    //   setup.ps1:128  'axmol: Developer Mode is currently disabled on this Windows 10+ device.'
    //   setup.ps1:201  "Setting system installed powershell execution policy ... please click 'YES' on UAC dialog"
    private const string DeveloperModeMarker = "Developer Mode is currently disabled";
    private const string ElevationMarker = "please click 'YES' on UAC dialog";
    private const string PowerShellMarker = "pwshi.sh";

    // Keep host-specific setup receipts outside the engine tree. A partial tools/external download
    // says nothing about successful Linux dependency installation.
    private static string EnginePath(EngineEntry engine) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(engine.Path));

    private static string EngineToken(EngineEntry engine) => ProjectService.EngineInstallationToken(engine with { Path = EnginePath(engine) });

    private string ReceiptPath(EngineEntry engine)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(EnginePath(engine))));
        return Path.Combine(stateRoot, "engine-setup", key + ".json");
    }

    private sealed record LinuxSetupReceipt(string EngineToken, string Machine, DateTimeOffset CompletedAt);

    private static string MachineIdentity
    {
        get
        {
            // Some minimal distributions have no machine-id yet; do not make setup depend on it.
            try
            {
                if (File.Exists("/etc/machine-id"))
                {
                    var id = File.ReadAllText("/etc/machine-id").Trim();
                    if (id.Length > 0) return id;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall back to MachineName when /etc/machine-id is unreadable or a broken symlink.
            }
            return Environment.MachineName;
        }
    }

    internal bool IsLinuxInitialized(EngineEntry engine, string machine)
    {
        var receipt = StateStore.ReadJson<LinuxSetupReceipt>(ReceiptPath(engine));
        return receipt?.EngineToken == EngineToken(engine) && receipt.Machine == machine;
    }

    internal void WriteLinuxReceipt(EngineEntry engine, string machine)
        => StateStore.WriteJson(ReceiptPath(engine), new LinuxSetupReceipt(EngineToken(engine), machine, DateTimeOffset.UtcNow));

    public async Task<SetupResult> RunAsync(EngineEntry engine, SetupOptions options, CancellationToken cancellation = default,
        Action<string>? onLine = null, Action<string, string>? onCommand = null)
    {
        if (!File.Exists(Path.Combine(engine.Path, "setup.ps1")))
        {
            return new(SetupOutcome.Failed, 0, "", $"Engine tree has no setup.ps1: {engine.Path}");
        }

        // A data directory may be copied to another host; never inherit that host's initialization.
        var machine = OperatingSystem.IsLinux() ? MachineIdentity : "";
        var linuxFirstRun = OperatingSystem.IsLinux() && !IsLinuxInitialized(engine, machine);
        ProcessResult result;
        bool dependenciesInstalled;
        try
        {
            (result, dependenciesInstalled) = await commandLine.RunSetupAsync(engine, options, linuxFirstRun, cancellation, onLine, onCommand);
        }
        catch (PowerShellRequiredException ex)
        {
            return new(SetupOutcome.NeedsPowerShell, 1, "", ex.Message);
        }
        catch (System.ComponentModel.Win32Exception ex) when (!OperatingSystem.IsWindows())
        {
            // If pwsh disappeared after probing, the same host-shell action is the way to recover.
            return new(SetupOutcome.NeedsPowerShell, ex.NativeErrorCode, "", $"pwsh could not be started for setup.ps1: {ex.Message}");
        }

        var text = result.Output + "\n" + result.Error;
        var outcome = result.ExitCode == 2 && result.Error.Trim() == EngineCommandLine.UnsupportedSetupMessage
            ? SetupOutcome.UnsupportedHubSetup : Classify(result.ExitCode, text);
        cancellation.ThrowIfCancellationRequested();
        if (linuxFirstRun && dependenciesInstalled && outcome == SetupOutcome.Success)
            WriteLinuxReceipt(engine, machine);
        return new(outcome, result.ExitCode, result.Output, result.Error);
    }

    /// <summary>
    /// Classification relies only on **verbatim text the engine itself prints**. In particular: with
    /// Developer Mode off, setup.ps1 does <c>exit 0</c>; looking only at the exit code would treat it
    /// as a successful preparation — a false success that must be seen through.
    /// </summary>
    private static SetupOutcome Classify(int exitCode, string text)
    {
        if (text.Contains(DeveloperModeMarker, StringComparison.Ordinal)) return SetupOutcome.DeveloperModeBlocked;
        if (text.Contains(ElevationMarker, StringComparison.Ordinal)) return SetupOutcome.NeedsElevation;
        if (text.Contains(PowerShellMarker, StringComparison.Ordinal) && exitCode != 0) return SetupOutcome.NeedsPowerShell;
        return exitCode == 0 ? SetupOutcome.Success : SetupOutcome.Failed;
    }
}
