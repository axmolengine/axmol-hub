using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AxmolHub.Core;
using static AxmolHub.ChatWorkspace;

namespace AxmolHub;

/// <summary>
/// Shared searchable model picker card used by both ChatPanel's ModelSettingsPopup and
/// ChatDetailsDrawer's group member editor so Provider Pool aggregation, provider grouping,
/// empty search states, and keyboard shortcuts stay visually and behaviorally identical.
/// </summary>
public sealed class InlineModelPicker : UserControl
{
    private readonly InlineSearchBox _searchBox;
    private readonly Border _divider;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _list;

    private ChatWorkspace? _chat;
    private ChatModelOption? _selected;
    private bool _poolEnabled;
    private bool _suppressSearchEvent;
    private ChatModelOption? _firstVisibleChoice;

    public event Action<ChatModelOption>? ModelSelected;
    public event Action? EscapePressed;

    public double ListHeight
    {
        get => _scroll.Height;
        set => _scroll.Height = value;
    }

    public bool IsSearchFocused => _searchBox.IsFocused;

    public string SearchText
    {
        get => _searchBox.Text ?? "";
        set
        {
            _suppressSearchEvent = true;
            try { _searchBox.Text = value; }
            finally { _suppressSearchEvent = false; }
        }
    }

    public InlineModelPicker()
    {
        _list = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(0, 1, 2, 1),
        };

        _scroll = new ScrollViewer
        {
            Height = 248,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _list,
        };

