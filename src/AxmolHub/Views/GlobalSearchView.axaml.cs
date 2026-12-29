using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AxmolHub.Core;
using Path = Avalonia.Controls.Shapes.Path;

namespace AxmolHub;

internal sealed record GlobalSearchAsyncResult(
    GlobalSearchGroup? ContentGroup,
    IReadOnlyList<GlobalSearchGroup> FileGroups,
    string? FooterHint = null);

internal sealed record PalettePickerOptions(
    string Placeholder,
    Func<string, GlobalSearchSyncResult> QuerySync,
    Func<string, CancellationToken, Task<GlobalSearchAsyncResult>>? QueryAsync = null,
    Func<string, bool>? HandleBackspaceWhenEmpty = null);

/// <summary>
/// Floating command palette and universal search surface with scope pill switching (All / Files / Chats / Settings)
/// and two-phase progressive results (instant metadata + debounced background content/file search).
/// </summary>
public partial class GlobalSearchView : UserControl
{
    private const int AsyncDebounceMs = 75;

    private readonly Func<GlobalSearchScope, string, int, GlobalSearchSyncResult>? _syncQueryProvider;
    private readonly Func<GlobalSearchScope, string, GlobalSearchSyncResult, int, Action, Action, CancellationToken, Task<GlobalSearchAsyncResult>>? _asyncQueryProvider;
    private readonly Func<string?>? _activeWorkspaceProvider;
    private readonly Action _closeRequested;
    private readonly Action<Action> _executeAction;

    private readonly List<GlobalSearchItem> _flatItems = [];
    private readonly List<Button> _rowButtons = [];
    private PalettePickerOptions? _picker;
    private bool _suppressTextRefresh;
    private GlobalSearchScope _scope = GlobalSearchScope.All;
    private int _fileExpansionLevel;
    private int _selectedIndex = -1;
    private Point? _lastPointerPosition;
    private int _searchVersion;
    private CancellationTokenSource? _asyncCts;
    private Task _pendingAsyncTask = Task.CompletedTask;
    private bool _scopeMenuOpen;

    public GlobalSearchView()
    {
        _closeRequested = () => { };
        _executeAction = action => action();
        InitializeComponent();
    }

    internal GlobalSearchView(
        GlobalSearchScope initialScope,
        Func<GlobalSearchScope, string, int, GlobalSearchSyncResult> syncQueryProvider,
        Func<GlobalSearchScope, string, GlobalSearchSyncResult, int, Action, Action, CancellationToken, Task<GlobalSearchAsyncResult>> asyncQueryProvider,
        Func<string?> activeWorkspaceProvider,
        Action closeRequested,
        Action<Action> executeAction)
    {
        _scope = initialScope;
        _syncQueryProvider = syncQueryProvider;
        _asyncQueryProvider = asyncQueryProvider;
        _activeWorkspaceProvider = activeWorkspaceProvider;
        _closeRequested = closeRequested;
        _executeAction = executeAction;
        InitializeComponent();

        ScopePillButton.Click += (_, _) => OpenScopeMenu();
        ToolTip.SetTip(ScopePillButton, HubStrings.Get("GlobalSearchScopeTip"));
        WireSearchInput();
        Refresh();
    }

    internal GlobalSearchView(PalettePickerOptions picker, Action closeRequested, Action<Action> executeAction)
    {
        _picker = picker;
        _closeRequested = closeRequested;
        _executeAction = executeAction;
        InitializeComponent();

        ScopePillButton.IsVisible = false;
        SearchBox.Margin = new Thickness(4, 0, 0, 0);
        WireSearchInput();
        Refresh();
    }

