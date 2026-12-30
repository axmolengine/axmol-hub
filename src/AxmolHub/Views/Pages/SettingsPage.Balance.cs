using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using AxmolHub.Core;

namespace AxmolHub;

public partial class SettingsPage
{
    private readonly HashSet<string> _expandedBalanceProviders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ModelProvider Provider, Border Host)> _balanceHosts = new(StringComparer.Ordinal);

    private Control BuildProviderBalanceSection(ModelProvider provider)
    {
        var host = new Border { Tag = SectionTags.Balance, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), ClipToBounds = true };
        host.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.Surface"));
        host.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
        _balanceHosts[provider.Id] = (provider, host);
        PopulateProviderBalanceHost(provider, host);
        return host;
    }

    private void PopulateProviderBalanceHost(ModelProvider provider, Border host)
    {
        if (_chat is null) return;
        var snapshot = _chat.PeekProviderBalance(provider.Id);
        var refreshing = _chat.IsRefreshingProviderBalance(provider.Id);
        var expanded = _expandedBalanceProviders.Contains(provider.Id);

        var summaryGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8, Margin = new Thickness(10, 7) };
        summaryGrid.Children.Add(ProviderBalanceDisplay.Text(ProviderBalanceDisplay.SectionTitle(provider), "Hub.TextSecondary", 12, Avalonia.Media.FontWeight.Medium));

        var summaryText = snapshot is not null
            ? ProviderBalanceDisplay.Text(ProviderBalanceDisplay.CompactSummary(snapshot), ProviderBalanceDisplay.SeverityTextBrushKey(snapshot.Severity), 12, trim: true)
            : ProviderBalanceDisplay.Text(HubStrings.Get("ProviderBalanceLoading"), "Hub.TextTertiary", 12, trim: true);
        Grid.SetColumn(summaryText, 1);
        summaryGrid.Children.Add(summaryText);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { ProviderBalanceDisplay.BuildRefreshButton(refreshing, () => _ = RefreshSingleProviderBalanceAsync(provider.Id)), ProviderBalanceDisplay.BuildChevron(expanded) },
        };
        Grid.SetColumn(right, 2);
        summaryGrid.Children.Add(right);

        var wrapper = new StackPanel();
        wrapper.Children.Add(ProviderBalanceDisplay.MakeHoverRow(summaryGrid, () =>
        {
            if (!_expandedBalanceProviders.Add(provider.Id)) _expandedBalanceProviders.Remove(provider.Id);
            PopulateProviderBalanceHost(provider, host);
        }));

        if (expanded && snapshot is not null)
        {
            wrapper.Children.Add(ProviderBalanceDisplay.BuildDivider());
            var detail = new Border
            {
                Padding = new Thickness(10, 8, 10, 9),
                Child = ProviderBalanceDisplay.BuildDetailContent(
                    provider, snapshot, modelName: null,
                    onRetry: () => _ = RefreshSingleProviderBalanceAsync(provider.Id),
                    compact: false, includeSecondaryGroup: false, showUpdated: true),
            };
            detail.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceAlt"));
            wrapper.Children.Add(detail);
        }
        host.Child = wrapper;
    }

    private void OnProviderBalanceChanged(string providerId)
    {
        if (_balanceHosts.TryGetValue(providerId, out var entry))
            PopulateProviderBalanceHost(entry.Provider, entry.Host);
    }

    private void StartBalanceFetches()
    {
        if (_chat is null || !_chat.ShouldAutoFetchProviderBalance || !this.IsAttachedToVisualTree() || _selectedCategory != "providers")
            return;
        foreach (var provider in _chat.Providers)
            if (_chat.CanQueryProviderBalance(provider)) _ = _chat.FetchProviderBalanceAsync(provider.Id, force: false);
    }

    private async Task RefreshSingleProviderBalanceAsync(string providerId)
    {
        if (_chat is null) return;
        await _chat.FetchProviderBalanceAsync(providerId, force: true);
    }

    private void TriggerBalanceRefreshAfterAuth(ModelProvider provider)
    {
        if (_chat is null || !_chat.ShouldAutoFetchProviderBalance || !_chat.CanQueryProviderBalance(provider)) return;
        _chat.InvalidateProviderBalance(provider.Id);
        _ = _chat.FetchProviderBalanceAsync(provider.Id, force: true);
    }
}
