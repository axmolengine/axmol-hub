using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AxmolHub.Core;
using static AxmolHub.ChatWorkspace;

namespace AxmolHub;

public partial class ChatPanel
{
    private string? _expandedPopupPoolKey;
    private bool _showAllPopupPoolCandidates;

    private void ResetPopupBalanceState()
    {
        _expandedPopupPoolKey = null;
        _showAllPopupPoolCandidates = false;
    }

    private void OnChatProviderBalanceChanged(string _)
    {
        if (ModelSettingsPopup.IsOpen) UpdateModelBalanceSection(_chat.SelectedChatModel);
        RefreshAlertDotsOnly();
    }

    private (bool PoolEnabled, ProviderPoolResolution? Pool) ResolveActivePool(ChatModelOption? selected)
    {
        var enabled = selected is not null && _chat.ActiveProviderPoolEnabled && _chat.IsInProviderPool(selected.Provider.Id);
        return (enabled, enabled ? _chat.ResolveProviderPoolForModel(selected) : null);
    }

    private void RefreshAlertDotsOnly()
    {
        var selected = _chat.SelectedChatModel;
        var (poolEnabled, pool) = ResolveActivePool(selected);
        if (_bottomChoices is { } bottom) UpdateBalanceAlertDot(bottom, selected, poolEnabled, pool);
        if (_activeInlineEdit is { } inline) UpdateBalanceAlertDot(inline.Choices, selected, poolEnabled, pool);
    }

    private void EnsurePopupBalancesLoaded(ChatModelOption? selected)
    {
        if (selected is null || !_chat.ShouldAutoFetchProviderBalance) return;
        var (poolEnabled, pool) = ResolveActivePool(selected);
        if (poolEnabled && pool is { TotalCount: >= 2 })
        {
            foreach (var c in pool.Candidates)
                if (_chat.CanQueryProviderBalance(c.Provider)) _ = _chat.FetchProviderBalanceAsync(c.Provider.Id, force: false);
            return;
        }
        if (_chat.CanQueryProviderBalance(selected.Provider))
            _ = _chat.FetchProviderBalanceAsync(selected.Provider.Id, force: false);
    }

    /// <summary>
    /// Updates the subtle red dot on the composer model chip using only cached balance snapshots.
    /// In Provider Pool mode, the dot lights up only when every candidate is cooling down or exhausted.
    /// </summary>
    private void UpdateBalanceAlertDot(ComposerChoiceStrip strip, ChatModelOption? selected, bool poolEnabled, ProviderPoolResolution? pool)
    {
        var alert = false;
        if (selected is not null && _chat.ActiveConversation is not { IsGroup: true })
        {
            alert = poolEnabled && pool is { TotalCount: >= 2 }
                ? pool.Candidates.All(c => c.IsCoolingDown || _chat.PeekProviderBalance(c.Provider.Id)?.SeverityForModel(c.ModelName) == ProviderBalanceSeverity.Exhausted)
                : _chat.PeekProviderBalance(selected.Provider.Id)?.SeverityForModel(selected.ModelName) == ProviderBalanceSeverity.Exhausted;
        }
        strip.SelectedBalanceAlertDot.IsVisible = alert;
        ToolTip.SetTip(strip.SelectedBalanceAlertDot, alert ? HubStrings.Get("ProviderBalanceAlertTip") : null);
    }

    private void UpdateModelBalanceSection(ChatModelOption? selected)
    {
        ModelBalanceSection.Children.Clear();
        if (selected is null) { ModelBalanceSection.IsVisible = false; return; }
        var (poolEnabled, pool) = ResolveActivePool(selected);
        if (poolEnabled && pool is { TotalCount: >= 2 }) RenderPopupPoolBalanceSection(pool);
        else RenderPopupSingleBalanceSection(selected);
    }