    private void WireSearchInput()
    {
        // Listen on the Text property rather than TextChanged so programmatic assignments in tests
        // trigger the exact same refresh path as live typing.
        SearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_suppressTextRefresh)
            {
                _fileExpansionLevel = 0;
                Refresh();
            }
        };
        SearchBox.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
    }

    internal bool IsPickerMode => _picker is not null;
    internal GlobalSearchScope Scope => _scope;
    internal bool HasOpenDropDown => _scopeMenuOpen;
    internal IReadOnlyList<GlobalSearchItem> VisibleItems => _flatItems;
    internal GlobalSearchItem? SelectedItem =>
        _selectedIndex >= 0 && _selectedIndex < _flatItems.Count ? _flatItems[_selectedIndex] : null;
    internal Task PendingAsyncSearchForCheck => _pendingAsyncTask;

    internal void CancelPending()
    {
        _searchVersion++;
        _asyncCts?.Cancel();
        _asyncCts?.Dispose();
        _asyncCts = null;
    }

    internal void SetScope(GlobalSearchScope scope)
    {
        if (_scope == scope)
        {
            FocusInput();
            return;
        }
        _scope = scope;
        _fileExpansionLevel = 0;
        Refresh();
        FocusInput();
    }

    internal void SetPicker(PalettePickerOptions picker, string initialQuery = "")
    {
        _picker = picker;
        ScopePillButton.IsVisible = false;
        SearchBox.Margin = new Thickness(4, 0, 0, 0);
        _suppressTextRefresh = true;
        try
        {
            SearchBox.Text = initialQuery;
        }
        finally
        {
            _suppressTextRefresh = false;
        }
        _fileExpansionLevel = 0;
        Refresh();
        FocusInput();
    }

    internal void CycleScope(int delta)
    {
        if (_picker is not null) return;
        var hasWorkspace = !string.IsNullOrWhiteSpace(_activeWorkspaceProvider?.Invoke());
        GlobalSearchScope[] order = hasWorkspace
            ? [GlobalSearchScope.All, GlobalSearchScope.Files, GlobalSearchScope.Chats, GlobalSearchScope.Settings]
            : [GlobalSearchScope.All, GlobalSearchScope.Chats, GlobalSearchScope.Settings];
        var currentIndex = Array.IndexOf(order, _scope);
        var nextIndex = currentIndex < 0
            ? 0
            : ((currentIndex + delta) % order.Length + order.Length) % order.Length;
        SetScope(order[nextIndex]);
    }

    internal void FocusInput()
    {
        if (!SearchBox.IsEffectivelyVisible) return;
        SearchBox.Focus();
        SearchBox.CaretIndex = SearchBox.Text?.Length ?? 0;
    }

    internal void SetQuery(string query)
    {
        _fileExpansionLevel = 0;
        if (string.Equals(SearchBox.Text ?? "", query, StringComparison.Ordinal))
        {
            Refresh();
        }
        else
        {
            SearchBox.Text = query;
        }
    }

    internal void Refresh()
    {
        var version = ++_searchVersion;
        _asyncCts?.Cancel();
        _asyncCts?.Dispose();
        _asyncCts = null;

        var activeWorkspace = _activeWorkspaceProvider?.Invoke();
        var query = SearchBox.Text ?? "";
        GlobalSearchSyncResult syncResult;
        if (_picker is { } picker)
        {
            ScopePillButton.IsVisible = false;
            SearchBox.PlaceholderText = picker.Placeholder;
            syncResult = picker.QuerySync(query);
        }
        else
        {
            ScopePillLabel.Text = GlobalSearchCatalog.ScopeLabel(_scope);
            ToolTip.SetTip(ScopePillButton, HubStrings.Get("GlobalSearchScopeTip"));
            SearchBox.PlaceholderText = GlobalSearchCatalog.PlaceholderFor(_scope, activeWorkspace);
            syncResult = _syncQueryProvider!(_scope, query, _fileExpansionLevel);
        }
        var needsAsync = _picker is { QueryAsync: not null }
            ? syncResult.NeedsContentSearch || syncResult.NeedsFileSearch
            : _picker is null && (syncResult.NeedsContentSearch || syncResult.NeedsFileSearch);

        RenderGroups(
            syncResult.Groups,
            preserveSelectedId: null,
            bannerHint: syncResult.BannerHint,
            footerHint: null,
            emptyHint: needsAsync
                ? HubStrings.Get("GlobalSearchSearching")
                : syncResult.EmptyHintOverride ?? HubStrings.Get("GlobalSearchEmpty"),
            resetScroll: true);

        if (!needsAsync)
        {
            _pendingAsyncTask = Task.CompletedTask;
            return;
        }

        var cts = new CancellationTokenSource();
        _asyncCts = cts;
        var debounce = query.Trim().Length == 0 || _fileExpansionLevel > 0 ? 0 : AsyncDebounceMs;
        _pendingAsyncTask = RunAsyncPhaseAsync(version, _scope, query, syncResult, _fileExpansionLevel, debounce, cts.Token);
    }

    private async Task RunAsyncPhaseAsync(
        int version,
        GlobalSearchScope scope,
        string query,
        GlobalSearchSyncResult syncResult,
        int fileExpansionLevel,
        int debounceMs,
        CancellationToken cancellationToken)
    {
        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, cancellationToken);
            }

            var asyncResult = _picker is { QueryAsync: { } pickerAsync }
                ? await pickerAsync(query, cancellationToken)
                : await _asyncQueryProvider!(
                    scope,
                    query,
                    syncResult,
                    fileExpansionLevel,
                    ExpandFilesInPlace,
                    SwitchToFilesScopeInPlace,
                    cancellationToken);

            if (cancellationToken.IsCancellationRequested || version != _searchVersion) return;

            var merged = _picker is not null
                ? asyncResult.FileGroups
                : GlobalSearchCatalog.MergeGroups(
                    syncResult.Groups,
                    asyncResult.ContentGroup,
                    asyncResult.FileGroups);

            var keepSelectedId = SelectedItem?.Id;
            RenderGroups(
                merged,
                preserveSelectedId: keepSelectedId,
                bannerHint: syncResult.BannerHint,
                footerHint: asyncResult.FooterHint,
                emptyHint: syncResult.EmptyHintOverride ?? HubStrings.Get("GlobalSearchEmpty"),
                resetScroll: keepSelectedId is null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || version != _searchVersion)
        {
            // Only a superseded or dismissed query may leave its in-progress state untouched.
        }
        catch (Exception)
        {
            if (cancellationToken.IsCancellationRequested || version != _searchVersion) return;
            if (_flatItems.Count == 0)
            {
                EmptyLabel.Text = syncResult.EmptyHintOverride ?? HubStrings.Get("GlobalSearchEmpty");
                EmptyLabel.IsVisible = true;
            }
        }
    }

    private void ExpandFilesInPlace()
    {
        _fileExpansionLevel++;
        Refresh();
        FocusInput();
    }

    private void SwitchToFilesScopeInPlace()
    {
        _scope = GlobalSearchScope.Files;
        _fileExpansionLevel = 0;
        Refresh();
        FocusInput();
    }

    private void RenderGroups(
        IReadOnlyList<GlobalSearchGroup> groups,
        string? preserveSelectedId,
        string? bannerHint,
        string? footerHint,
        string emptyHint,
        bool resetScroll)
    {
        ResultsPanel.Children.Clear();
        _flatItems.Clear();
        _rowButtons.Clear();
        _selectedIndex = -1;
        _lastPointerPosition = null;

        var hasContent = groups.Any(group => group.Items.Count > 0);
        if (!string.IsNullOrWhiteSpace(bannerHint) && hasContent)
        {
            var banner = new TextBlock
            {
                Text = bannerHint,
                Classes = { "muted" },
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 6, 10, 4),
            };
            ResultsPanel.Children.Add(banner);
        }

        var firstGroup = true;
        foreach (var group in groups)
        {
            if (group.Items.Count == 0) continue;

            if (!string.IsNullOrEmpty(group.Label))
            {
                var header = new TextBlock
                {
                    Text = group.Label,
                    Classes = { "palette-group" },
                    Margin = firstGroup && string.IsNullOrWhiteSpace(bannerHint)
                        ? new Thickness(10, 6, 10, 5)
                        : new Thickness(10, 10, 10, 5),
                };
                ResultsPanel.Children.Add(header);
            }
            firstGroup = false;

            foreach (var item in group.Items)
            {
                var index = _flatItems.Count;
                _flatItems.Add(item);
                var row = BuildRow(item, index);
                _rowButtons.Add(row);
                ResultsPanel.Children.Add(row);
            }
        }

        if (!string.IsNullOrWhiteSpace(footerHint) && hasContent)
        {
            var footer = new TextBlock
            {
                Text = footerHint,
                Classes = { "muted" },
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 8, 10, 4),
            };
            ResultsPanel.Children.Add(footer);
        }

        EmptyLabel.Text = emptyHint;
        EmptyLabel.IsVisible = _flatItems.Count == 0;

        if (_flatItems.Count > 0)
        {
            var nextSelected = 0;
            if (!string.IsNullOrEmpty(preserveSelectedId))
            {
                var matched = _flatItems.FindIndex(item => string.Equals(item.Id, preserveSelectedId, StringComparison.Ordinal));
                if (matched >= 0) nextSelected = matched;
            }
            SetSelectedIndex(nextSelected, scrollIntoView: false);
        }

        if (resetScroll) ResultsScroll.Offset = default;
    }

    private void OpenScopeMenu()
    {
        if (FlyoutBase.GetAttachedFlyout(ScopePillButton) is MenuFlyout { IsOpen: true } open)
        {
            open.Hide();
            return;
        }

        var hasWorkspace = !string.IsNullOrWhiteSpace(_activeWorkspaceProvider?.Invoke());
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        menu.Opened += (_, _) => _scopeMenuOpen = true;
        menu.Closed += (_, _) =>
        {
            _scopeMenuOpen = false;
            Dispatcher.UIThread.Post(FocusInput, DispatcherPriority.Input);
        };

        AddScopeOption(menu, GlobalSearchScope.All, GlobalSearchCatalog.PrimaryShortcut("K"));
        if (hasWorkspace || _scope == GlobalSearchScope.Files)
        {
            AddScopeOption(menu, GlobalSearchScope.Files, GlobalSearchCatalog.PrimaryShortcut("P"));
        }
        AddScopeOption(menu, GlobalSearchScope.Chats, null);
        AddScopeOption(menu, GlobalSearchScope.Settings, null);

        FlyoutBase.SetAttachedFlyout(ScopePillButton, menu);
        FlyoutBase.ShowAttachedFlyout(ScopePillButton);
    }

    private void AddScopeOption(MenuFlyout menu, GlobalSearchScope targetScope, string? shortcut)
    {
        var label = GlobalSearchCatalog.ScopeLabel(targetScope);
        var text = shortcut is { Length: > 0 } ? $"{label}   {shortcut}" : label;
        var item = new MenuItem
        {
            Header = text,
            ToggleType = MenuItemToggleType.Radio,
            IsChecked = _scope == targetScope,
        };
        item.Click += (_, _) => SetScope(targetScope);
        menu.Items.Add(item);
    }

    internal void MoveSelection(int delta, bool wrap = true)
    {
        if (_flatItems.Count == 0) return;
        var count = _flatItems.Count;
        int next;
        if (_selectedIndex < 0)
        {
            next = delta >= 0 ? 0 : count - 1;
        }
        else if (wrap)
        {
            next = ((_selectedIndex + delta) % count + count) % count;
        }
        else
        {
            next = Math.Clamp(_selectedIndex + delta, 0, count - 1);
        }

        SetSelectedIndex(next, scrollIntoView: true);
    }

    internal bool ExecuteSelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _flatItems.Count) return false;
        ExecuteItem(_flatItems[_selectedIndex]);
        return true;
    }

    internal bool ExecuteById(string id)
    {
        var item = _flatItems.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (item is null) return false;
        ExecuteItem(item);
        return true;
    }

    private void ExecuteItem(GlobalSearchItem item)
    {
        if (item.KeepOpenOnExecute)
        {
            item.Execute();
            return;
        }

        _executeAction(item.Execute);
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                MoveSelection(+1, wrap: true);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-1, wrap: true);
                e.Handled = true;
                break;
            case Key.PageDown:
                MoveSelection(+6, wrap: false);
                e.Handled = true;
                break;
            case Key.PageUp:
                MoveSelection(-6, wrap: false);
                e.Handled = true;
                break;
            case Key.Tab:
                if (_picker is null)
                {
                    // Cycle scopes while keeping keyboard focus locked inside the palette search box.
                    CycleScope(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : +1);
                    e.Handled = true;
                }
                break;
            case Key.Back when string.IsNullOrEmpty(SearchBox.Text):
                if (_picker is { HandleBackspaceWhenEmpty: { } onBack } && onBack(""))
                {
                    e.Handled = true;
                }
                else if (_picker is null && _scope != GlobalSearchScope.All)
                {
                    SetScope(GlobalSearchScope.All);
                    e.Handled = true;
                }
                break;
            case Key.Enter:
                if (ExecuteSelected()) e.Handled = true;
                break;
            case Key.Escape:
                if (!_scopeMenuOpen)
                {
                    _closeRequested();
                    e.Handled = true;
                }
                break;
        }
    }

    private void SetSelectedIndex(int index, bool scrollIntoView)
    {
        if (_selectedIndex >= 0 && _selectedIndex < _rowButtons.Count)
        {
            _rowButtons[_selectedIndex].Classes.Set("selected", false);
        }

        _selectedIndex = index;
        if (_selectedIndex >= 0 && _selectedIndex < _rowButtons.Count)
        {
            var button = _rowButtons[_selectedIndex];
            button.Classes.Set("selected", true);
            if (scrollIntoView)
            {
                Dispatcher.UIThread.Post(() => button.BringIntoView(), DispatcherPriority.Loaded);
            }
        }
    }

    private Button BuildRow(GlobalSearchItem item, int index)
    {
        var hasSnippet = !string.IsNullOrWhiteSpace(item.Snippet);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("22,*,Auto"),
            RowDefinitions = hasSnippet ? new RowDefinitions("Auto,Auto") : new RowDefinitions("Auto"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var visual = BuildVisual(item);
        visual.HorizontalAlignment = HorizontalAlignment.Center;
        visual.VerticalAlignment = hasSnippet ? VerticalAlignment.Top : VerticalAlignment.Center;
        if (hasSnippet) visual.Margin = new Thickness(0, 3, 0, 0);
        Grid.SetColumn(visual, 0);
        Grid.SetRow(visual, 0);
        grid.Children.Add(visual);

        var title = new TextBlock
        {
            Text = item.Title,
            Classes = { "palette-title" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(8, 0, 12, 0),
        };
        Grid.SetColumn(title, 1);
        Grid.SetRow(title, 0);
        grid.Children.Add(title);

        var rightText = item.ShortcutHint ?? item.SecondaryText;
        if (rightText is { Length: > 0 })
        {
            var meta = new TextBlock
            {
                Text = rightText,
                Classes = { "palette-meta" },
                MaxWidth = 240,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 2, 0),
            };
            Grid.SetColumn(meta, 2);
            Grid.SetRow(meta, 0);
            grid.Children.Add(meta);
        }

        if (hasSnippet)
        {
            var snippet = BuildSnippetBlock(item.Snippet!, item.SnippetHighlights);
            Grid.SetColumn(snippet, 1);
            Grid.SetColumnSpan(snippet, 2);
            Grid.SetRow(snippet, 1);
            grid.Children.Add(snippet);
        }

        var button = new Button
        {
            Classes = { "palette-row" },
            Content = grid,
            Tag = item.Id,
        };
        button.Click += (_, _) => ExecuteItem(item);
        button.PointerMoved += (_, e) =>
        {
            var pos = e.GetPosition(this);
            if (_lastPointerPosition is { } prev
                && Math.Abs(pos.X - prev.X) < 1
                && Math.Abs(pos.Y - prev.Y) < 1)
            {
                return;
            }
            _lastPointerPosition = pos;
            if (_selectedIndex != index) SetSelectedIndex(index, scrollIntoView: false);
        };
        return button;
    }

    private static TextBlock BuildSnippetBlock(string text, IReadOnlyList<TextMatchSpan>? highlights)
    {
        var block = new TextBlock
        {
            Classes = { "palette-snippet" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(8, 2, 2, 0),
        };

        if (highlights is null || highlights.Count == 0)
        {
            block.Text = text;
            return block;
        }

        var inlines = block.Inlines!;
        var cursor = 0;
        foreach (var span in highlights)
        {
            var start = Math.Clamp(span.Start, 0, text.Length);
            var end = Math.Clamp(span.Start + span.Length, start, text.Length);
            if (start > cursor)
            {
                inlines.Add(new Run(text[cursor..start]));
            }
            if (end > start)
            {
                var run = new Run(text[start..end]) { FontWeight = FontWeight.SemiBold };
                run.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));
                inlines.Add(run);
            }
            cursor = Math.Max(cursor, end);
        }

        if (cursor < text.Length)
        {
            inlines.Add(new Run(text[cursor..]));
        }

        return block;
    }

    private static Control BuildVisual(GlobalSearchItem item) => item.Visual switch
    {
        GlobalSearchVisualKind.ChatPendingApproval => BuildStatusCircle("Hub.StatusWorking", filledDot: false, exclamation: true),
        GlobalSearchVisualKind.ChatRunning => BuildStatusCircle("Hub.StatusWorking", filledDot: true, exclamation: false),
        GlobalSearchVisualKind.ChatArchived => BuildStatusCircle("Hub.TextTertiary", filledDot: false, exclamation: false),
        GlobalSearchVisualKind.ChatIdle => BuildIdleDot(),
        _ => BuildIcon(item.IconKey ?? "Hub.Icon.Search"),
    };

    private static Control BuildIdleDot()
    {
        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Opacity = 0.65,
        };
        dot.Bind(Shape.FillProperty, new DynamicResourceExtension("Hub.TextTertiary"));
        return dot;
    }

    private static Control BuildStatusCircle(string brushKey, bool filledDot, bool exclamation)
    {
        if (filledDot)
        {
            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
            };
            dot.Bind(Shape.FillProperty, new DynamicResourceExtension(brushKey));
            return dot;
        }

        var host = new Grid { Width = 14, Height = 14 };
        var ring = new Ellipse
        {
            Width = 13,
            Height = 13,
            Fill = Brushes.Transparent,
            StrokeThickness = 1.4,
        };
        ring.Bind(Shape.StrokeProperty, new DynamicResourceExtension(brushKey));
        host.Children.Add(ring);

        if (exclamation)
        {
            var mark = new TextBlock
            {
                Text = "!",
                FontSize = 9.5,
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -0.5, 0, 0),
            };
            mark.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey));
            host.Children.Add(mark);
        }

        return host;
    }

    private static Control BuildIcon(string resourceKey)
    {
        var path = new Path
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "palette-icon" },
        };
        var geometry = Application.Current?.TryFindResource(resourceKey, out var resource) == true
            ? resource as Geometry
            : null;
        if (geometry is not null) path.Data = geometry;
        HubActionIcon.FitBounds(path, geometry, size: 14, strokeThickness: 1.5);
        return path;
    }
}
