using Avalonia.Controls;
using Avalonia.Controls.Templates;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// One row of the toolchains table. Status is an already-localized string recomputed on every Reload so a
/// language switch updates all rows cleanly; Summary and Executable are kept separate so the cell template
/// can wrap diagnostics and style the path on its own secondary line.
/// </summary>
public sealed record ToolRow(string Name, string Status, string Summary, string? Executable)
{
    public bool HasExecutable => !string.IsNullOrWhiteSpace(Executable);
}

/// <summary>
/// The toolchains page.
///
/// **The tools table only displays status**: expected versions come from the engine's bundled
/// <c>1k/build.profiles</c>, installed status from the official install location
/// <c>&lt;engine&gt;/tools/external</c>. Installing those is not Hub's job — when needed, run the
/// engine's own <c>setup.ps1</c> (the button at the bottom of the page).
///
/// PowerShell is a host prerequisite. It can be installed separately or, on Unix, before running setup.
/// </summary>
public partial class ToolchainsPage : UserControl
{
    private readonly HubWorkspace _workspace;
    private bool _ready;

    /// <summary>For the XAML loader and design-time preview (missing it raises AVLN3001).</summary>
    public ToolchainsPage()
    {
        _workspace = null!;
        InitializeComponent();
    }

    public ToolchainsPage(HubWorkspace workspace)
    {
        _workspace = workspace;
        InitializeComponent();

        EnginePicker.ItemTemplate = new FuncDataTemplate<EngineEntry>((engine, _) => new TextBlock
        {
            Text = engine is null ? null : HubStrings.EngineName(engine),
        });

        _workspace.Changed += Reload;
        _workspace.ComponentsChanged += ReloadTools;
        _workspace.HostShellChanged += ReloadHostShell;

        ToolTargetPicker.SelectionChanged += async (_, _) =>
        {
            if (!_ready)
            {
                return;
            }

            await _workspace.ChangeToolTargetAsync(ToolTargetPicker.SelectedItem as BuildTarget);
        };

        EnginePicker.SelectionChanged += async (_, _) =>
        {
            if (!_ready)
            {
                return;
            }

            var engine = EnginePicker.SelectedItem as EngineEntry;
            // A toolchain belongs to a specific engine tree; don't re-probe if the value is unchanged (otherwise it forms a loop with Reload).
            var currentEngine = _workspace.ToolchainEngine;
            if (engine is null ? currentEngine is null : HubState.SameEnginePath(engine.Path, currentEngine?.Path))
            {
                return;
            }

            _workspace.SelectToolchainEngine(engine);
            var engineVersion = engine?.Version ?? "";
            var available = BuildTargets.ForHost(engineVersion);
            var selectedTarget = _workspace.ToolTarget is { } current && available.Contains(current)
                ? current
                : available[0];

            // Suppress ToolTargetPicker.SelectionChanged while rebinding its ItemsSource/SelectedItem;
            // otherwise it starts a concurrent verify task and makes the call below hit RefuseIfBusy().
            _ready = false;
            try
            {
                ToolTargetPicker.ItemsSource = available;
                ToolTargetPicker.SelectedItem = selectedTarget;
            }
            finally
            {
                _ready = true;
            }

            await _workspace.ChangeToolTargetAsync(selectedTarget);
        };

        RunEngineSetupButton.Click += async (_, _) => await RunEngineSetupAsync();
        VerifyButton.Click += async (_, _) => await _workspace.VerifyToolchainsAsync();
        InstallPwshButton.Click += async (_, _) => await InstallHostShellAsync();

        Reload();
        _ready = true;
    }