    private void RenderPopupSingleBalanceSection(ChatModelOption selected)
    {
        if (!_chat.CanQueryProviderBalance(selected.Provider)) { ModelBalanceSection.IsVisible = false; return; }
        var snapshot = _chat.PeekProviderBalance(selected.Provider.Id);
        var refreshing = _chat.IsRefreshingProviderBalance(selected.Provider.Id);

        ModelBalanceSection.IsVisible = true;
        ModelBalanceSection.Children.Add(new Border { Classes = { "model-settings-divider" }, Margin = new Thickness(0, 0, 0, 2) });
        ModelBalanceSection.Children.Add(BuildPopupBalanceHeader(
            ProviderBalanceDisplay.SectionTitle(selected.Provider), snapshot?.CheckedAt, refreshing,
            () => _ = _chat.FetchProviderBalanceAsync(selected.Provider.Id, force: true)));

        ModelBalanceSection.Children.Add(snapshot is not null
            ? ProviderBalanceDisplay.BuildDetailContent(
                selected.Provider, snapshot, selected.ModelName,
                onRetry: () => _ = _chat.FetchProviderBalanceAsync(selected.Provider.Id, force: true),
                compact: true, includeSecondaryGroup: true, showUpdated: false)
            : ProviderBalanceDisplay.Text(HubStrings.Get("ProviderBalanceLoading"), "Hub.TextTertiary"));
    }

