using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>Confirms the cost and scope before compiling the engine libraries.</summary>
public sealed class EngineBuildWindow : Window
{
    private readonly ComboBox _target;
    private readonly ComboBox _configuration;
    private readonly string? _requiredConfiguration;
    private readonly Func<BuildTarget, string, PrebuiltAvailability>? _inspectPrebuilt;
    private readonly TextBlock _prebuiltStatus = new()
    {
        Name = "PrebuiltStatusText",
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false,
    };
    private readonly BuildCleanupChoice _cleanup;
    private IDisposable? _prebuiltStatusForeground;

    private EngineBuildWindow(EngineEntry engine, IReadOnlyList<BuildTarget> targets, string? requiredConfiguration,
        Func<BuildTarget, string, PrebuiltAvailability>? inspectPrebuilt)
    {
        _requiredConfiguration = requiredConfiguration;
        _inspectPrebuilt = inspectPrebuilt;
        _target = new ComboBox { ItemsSource = targets, SelectedIndex = 0, MinWidth = 200 };
        _configuration = new ComboBox
        {
            ItemsSource = BuildConfigurations.All,
            SelectedItem = requiredConfiguration ?? "Release",
            IsEnabled = requiredConfiguration is null,
            MinWidth = 200,
        };
        _cleanup = new BuildCleanupChoice(() => _target.SelectedItem is BuildTarget target
            ? BuildCleanup.ForEngine(engine, target) : null);
        _target.SelectionChanged += (_, _) =>
        {
            _cleanup.Refresh();
            RefreshPrebuiltStatus();
        };
        _configuration.SelectionChanged += (_, _) => RefreshPrebuiltStatus();
        Closed += (_, _) => _prebuiltStatusForeground?.Dispose();

        Title = HubStrings.Get("BuildEngineConfirm");
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var chrome = new HubDialogChrome(this, "CloseWindow", () => Close(HubDialogResult.Cancel));
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = engine.ToString(), Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = HubStrings.Get("EngineBuildCost"), TextWrapping = TextWrapping.Wrap });
        if (requiredConfiguration is not null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = string.Format(HubStrings.Get("PrebuiltUnavailableFormat"), targets[0].Name, requiredConfiguration),
            });
            panel.Children.Add(_prebuiltStatus);
            panel.Children.Add(new TextBlock { Text = HubStrings.Get("PrebuiltBuildOnlyHint"), Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            if (targets.Count == 1) panel.Children.Add(new TextBlock { Text = targets[0].Name });
            else panel.Children.Add(_target);
            panel.Children.Add(new TextBlock { Text = HubStrings.Get("BuildConfiguration") });
            panel.Children.Add(_configuration);
            panel.Children.Add(_prebuiltStatus);
        }
        panel.Children.Add(_cleanup);
        var (footer, proceed, _) = HubDialogChrome.Footer(HubStrings.Get("Build"), HubStrings.Get("Cancel"),
            () => { if (_cleanup.CanContinue) Close(HubDialogResult.Ok); }, () => Close(HubDialogResult.Cancel));
        _cleanup.Changed += () => proceed.IsEnabled = _cleanup.CanContinue;
        RefreshPrebuiltStatus();
        Content = chrome.Wrap(panel, footer);
    }

    private void RefreshPrebuiltStatus()
    {
        if (_inspectPrebuilt is null
            || _target.SelectedItem is not BuildTarget target
            || (_requiredConfiguration ?? _configuration.SelectedItem as string) is not string configuration)
        {
            _prebuiltStatus.IsVisible = false;
            return;
        }

        var availability = _inspectPrebuilt(target, configuration);
        var builtAt = availability.BuiltAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
        var lastBuilt = builtAt is not null
            ? string.Format(CultureInfo.CurrentCulture, HubStrings.Get("PrebuiltLastBuilt"), builtAt)
            : null;
        var (text, resourceKey, tip) = availability.Status switch
        {
            PrebuiltStatus.Ready => (
                lastBuilt ?? $"{HubStrings.Get("PrebuiltStatus")} · {HubStrings.Get("PrebuiltLabelReady")}",
                "Hub.SuccessText",
                availability.RelativeDirectory),
            PrebuiltStatus.EngineChanged or PrebuiltStatus.TargetMismatch => (
                lastBuilt is not null
                    ? $"{HubStrings.Get("PrebuiltLabelRebuild")} · {lastBuilt}"
                    : HubStrings.Get(availability.TextKey),
                "Hub.WarningText",
                HubStrings.Get(availability.TextKey)),
            PrebuiltStatus.MissingCache or PrebuiltStatus.MissingContents => (
                lastBuilt is not null
                    ? $"{HubStrings.Get("PrebuiltLabelIncomplete")} · {lastBuilt}"
                    : HubStrings.Get(availability.TextKey),
                "Hub.WarningText",
                HubStrings.Get(availability.TextKey)),
            _ => (
                HubStrings.Get("PrebuiltNotBuiltForConfiguration"),
                "Hub.TextSecondary",
                (string?)null),
        };
        _prebuiltStatus.Text = text;
        _prebuiltStatus.IsVisible = true;
        ToolTip.SetTip(_prebuiltStatus, tip);
        _prebuiltStatusForeground?.Dispose();
        _prebuiltStatusForeground = _prebuiltStatus.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(resourceKey));
    }

    public static async Task<EngineBuildRequest?> PickAsync(Window? owner, EngineEntry engine,
        IReadOnlyList<BuildTarget> targets, string? requiredConfiguration = null,
        Func<BuildTarget, string, PrebuiltAvailability>? inspectPrebuilt = null)
    {
        if (targets.Count == 0) return null;
        var dialog = new EngineBuildWindow(engine, targets, requiredConfiguration, inspectPrebuilt);
        var result = await dialog.ShowDialog<HubDialogResult>(owner!);
        return result == HubDialogResult.Ok && dialog._target.SelectedItem is BuildTarget target
            && (requiredConfiguration ?? dialog._configuration.SelectedItem as string) is string configuration
            ? new(engine, target, configuration, dialog._cleanup.Cleanup) : null;
    }
}

public sealed record EngineBuildRequest(EngineEntry Engine, BuildTarget Target, string Configuration, BuildCleanup? Cleanup);