    /// <summary>
    /// On Unix, confirm and install missing PowerShell first, then confirm setup separately.
    /// </summary>
    private async Task RunEngineSetupAsync()
    {
        if (_workspace.Owner is null)
        {
            await _workspace.RunEngineSetupAsync();
            return;
        }

        var engine = _workspace.ToolchainEngine;
        // Asked before the confirmation, not after it: a question the user answers and then watches get
        // refused is worse than the greyed page this replaced, because it costs a click and gives no reason.
        if (_workspace.RefuseIfBusy())
        {
            return;
        }

        if (engine is not null && await _workspace.NeedsHostShellInstallAsync())
        {
            if (_workspace.RefuseIfBusy() || !HubState.SameEnginePath(_workspace.ToolchainEngine?.Path, engine.Path)) return;
            if (OperatingSystem.IsWindows())
            {
                await HubDialog.ShowAsync(_workspace.Owner, HubStrings.Get("RunEngineSetup"),
                    HubStrings.Get("EngineSetupNeedsPowerShell"));
                return;
            }

            if (!await InstallHostShellAsync(beforeSetup: true) || _workspace.RefuseIfBusy()) return;
        }

        if (engine is null ? _workspace.ToolchainEngine is not null : !HubState.SameEnginePath(_workspace.ToolchainEngine?.Path, engine.Path)) return;
        var hint = HubStrings.Get("EngineSetupHint");
        if (OperatingSystem.IsLinux()) hint += "\n\n" + HubStrings.Get("EngineSetupConfirmLinux");
        if (OperatingSystem.IsWindows()) hint += "\n\n" + HubStrings.Get("EngineSetupConfirmWindows");
        var prompt = engine is null ? hint : HubStrings.EngineName(engine) + "\n\n" + hint;
        var android = new CheckBox { Content = HubStrings.Get("EngineSetupInstallAndroid"), IsChecked = false };
        var wasm = new CheckBox { Content = HubStrings.Get("EngineSetupInstallWasm"), IsChecked = false };
        var options = new StackPanel { Spacing = 4, Children = { android, wasm } };
        if (await HubDialog.ShowAsync(_workspace.Owner, HubStrings.Get("RunEngineSetup"), prompt,
                HubDialogButtons.OkCancel, options: options) != HubDialogResult.Ok)
        {
            return;
        }

        if (engine is null ? _workspace.ToolchainEngine is null : HubState.SameEnginePath(_workspace.ToolchainEngine?.Path, engine.Path))
            await _workspace.RunEngineSetupAsync(android.IsChecked == true, wasm.IsChecked == true);
    }

    /// <summary>The toolchains-page portion of the WPF <c>Refresh()</c>.</summary>
    public void Reload()
    {
        if (_workspace is null)
        {
            return;
        }

        _ready = false;

        EnginePicker.ItemsSource = _workspace.State.OrderedEngines();
        var selectedEngine = _workspace.ToolchainEngine;
        EnginePicker.SelectedItem = selectedEngine;

        // The toolchain probe target follows the engine version: only v3 exposes dedicated targets like arm64/wasm64.
        // If the previously chosen ToolTarget is no longer in this version's list (e.g. v3's arm64 switched to v2), fall back to the first.
        var engineVersion = selectedEngine?.Version ?? "";
        var available = BuildTargets.ForHost(engineVersion);
        var selectedTarget = _workspace.ToolTarget is { } current && available.Contains(current)
            ? current
            : available[0];
        ToolTargetPicker.ItemsSource = available;
        ToolTargetPicker.SelectedItem = selectedTarget;
        _workspace.ToolTarget = selectedTarget;
        ToolTargetHint.Text = _workspace.ToolTargetHint;

        ReloadTools();
        ReloadHostShell();
        _ready = true;
    }

    /// <summary>
    /// The host-shell card. The sentence is built here rather than bound: like the tools table it must be
    /// recomputed on a language switch (a <c>DynamicResource</c> on a formatted string would not re-format), and
    /// the executable path is a fact, not copy, so it is appended after localization instead of put in a key.
    /// </summary>
    private void ReloadHostShell()
    {
        if (_workspace is null)
        {
            return;
        }

        var status = _workspace.HostShell;
        var sentence = status.State switch
        {
            HostShellState.Ready => string.Format(HubStrings.Get(status.StatusKey), status.Version),
            HostShellState.TooOld => string.Format(HubStrings.Get(status.StatusKey), status.Version, HostPowerShell.MinimumVersion),
            _ => HubStrings.Get(status.StatusKey),
        };
        HostShellStatus.Text = status.Executable is { Length: > 0 } path ? sentence + "\n" + path : sentence;
        InstallPwshButton.IsVisible = status.Installable;
    }

    private async Task<bool> InstallHostShellAsync(bool beforeSetup = false)
    {
        if (_workspace.RefuseIfBusy() || _workspace.Owner is not { } owner) return false;

        var prompt = HubStrings.Get(HostPowerShellInstaller.MethodKey(_workspace.HostShellPlan));
        if (beforeSetup) prompt += "\n\n" + HubStrings.Get("HostShellBeforeSetup");
        if (await HubDialog.ShowAsync(owner, HubStrings.Get("InstallPowerShell7"), prompt, HubDialogButtons.OkCancel) != HubDialogResult.Ok)
            return false;

        return await _workspace.InstallHostShellAsync();
    }

    private void ReloadTools()
    {
        ToolsGrid.ItemsSource = _workspace.Components.Select(component => new ToolRow(
            component.Name,
            HubStrings.Get(component.Status.ToString()),
            component.Executable is null
                ? component.Details
                : component.Details.Split('\n')[0].Trim(),
            component.Executable)).ToArray();
    }
}