    private void RenderPopupPoolBalanceSection(ProviderPoolResolution pool)
    {
        var queryableIds = pool.Candidates.Where(c => _chat.CanQueryProviderBalance(c.Provider)).Select(c => c.Provider.Id).Distinct(StringComparer.Ordinal).ToArray();
        if (queryableIds.Length == 0) { ModelBalanceSection.IsVisible = false; return; }

        var latestChecked = queryableIds.Select(_chat.PeekProviderBalance).Where(s => s is not null).Select(s => s!.CheckedAt).DefaultIfEmpty().Max();
        ModelBalanceSection.IsVisible = true;
        ModelBalanceSection.Children.Add(new Border { Classes = { "model-settings-divider" }, Margin = new Thickness(0, 0, 0, 2) });
        ModelBalanceSection.Children.Add(BuildPopupBalanceHeader(
            HubStrings.Get("ProviderPoolBalanceTitle"),
            latestChecked == default ? null : latestChecked,
            queryableIds.Any(_chat.IsRefreshingProviderBalance),
            () => { foreach (var id in queryableIds) _ = _chat.FetchProviderBalanceAsync(id, force: true); }));

        var nextActiveIndex = -1;
        for (var i = 0; i < pool.Candidates.Count; i++)
        {
            var c = pool.Candidates[i];
            if (!c.IsCoolingDown && _chat.PeekProviderBalance(c.Provider.Id)?.SeverityForModel(c.ModelName) != ProviderBalanceSeverity.Exhausted)
            {
                nextActiveIndex = i;
                break;
            }
        }

        var visibleCount = _showAllPopupPoolCandidates ? pool.Candidates.Count : Math.Min(3, pool.Candidates.Count);
        var list = new StackPanel { Spacing = 4 };
        for (var i = 0; i < visibleCount; i++)
            list.Children.Add(BuildPopupPoolCandidateCard(pool.Candidates[i], i, i == nextActiveIndex));
        ModelBalanceSection.Children.Add(list);

        if (pool.Candidates.Count > visibleCount)
        {
            var moreBtn = new Button
            {
                Classes = { "compact" },
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 2),
                MinHeight = 0,
                HorizontalAlignment = HorizontalAlignment.Left,
                Content = string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ProviderBalancePoolExpandMoreFormat"), pool.Candidates.Count - visibleCount),
            };
            moreBtn.Bind(Button.ForegroundProperty, new DynamicResourceExtension("Hub.Link"));
            moreBtn.Click += (_, _) => { _showAllPopupPoolCandidates = true; UpdateModelBalanceSection(_chat.SelectedChatModel); };
            ModelBalanceSection.Children.Add(moreBtn);
        }
    }

    private Control BuildPopupPoolCandidateCard(ProviderPoolCandidate candidate, int index, bool isNext)
    {
        var queryable = _chat.CanQueryProviderBalance(candidate.Provider);
        var snapshot = queryable ? _chat.PeekProviderBalance(candidate.Provider.Id) : null;
        var severity = snapshot?.SeverityForModel(candidate.ModelName) ?? ProviderBalanceSeverity.Normal;
        var isCooling = candidate.IsCoolingDown || severity == ProviderBalanceSeverity.Exhausted;
        var key = $"{candidate.Provider.Id}:{candidate.ModelName}";
        var expanded = queryable && _expandedPopupPoolKey == key;

        var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), ClipToBounds = true };
        card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.Surface"));
        card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(isNext && index > 0 ? "Hub.BorderFocus" : "Hub.BorderSubtle"));

        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 6, Margin = new Thickness(8, 6) };
        var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        dot.Bind(Avalonia.Controls.Shapes.Ellipse.FillProperty, new DynamicResourceExtension(
            isCooling || severity == ProviderBalanceSeverity.Error ? "Hub.DangerText"
            : severity == ProviderBalanceSeverity.Warning ? "Hub.WarningText"
            : queryable ? "Hub.Success" : "Hub.TextTertiary"));
        rowGrid.Children.Add(dot);

        var rank = ProviderBalanceDisplay.Text($"{index + 1}.", "Hub.TextTertiary", 11.5);
        Grid.SetColumn(rank, 1);
        rowGrid.Children.Add(rank);

        var name = ProviderBalanceDisplay.Text(candidate.Provider.Name, isCooling ? "Hub.TextTertiary" : "Hub.TextPrimary", 12, FontWeight.Medium, trim: true);
        ToolTip.SetTip(name, candidate.Provider.Name);
        var left = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 5,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
            Children = { name },
        };
        Control? badge = isCooling ? BuildTinyPoolBadge(HubStrings.Get("SettingsProviderPoolStatusCooldownShort"), "Hub.DangerBorder", "Hub.DangerText")
            : isNext && index > 0 ? BuildTinyPoolBadge(HubStrings.Get("ProviderBalancePoolTakeoverTag"), "Hub.AccentBorder", "Hub.Link")
            : isNext && index == 0 ? BuildTinyPoolBadge(HubStrings.Get("ProviderBalancePoolPrimaryTag"), "Hub.BorderSubtle", "Hub.TextSecondary")
            : null;
        if (badge is not null)
        {
            Grid.SetColumn(badge, 1);
            left.Children.Add(badge);
        }
        Grid.SetColumn(left, 2);
        rowGrid.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (!(expanded && snapshot is not null))
        {
            var readingText = !queryable ? "—"
                : snapshot is null ? "…"
                : snapshot.IsError ? HubStrings.Get("ProviderBalanceFetchFailed")
                : ProviderBalanceDisplay.CompactSummary(snapshot, candidate.ModelName, shortWindows: true);
            var readingBrush = !queryable || snapshot is null ? "Hub.TextTertiary" : ProviderBalanceDisplay.SeverityTextBrushKey(severity);
            right.Children.Add(ProviderBalanceDisplay.Text(readingText, readingBrush, 11.5));
        }
        if (queryable) right.Children.Add(ProviderBalanceDisplay.BuildChevron(expanded, size: 9));
        Grid.SetColumn(right, 3);
        rowGrid.Children.Add(right);

        var stack = new StackPanel();
        stack.Children.Add(queryable
            ? ProviderBalanceDisplay.MakeHoverRow(rowGrid, () => { _expandedPopupPoolKey = _expandedPopupPoolKey == key ? null : key; UpdateModelBalanceSection(_chat.SelectedChatModel); })
            : rowGrid);

        if (expanded && snapshot is not null)
        {
            stack.Children.Add(ProviderBalanceDisplay.BuildDivider());
            var detail = new Border
            {
                Padding = new Thickness(8, 6),
                Child = ProviderBalanceDisplay.BuildDetailContent(
                    candidate.Provider, snapshot, candidate.ModelName,
                    onRetry: () => _ = _chat.FetchProviderBalanceAsync(candidate.Provider.Id, force: true),
                    compact: true, includeSecondaryGroup: false, showUpdated: false),
            };
            detail.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceAlt"));
            stack.Children.Add(detail);
        }
        card.Child = stack;
        return card;
    }

    private static Control BuildPopupBalanceHeader(string title, DateTimeOffset? checkedAt, bool refreshing, Action onRefresh)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        row.Children.Add(ProviderBalanceDisplay.Text(title, "Hub.TextSecondary", 12, FontWeight.Medium));
        if (checkedAt is { } ts)
        {
            var updated = ProviderBalanceDisplay.Text(ProviderBalanceDisplay.FormatUpdated(ts), "Hub.TextTertiary", 11);
            Grid.SetColumn(updated, 1);
            row.Children.Add(updated);
        }
        var refresh = ProviderBalanceDisplay.BuildRefreshButton(refreshing, onRefresh, iconSize: 11.5);
        Grid.SetColumn(refresh, 2);
        row.Children.Add(refresh);
        return row;
    }

    private static Control BuildTinyPoolBadge(string text, string borderKey, string foregroundKey)
    {
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = ProviderBalanceDisplay.Text(text, foregroundKey, 10.5),
        };
        badge.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(borderKey));
        return badge;
    }
}
