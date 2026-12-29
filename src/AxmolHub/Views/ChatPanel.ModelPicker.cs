using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AxmolHub.Core;
using static AxmolHub.ChatWorkspace;

namespace AxmolHub;

public partial class ChatPanel
{
    private (string ProviderId, string ModelName)? _firstVisibleModelChoice;

    private void InitializeModelPicker()
    {
        ModelSettingsPopup.Closed += (_, _) => SetInlineModelPickerOpen(false);
        ModelPickerSearchBox.TextChanged += (_, _) =>
        {
            ModelPickerClearButton.IsVisible = !string.IsNullOrEmpty(ModelPickerSearchBox.Text);
            RebuildModelPickerList();
        };
        ModelPickerClearButton.Click += (_, _) =>
        {
            ModelPickerSearchBox.Text = "";
            ModelPickerSearchBox.Focus();
        };
        ModelPickerSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                SetInlineModelPickerOpen(false);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && _firstVisibleModelChoice is { } first)
            {
                SelectModelAndClosePicker(first.ProviderId, first.ModelName);
                e.Handled = true;
            }
        };
    }

    private void UpdateProviderPoolSettingsSection(ChatModelOption? selected)
    {
        var isAcp = selected is not null && !ProviderPoolRouter.IsPoolEligible(selected.Provider);
        var poolEnabled = !isAcp && _chat.ActiveProviderPoolEnabled;
        var poolResolution = _chat.ResolveProviderPoolForModel(selected);

        _updatingReasoningControls = true;
        try
        {
            ProviderPoolSwitch.IsEnabled = !isAcp;
            ProviderPoolSwitch.IsChecked = poolEnabled;
        }
        finally
        {
            _updatingReasoningControls = false;
        }

        ProviderPoolTitleIcon.Bind(Avalonia.Controls.Shapes.Path.StrokeProperty,
            new DynamicResourceExtension(poolEnabled
                ? (poolResolution.TotalCount >= 2 && poolResolution.AvailableCount > 0 ? "Hub.Link" : "Hub.WarningText")
                : "Hub.TextTertiary"));

        ProviderPoolHintLabel.Text = isAcp
            ? HubStrings.Get("ModelSettingsProviderPoolHintAcp")
            : !poolEnabled
                ? HubStrings.Get("ModelSettingsProviderPoolHintOff")
                : poolResolution.TotalCount == 0
                    ? HubStrings.Get("ModelSettingsProviderPoolHintNone")
                    : poolResolution.TotalCount == 1
                        ? HubStrings.Get("ModelSettingsProviderPoolHintSingle")
                        : poolResolution.AvailableCount == 0
                            ? string.Format(CultureInfo.CurrentCulture,
                                HubStrings.Get("ModelSettingsProviderPoolHintCooldown"), poolResolution.TotalCount)
                            : string.Format(CultureInfo.CurrentCulture,
                                HubStrings.Get("ModelSettingsProviderPoolHintReady"), poolResolution.AvailableCount, poolResolution.TotalCount);

        if (selected is null)
        {
            ModelSettingsProviderPill.IsVisible = false;
            ModelSettingsProviderPill.Classes.Set("active", false);
            ModelSettingsSelectedSeparator.IsVisible = false;
            ModelSettingsSelectedProvider.Text = "";
            ModelSettingsSelectedModel.Text = HubStrings.Get("NoAvailableChatModels");
        }
        else
        {
            var poolActiveBadge = poolEnabled && poolResolution.TotalCount >= 2;
            ModelSettingsProviderPill.IsVisible = true;
            ModelSettingsProviderPill.Classes.Set("active", poolActiveBadge);
            ModelSettingsSelectedSeparator.IsVisible = true;
            ModelSettingsSelectedProvider.Text = poolActiveBadge
                ? string.Format(CultureInfo.CurrentCulture,
                    HubStrings.Get("ModelPickerPoolButtonLabel"), poolResolution.AvailableCount, poolResolution.TotalCount)
                : selected.Provider.Name;
            ModelSettingsSelectedModel.Text = selected.ModelName;
        }
    }

    private void ToggleInlineModelPicker()
        => SetInlineModelPickerOpen(!ModelPickerPanel.IsVisible);

    private void SetInlineModelPickerOpen(bool open)
    {
        if (open)
        {
            ModelPickerSearchBox.Text = "";
            ModelPickerClearButton.IsVisible = false;
            RebuildModelPickerList();
            ModelPickerPanel.IsVisible = true;
            OpenModelMenuChevron.Classes.Set("expanded", true);
            Dispatcher.UIThread.Post(() => ModelPickerSearchBox.Focus(), DispatcherPriority.Input);
        }
        else
        {
            ModelPickerPanel.IsVisible = false;
            OpenModelMenuChevron.Classes.Set("expanded", false);
        }
    }

    private void SelectModelAndClosePicker(string providerId, string modelName)
    {
        SetInlineModelPickerOpen(false);
        ModelSettingsPopup.IsOpen = false;
        _chat.SelectChatModel(providerId, modelName);
        RefreshModelPicker();
    }

    private void RebuildModelPickerList()
    {
        ModelPickerList.Children.Clear();
        _firstVisibleModelChoice = null;

        var query = (ModelPickerSearchBox.Text ?? "").Trim();
        var choices = _chat.AvailableChatModels;
        var selected = _chat.SelectedChatModel;
        var poolEnabled = _chat.ActiveProviderPoolEnabled;

        var renderedAny = false;
        var aggregatedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (poolEnabled)
        {
            var matchingGroups = _chat.ProviderPoolCoverage
                .Where(g => g.Candidates.Count > 0 && MatchesPoolGroupQuery(g, query))
                .ToList();

            if (matchingGroups.Count > 0)
            {
                ModelPickerList.Children.Add(BuildPickerGroupHeader(
                    HubStrings.Get("ModelPickerGroupPool"), matchingGroups.Count, isFirst: !renderedAny));
                foreach (var group in matchingGroups)
                {
                    var primary = group.Candidates[0];
                    _firstVisibleModelChoice ??= (primary.Provider.Id, primary.ModelName);
                    var isSelected = selected is not null
                        && ProviderPoolRouter.IsPoolEligible(selected.Provider)
                        && _chat.IsInProviderPool(selected.Provider.Id)
                        && ModelIdMatcher.Matches(selected.ModelName, group.CanonicalId);
                    ModelPickerList.Children.Add(BuildAggregatedPoolRow(group, isSelected));
                    foreach (var candidate in group.Candidates)
                        aggregatedKeys.Add(candidate.Provider.Id + "\0" + candidate.ModelName);
                    renderedAny = true;
                }
            }
        }

        // Remaining (or all, when pool is OFF) models grouped by provider
        var groupedByProvider = new List<(ModelProvider Provider, List<ChatModelOption> Models)>();
        var providerIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var choice in choices)
        {
            if (poolEnabled && aggregatedKeys.Contains(choice.Provider.Id + "\0" + choice.ModelName)) continue;
            if (!MatchesModelChoiceQuery(choice, query)) continue;

            if (!providerIndex.TryGetValue(choice.Provider.Id, out var idx))
            {
                idx = groupedByProvider.Count;
                providerIndex[choice.Provider.Id] = idx;
                groupedByProvider.Add((choice.Provider, []));
            }
            groupedByProvider[idx].Models.Add(choice);
        }

        foreach (var (provider, models) in groupedByProvider)
        {
            ModelPickerList.Children.Add(BuildPickerGroupHeader(provider.Name, models.Count, isFirst: !renderedAny));
            foreach (var choice in models)
            {
                _firstVisibleModelChoice ??= (choice.Provider.Id, choice.ModelName);
                var isSelected = selected is not null
                    && choice.Provider.Id == selected.Provider.Id
                    && string.Equals(choice.ModelName, selected.ModelName, StringComparison.OrdinalIgnoreCase);
                ModelPickerList.Children.Add(BuildSingleModelRow(choice, isSelected));
                renderedAny = true;
            }
        }

        if (!renderedAny)
        {
            ModelPickerList.Children.Add(BuildPickerEmptyState(query.Length > 0));
        }

        ModelPickerScroll.Offset = default;
    }

    private Control BuildPickerEmptyState(bool hasQuery)
    {
        var emptyBox = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 64, 0, 0),
        };
        emptyBox.Children.Add(new TextBlock
        {
            Text = HubStrings.Get("ModelPickerEmptySearch"),
            Classes = { "muted" },
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        if (hasQuery)
        {
            var clearBtn = new Button
            {
                Content = HubStrings.Get("ModelPickerClearSearch"),
                Classes = { "quiet", "compact" },
                HorizontalAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(10, 4),
            };
            clearBtn.Click += (_, _) =>
            {
                ModelPickerSearchBox.Text = "";
                ModelPickerSearchBox.Focus();
            };
            emptyBox.Children.Add(clearBtn);
        }
        return emptyBox;
    }

    private static bool MatchesPoolGroupQuery(ProviderPoolCoverageGroup group, string query)
        => query.Length == 0
           || group.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
           || group.CanonicalId.Contains(query, StringComparison.OrdinalIgnoreCase)
           || group.Candidates.Any(c =>
               c.Provider.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
               || c.ModelName.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesModelChoiceQuery(ChatModelOption choice, string query)
        => query.Length == 0
           || choice.ModelName.Contains(query, StringComparison.OrdinalIgnoreCase)
           || choice.Provider.Name.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static Control BuildPickerGroupHeader(string title, int count, bool isFirst = false)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(8, isFirst ? 2 : 8, 8, 2),
        };
        var label = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));
        grid.Children.Add(label);

        var countText = new TextBlock
        {
            Text = count.ToString(CultureInfo.CurrentCulture),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        countText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));
        Grid.SetColumn(countText, 1);
        grid.Children.Add(countText);
        return grid;
    }

    private Control BuildAggregatedPoolRow(ProviderPoolCoverageGroup group, bool isSelected)
    {
        var primary = group.Candidates[0];

        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };

        var textCol = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var titleText = new TextBlock
        {
            Text = group.DisplayName,
            FontSize = 12.5,
            FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        titleText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));
        textCol.Children.Add(titleText);

        var subText = new TextBlock
        {
            Text = ProviderPoolDisplay.ProviderPreview(group.Candidates),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        subText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));
        textCol.Children.Add(subText);
        Grid.SetColumn(textCol, 0);
        rowGrid.Children.Add(textCol);

        var badge = ProviderPoolDisplay.BuildAvailabilityBadge(
            group.AvailableCount, group.TotalCount, fontSize: 10.5, padding: new Thickness(7, 2));
        Grid.SetColumn(badge, 1);
        rowGrid.Children.Add(badge);

        return WrapPickerRowButton(rowGrid, isSelected, new Thickness(8, 6),
            ProviderPoolDisplay.CoverageTooltip(group),
            () => SelectModelAndClosePicker(primary.Provider.Id, primary.ModelName));
    }

    private Control BuildSingleModelRow(ChatModelOption choice, bool isSelected)
    {
        var nameText = new TextBlock
        {
            Text = choice.ModelName,
            FontSize = 12.5,
            FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));

        return WrapPickerRowButton(nameText, isSelected, new Thickness(8, 5),
            tooltip: null,
            () => SelectModelAndClosePicker(choice.Provider.Id, choice.ModelName));
    }

    private static Button WrapPickerRowButton(
        Control content, bool isSelected, Thickness padding, string? tooltip, Action onClick)
    {
        var btn = new Button
        {
            Classes = { "model-picker-row" },
            Padding = padding,
            Content = content,
        };
        btn.Classes.Set("selected", isSelected);
        if (!string.IsNullOrEmpty(tooltip))
        {
            ToolTip.SetTip(btn, tooltip);
        }
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
