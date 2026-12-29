using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AxmolHub.Core;

namespace AxmolHub;

public partial class SettingsPage
{
    private bool _providerPoolWired;
    private bool _syncingProviderPoolControls;
    private readonly HashSet<string> _expandedCoverageModels = new(StringComparer.OrdinalIgnoreCase);

    private void InitializeProviderPoolControls()
    {
        if (_providerPoolWired) return;
        _providerPoolWired = true;

        ProviderPoolManageLinkButton.Click += (_, _) => SelectCategory("provider-pool");

        ProviderPoolDefaultToggle.IsCheckedChanged += (_, _) =>
        {
            if (_syncingProviderPoolControls || _chat is null) return;
            _chat.SetDefaultProviderPoolEnabled(ProviderPoolDefaultToggle.IsChecked == true);
            RefreshProviderPoolSummaryStrip();
        };

        ProviderPoolStrategyPriority.Click += (_, _) =>
        {
            if (_syncingProviderPoolControls || _chat is null) return;
            _chat.SetProviderPoolStrategy(ProviderPoolStrategies.Priority);
            RefreshProviderPoolPane();
        };

        ProviderPoolStrategyLatency.Click += (_, _) =>
        {
            if (_syncingProviderPoolControls || _chat is null) return;
            _chat.SetProviderPoolStrategy(ProviderPoolStrategies.Latency);
            RefreshProviderPoolPane();
        };

        ProviderPoolResetCooldownButton.Click += (_, _) =>
        {
            if (_chat is null) return;
            _chat.ResetProviderPoolCooldowns();
            RefreshProviderPoolPane();
        };

        ProviderPoolAddMoreButton.Click += (_, _) => ShowAddProviderPoolMenu();

        RefreshProviderPoolSummaryStrip();
    }