        _divider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 0, 0, 1),
        };
        _divider.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.BorderSubtle"));

        _searchBox = new InlineSearchBox
        {
            Classes = { "inset" },
            FontSize = 12.5,
        };
        _searchBox.Bind(TextBox.PlaceholderTextProperty, new DynamicResourceExtension("ModelPickerSearchPlaceholder"));
        _searchBox.Bind(InlineSearchBox.ClearToolTipProperty, new DynamicResourceExtension("ModelPickerClearSearch"));
        _searchBox.TextChanged += (_, _) =>
        {
            if (_suppressSearchEvent) return;
            var empty = string.IsNullOrWhiteSpace(_searchBox.Text);
            RebuildList(scrollSelectedIntoView: empty);
            if (!empty) _scroll.Offset = default;
        };
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (!string.IsNullOrEmpty(_searchBox.Text))
                {
                    _searchBox.Text = "";
                }
                else
                {
                    EscapePressed?.Invoke();
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && _firstVisibleChoice is { } first)
            {
                ModelSelected?.Invoke(first);
                e.Handled = true;
            }
        };

        var root = new Border
        {
            Classes = { "model-picker-inline" },
            Child = new StackPanel
            {
                Spacing = 6,
                Children = { _searchBox, _divider, _scroll },
            },
        };

        Content = root;
    }

    public void FocusSearch()
        => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) _searchBox.Focus();
        }, DispatcherPriority.Input);

    public void ClearSearch(bool focus = false)
    {
        SearchText = "";
        RebuildList(scrollSelectedIntoView: true);
        if (focus) FocusSearch();
    }

    internal void Refresh(ChatWorkspace chat, ChatModelOption? selected, bool poolEnabled, bool scrollSelectedIntoView = false)
    {
        _chat = chat;
        _selected = selected;
        _poolEnabled = poolEnabled;
        RebuildList(scrollSelectedIntoView);
    }

    private void RebuildList(bool scrollSelectedIntoView)
    {
        _list.Children.Clear();
        _firstVisibleChoice = null;
        if (_chat is null) return;

        var query = (_searchBox.Text ?? "").Trim();
        var tokens = query.Length > 0 ? query.Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
        var choices = _chat.AvailableChatModels;
        var hasChoices = choices.Count > 0;
        _searchBox.IsVisible = hasChoices;
        _divider.IsVisible = hasChoices;

        var renderedAny = false;
        Button? selectedButton = null;
        var aggregatedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_poolEnabled)
        {
            var matchingGroups = _chat.ProviderPoolCoverage
                .Where(g => g.Candidates.Count > 0 && MatchesPoolGroupQuery(g, tokens))
                .ToList();

            if (matchingGroups.Count > 0)
            {
                _list.Children.Add(BuildPickerGroupHeader(
                    HubStrings.Get("ModelPickerGroupPool"), matchingGroups.Count, isFirst: !renderedAny));
                foreach (var group in matchingGroups)
                {
                    var primary = group.Candidates[0];
                    var primaryOption = choices.FirstOrDefault(c =>
                        c.Provider.Id == primary.Provider.Id
                        && string.Equals(c.ModelName, primary.ModelName, StringComparison.OrdinalIgnoreCase))
                        ?? new ChatModelOption(primary.Provider, primary.ModelName);
                    _firstVisibleChoice ??= primaryOption;

                    var isSelected = _selected is not null
                        && _chat.IsInProviderPool(_selected.Provider.Id)
                        && ModelIdMatcher.Matches(_selected.ModelName, group.CanonicalId);
                    var row = BuildAggregatedPoolRow(group, primaryOption, isSelected);
                    if (isSelected) selectedButton = row;
                    _list.Children.Add(row);

                    foreach (var candidate in group.Candidates)
                        aggregatedKeys.Add(candidate.Provider.Id + "\0" + candidate.ModelName);
                    renderedAny = true;
                }
            }
        }

        var groupedByProvider = new List<(ModelProvider Provider, List<ChatModelOption> Models)>();
        var providerIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var choice in choices)
        {
            if (_poolEnabled && aggregatedKeys.Contains(choice.Provider.Id + "\0" + choice.ModelName)) continue;
            if (!MatchesModelChoiceQuery(choice, tokens)) continue;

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
            _list.Children.Add(BuildPickerGroupHeader(provider.Name, models.Count, isFirst: !renderedAny));
            foreach (var choice in models)
            {
                _firstVisibleChoice ??= choice;
                var isSelected = _selected is not null
                    && choice.Provider.Id == _selected.Provider.Id
                    && string.Equals(choice.ModelName, _selected.ModelName, StringComparison.OrdinalIgnoreCase);
                var row = BuildSingleModelRow(choice, isSelected);
                if (isSelected) selectedButton = row;
                _list.Children.Add(row);
                renderedAny = true;
            }
        }

        if (!renderedAny)
        {
            _list.Children.Add(BuildEmptyState(query.Length > 0));
        }

        if (scrollSelectedIntoView)
        {
            if (selectedButton is { } target)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsVisible || !_list.Children.Contains(target)) return;
                    _scroll.UpdateLayout();
                    if (target.TranslatePoint(new Point(0, 0), _list) is not { } pos) return;
                    var maxOffset = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
                    var targetY = pos.Y - (_scroll.Viewport.Height - target.Bounds.Height) / 2;
                    _scroll.Offset = new Vector(0, Math.Clamp(targetY, 0, maxOffset));
                }, DispatcherPriority.Loaded);
            }
            else
            {
                _scroll.Offset = default;
            }
        }
    }

    private Control BuildEmptyState(bool hasQuery)
    {
        var emptyBox = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 48, 0, 0),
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
                _searchBox.Text = "";
                _searchBox.Focus();
            };
            emptyBox.Children.Add(clearBtn);
        }
        return emptyBox;
    }

    private static bool MatchesAllTokens(string[] tokens, Func<string, bool> matcher)
    {
        foreach (var token in tokens)
        {
            if (!matcher(token)) return false;
        }
        return true;
    }

    private static bool MatchesPoolGroupQuery(ProviderPoolCoverageGroup group, string[] tokens)
        => MatchesAllTokens(tokens, token =>
            group.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase)
            || group.CanonicalId.Contains(token, StringComparison.OrdinalIgnoreCase)
            || group.Candidates.Any(c =>
                c.Provider.Name.Contains(token, StringComparison.OrdinalIgnoreCase)
                || c.ModelName.Contains(token, StringComparison.OrdinalIgnoreCase)
                || c.Provider.FindModel(c.ModelName)?.ToString().Contains(token, StringComparison.OrdinalIgnoreCase) == true));

    private static bool MatchesModelChoiceQuery(ChatModelOption choice, string[] tokens)
        => MatchesAllTokens(tokens, token =>
            choice.ModelName.Contains(token, StringComparison.OrdinalIgnoreCase)
            || choice.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase)
            || choice.Provider.Name.Contains(token, StringComparison.OrdinalIgnoreCase));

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

    private Button BuildAggregatedPoolRow(ProviderPoolCoverageGroup group, ChatModelOption primaryOption, bool isSelected)
    {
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
            () => ModelSelected?.Invoke(primaryOption));
    }

    private Button BuildSingleModelRow(ChatModelOption choice, bool isSelected)
    {
        var nameText = new TextBlock
        {
            Text = choice.DisplayName,
            FontSize = 12.5,
            FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));

        return WrapPickerRowButton(nameText, isSelected, new Thickness(8, 5),
            tooltip: choice.DisplayName != choice.ModelName ? choice.ModelName : null,
            () => ModelSelected?.Invoke(choice));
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