    private void ShowAddProviderPoolMenu()
    {
        if (_chat is null) return;
        var poolIdSet = new HashSet<string>(_chat.ProviderPoolIds, StringComparer.Ordinal);
        var addable = _chat.Providers
            .Where(p => ProviderPoolRouter.IsPoolEligible(p) && !poolIdSet.Contains(p.Id))
            .ToArray();

        var menu = new MenuFlyout();
        if (addable.Length == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = HubStrings.Get("SettingsProviderPoolQuickAddEmpty"),
                IsEnabled = false,
            });
        }
        else
        {
            foreach (var provider in addable)
            {
                var capturedId = provider.Id;
                var modelCount = ProviderPoolRouter.UsableModelCount(provider);
                var item = new MenuItem
                {
                    Header = $"{provider.Name}  ·  {ProviderPoolDisplay.ModelCountLabel(modelCount)}",
                };
                item.Click += (_, _) =>
                {
                    _chat.AddToProviderPool(capturedId);
                    RebuildProviderGroups();
                    RefreshProviderPoolPane();
                };
                menu.Items.Add(item);
            }
        }
        menu.ShowAt(ProviderPoolAddMoreButton);
    }

    private void TryAddProviderPoolHeaderAction(StackPanel actions, ModelProvider provider)
    {
        if (!ProviderPoolRouter.IsPoolEligible(provider) || _chat is null) return;

        var inPool = _chat.IsInProviderPool(provider.Id);
        var poolBtn = BuildHeaderAction("");
        var icon = HubActionIcon.Create(
            inPool ? "Hub.Icon.MenuTick" : "Hub.Icon.Plus",
            size: inPool ? 10.5 : 9,
            strokeThickness: 1.45,
            strokeKey: inPool ? "Hub.GitBadgeHeadForeground" : "Hub.TextSecondary");
        icon.VerticalAlignment = VerticalAlignment.Center;
        poolBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                icon,
                new TextBlock
                {
                    Text = HubStrings.Get(inPool ? "SettingsProviderPoolAddedButton" : "SettingsProviderPoolAddButton"),
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        if (inPool)
        {
            poolBtn.Classes.Add("pool-header-added");
        }
        poolBtn.Click += (_, _) =>
        {
            if (_chat.IsInProviderPool(provider.Id))
                _chat.RemoveFromProviderPool(provider.Id);
            else
                _chat.AddToProviderPool(provider.Id);
            RebuildProviderGroups();
            RefreshProviderPoolSummaryStrip();
        };
        actions.Children.Add(poolBtn);
    }

    private void RefreshProviderPoolSummaryStrip()
    {
        if (_chat is null)
        {
            ProviderPoolSummaryStrip.IsVisible = false;
            CatProviderPoolBadge.IsVisible = false;
            return;
        }

        ProviderPoolSummaryStrip.IsVisible = true;
        var memberCount = _chat.ProviderPoolIds.Count;
        var hasMembers = memberCount > 0;
        ProviderPoolSummaryStrip.Classes.Set("active", hasMembers);
        ProviderPoolStripTitle.IsVisible = hasMembers;
        if (hasMembers)
        {
            var strategyName = HubStrings.Get(_chat.ProviderPoolStrategy == ProviderPoolStrategies.Latency
                ? "SettingsProviderPoolStrategyLatencyTitle"
                : "SettingsProviderPoolStrategyPriorityTitle");
            ProviderPoolStripTitle.Text = HubStrings.Get("SettingsProviderPoolStripTitleActive");
            ProviderPoolStripText.Text = string.Format(CultureInfo.CurrentCulture,
                HubStrings.Get("SettingsProviderPoolStripActive"), memberCount, strategyName);
        }
        else
        {
            ProviderPoolStripText.Text = HubStrings.Get("SettingsProviderPoolStripEmpty");
        }

        CatProviderPoolBadge.IsVisible = hasMembers;
        if (hasMembers)
            CatProviderPoolCount.Text = memberCount.ToString(CultureInfo.CurrentCulture);
    }

    private void RefreshProviderPoolPane()
    {
        if (_chat is null) return;

        _syncingProviderPoolControls = true;
        try
        {
            ProviderPoolDefaultToggle.IsChecked = _chat.DefaultProviderPoolEnabled;
            var isPriority = _chat.ProviderPoolStrategy == ProviderPoolStrategies.Priority;

            ProviderPoolStrategyPriority.Classes.Set("active", isPriority);
            ProviderPoolPriorityBadge.Classes.Set("active", isPriority);
            ProviderPoolPriorityBadgeText.Text = HubStrings.Get(isPriority
                ? "SettingsProviderPoolStrategyCurrentBadge"
                : "SettingsProviderPoolStrategyPriorityBadge");

            ProviderPoolStrategyLatency.Classes.Set("active", !isPriority);
            ProviderPoolLatencyBadge.Classes.Set("active", !isPriority);
            ProviderPoolLatencyBadgeText.Text = HubStrings.Get(!isPriority
                ? "SettingsProviderPoolStrategyCurrentBadge"
                : "SettingsProviderPoolStrategyLatencyBadge");
        }
        finally
        {
            _syncingProviderPoolControls = false;
        }

        var statuses = _chat.ProviderPoolMemberStatuses;
        ProviderPoolQueueTitleText.Text = string.Format(
            CultureInfo.CurrentCulture,
            HubStrings.Get("SettingsProviderPoolQueueTitleFormat"),
            statuses.Count);
        ProviderPoolResetCooldownButton.IsVisible = statuses.Any(s => s.IsCoolingDown);

        var poolIdSet = new HashSet<string>(_chat.ProviderPoolIds, StringComparer.Ordinal);
        var hasAddable = _chat.Providers.Any(p => ProviderPoolRouter.IsPoolEligible(p) && !poolIdSet.Contains(p.Id));
        ProviderPoolAddMoreButton.IsEnabled = hasAddable;

        ProviderPoolQueueList.Children.Clear();
        ProviderPoolQueueEmpty.IsVisible = statuses.Count == 0;
        for (var i = 0; i < statuses.Count; i++)
            ProviderPoolQueueList.Children.Add(BuildPoolMemberRow(statuses[i], i, statuses.Count));

        ProviderPoolCoverageList.Children.Clear();
        var coverage = _chat.ProviderPoolCoverage;
        ProviderPoolCoverageEmpty.IsVisible = coverage.Count == 0;
        foreach (var group in coverage)
            ProviderPoolCoverageList.Children.Add(BuildPoolCoverageRow(group));

        RefreshProviderPoolSummaryStrip();
    }

    private static string FormatProviderModelsPreview(ModelProvider provider)
    {
        var models = ProviderPoolRouter.UsableModelNames(provider).ToList();
        return models.Count > 0
            ? string.Join(" · ", models)
            : ProviderPoolDisplay.ModelCountLabel(0);
    }

    private Control BuildPoolMemberRow(ProviderPoolMemberStatus status, int index, int totalCount)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 12,
        };

        var rankText = new TextBlock
        {
            Text = (index + 1).ToString(CultureInfo.InvariantCulture),
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rankText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextSecondary"));

        var rankBadge = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = rankText,
        };
        rankBadge.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceSunken"));
        rankBadge.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.Border"));
        grid.Children.Add(rankBadge);

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = status.Provider.Name,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var modelsPreview = FormatProviderModelsPreview(status.Provider);
        var modelsLabel = new TextBlock
        {
            Text = modelsPreview,
            Classes = { "muted" },
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        ToolTip.SetTip(modelsLabel, modelsPreview);
        info.Children.Add(modelsLabel);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var statusPill = BuildChannelStatusPill(status);
        Grid.SetColumn(statusPill, 2);
        grid.Children.Add(statusPill);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(BuildPoolMoveButton("Hub.Icon.Send", "SettingsProviderPoolMoveUpTooltip",
            index > 0, status.Provider.Id, -1));
        actions.Children.Add(BuildPoolMoveButton("Hub.Icon.ArrowDown", "SettingsProviderPoolMoveDownTooltip",
            index + 1 < totalCount, status.Provider.Id, +1));

        var remove = new Button
        {
            Content = HubActionIcon.Create("Hub.Icon.Close", size: 9, strokeThickness: 1.4, strokeKey: null),
            Classes = { "pool-row-remove-btn" },
        };
        ToolTip.SetTip(remove, HubStrings.Get("SettingsProviderPoolRemoveTooltip"));
        remove.Click += (_, _) =>
        {
            _chat?.RemoveFromProviderPool(status.Provider.Id);
            RebuildProviderGroups();
            RefreshProviderPoolPane();
        };
        actions.Children.Add(remove);
        Grid.SetColumn(actions, 3);
        grid.Children.Add(actions);

        return new Border
        {
            Classes = { "pool-channel-row" },
            Child = grid,
        };
    }

    private Control BuildChannelStatusPill(ProviderPoolMemberStatus status)
    {
        var routable = ProviderPoolRouter.IsRoutable(status.Provider);
        var cooling = routable && status.IsCoolingDown && status.CooldownRemaining is not null;
        string text;
        string dotBrush;
        string textBrush;
        string bgBrush;
        if (!routable)
        {
            text = HubStrings.Get(!status.Provider.Enabled
                ? "SettingsProviderPoolStatusDisabled"
                : "SettingsProviderPoolStatusUnconfigured");
            dotBrush = "Hub.TextTertiary";
            textBrush = "Hub.TextSecondary";
            bgBrush = "Hub.SurfaceSunken";
        }
        else if (cooling)
        {
            var secs = Math.Max(1, (int)Math.Ceiling(status.CooldownRemaining!.Value.TotalSeconds));
            text = string.Format(CultureInfo.CurrentCulture,
                HubStrings.Get("SettingsProviderPoolStatusCooldownCompact"), secs);
            dotBrush = "Hub.WarningText";
            textBrush = "Hub.WarningText";
            bgBrush = "Hub.PreviewBadgeBackground";
        }
        else
        {
            text = status.TokensPerSecondEwma is { } tps
                ? string.Format(CultureInfo.CurrentCulture,
                    HubStrings.Get("SettingsProviderPoolStatusHealthySpeed"), (int)Math.Round(tps))
                : status.TtftEwmaMs is { } ms
                    ? string.Format(CultureInfo.CurrentCulture,
                        HubStrings.Get("SettingsProviderPoolStatusHealthyTtft"), ProviderPoolDisplay.FormatDuration(ms))
                    : HubStrings.Get("SettingsProviderPoolStatusHealthy");
            dotBrush = "Hub.Success";
            textBrush = "Hub.SuccessText";
            bgBrush = "Hub.DiffAddSurface";
        }

        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dot.Bind(Shape.FillProperty, new DynamicResourceExtension(dotBrush));
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(textBrush));
        var pill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { dot, label },
            },
        };
        pill.Bind(Border.BackgroundProperty, new DynamicResourceExtension(bgBrush));
        if (routable && status.LastFailureReason is { Length: > 0 } reason)
            ToolTip.SetTip(pill, reason);
        else if (routable && !cooling && ProviderPoolDisplay.SpeedLabel(status.TokensPerSecondEwma, status.TtftEwmaMs) is { Length: > 0 } speedTip)
            ToolTip.SetTip(pill, speedTip);
        return pill;
    }

    private Button BuildPoolMoveButton(string iconKey, string tipKey, bool enabled, string providerId, int delta)
    {
        var btn = new Button
        {
            Content = HubActionIcon.Create(iconKey, size: 11, strokeThickness: 1.35, strokeKey: null),
            Classes = { "pool-row-icon-btn" },
            IsEnabled = enabled,
        };
        ToolTip.SetTip(btn, HubStrings.Get(tipKey));
        btn.Click += (_, _) =>
        {
            _chat?.MoveInProviderPool(providerId, delta);
            RefreshProviderPoolPane();
        };
        return btn;
    }

    private Control BuildPoolCoverageRow(ProviderPoolCoverageGroup group)
    {
        var expanded = _expandedCoverageModels.Contains(group.CanonicalId);
        var visibleCount = expanded || group.Candidates.Count <= 3 ? group.Candidates.Count : 3;
        var chainText = string.Join(" → ", group.Candidates.Take(visibleCount).Select(c =>
            c.IsCoolingDown
                ? $"{c.Provider.Name} ({HubStrings.Get("SettingsProviderPoolStatusCooldownShort")})"
                : c.Provider.Name));

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
        };

        var modelLabel = new TextBlock
        {
            Text = group.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        modelLabel.Bind(TextBlock.FontFamilyProperty, new DynamicResourceExtension("Hub.Font.Mono"));
        modelLabel.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));
        grid.Children.Add(modelLabel);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        right.Children.Add(ProviderPoolDisplay.BuildAvailabilityBadge(
            group.AvailableCount, group.TotalCount, fontSize: 11, padding: new Thickness(8, 2)));

        var chainLabel = new TextBlock
        {
            Text = chainText,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = expanded ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            TextWrapping = expanded ? TextWrapping.Wrap : TextWrapping.NoWrap,
            MaxWidth = expanded ? 420 : 340,
        };
        chainLabel.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextSecondary"));
        right.Children.Add(chainLabel);

        if (group.Candidates.Count > 3)
        {
            var toggle = new Button
            {
                Content = expanded
                    ? HubStrings.Get("SettingsProviderPoolCoverageCollapse")
                    : string.Format(CultureInfo.CurrentCulture,
                        HubStrings.Get("SettingsProviderPoolCoverageMore"), group.Candidates.Count - 3),
                Classes = { "quiet", "compact" },
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(7, 2),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var canonical = group.CanonicalId;
            toggle.Click += (_, _) =>
            {
                if (!_expandedCoverageModels.Add(canonical))
                    _expandedCoverageModels.Remove(canonical);
                RefreshProviderPoolPane();
            };
            right.Children.Add(toggle);
        }

        Grid.SetColumn(right, 1);
        grid.Children.Add(right);

        var row = new Border
        {
            Classes = { "pool-channel-row" },
            Padding = new Thickness(12, 9),
            Child = grid,
        };
        ToolTip.SetTip(row, ProviderPoolDisplay.CoverageTooltip(group));
        return row;
    }
}
