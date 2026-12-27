using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

internal sealed partial class InspectorPanel
{
    private const int HistoryPageSize = 100;
    private const double HistoryWideThreshold = 760.0;
    private const double HistoryAutoLoadThreshold = 300.0;

    internal Func<string, GitCommitHistoryQuery, CancellationToken, Task<GitCommitHistoryPage>>? ReadCommitHistory { get; set; }

    private sealed record GitHistoryRowItem(GitHistoryCommit Commit, GitGraphRow Graph);
    private enum HistorySplitMode { Closed, Vertical, Horizontal }

    private Grid _historyHost = null!, _historySplitGrid = null!, _historyListPane = null!;
    private TextBox _historySearchBox = null!;
    private Button _historySearchClear = null!, _historyRefFilterButton = null!, _historyLoadMoreButton = null!;
    private TextBlock _historyRefFilterLabel = null!, _historyEmptyNotice = null!, _historyStatusText = null!;
    private DispatcherTimer _historySearchTimer = null!;
    private GridSplitter _historyColSplitter = null!, _historyRowSplitter = null!;
    private Border _historyDetailHost = null!, _historyFooter = null!;
    private ScrollViewer _historyDetailScroll = null!;
    private StackPanel _historyDetailBody = null!;
    private ListBox _historyList = null!;
    private ScrollViewer? _historyListScroll;

    private readonly ObservableCollection<GitHistoryRowItem> _historyItems = [];
    private readonly GitGraphLayout _historyGraphLayout = new();
    private readonly HashSet<string> _historySeenIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedHistoryDirs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _openedHistoryFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<Control, Action> _historyDiffRebuilds = [];

    private GitHistoryRefScope _historyRefScope = GitHistoryRefScope.Auto;
    private string? _historySpecificRef, _historyLoadedSignature, _historyLoadedRoot, _historyFooterError;
    private bool _historyFirstParent, _historyLoading, _historyHasMore, _historyTreeMode = true;
    private bool _suppressHistorySelection, _suppressHistorySearch;
    private HistorySplitMode _historySplitMode = HistorySplitMode.Closed;
    private CancellationTokenSource? _historyLoadCts;
    private int _historyGeneration, _historyDetailGeneration, _historySkip;
    private GitHistoryCommit? _selectedHistoryCommit;
    private GitChangedPaths? _selectedCommitPaths;

    private Grid BuildHistorySurface()
    {
        _historyHost = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), IsVisible = false, ClipToBounds = true };
        _historyHost.SizeChanged += (_, e) => { if (e.WidthChanged) Dispatcher.UIThread.Post(UpdateHistorySplitLayout, DispatcherPriority.Render); };
        _historyHost.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && _selectedHistoryCommit is not null && !_historySearchBox.IsFocused)
            {
                e.Handled = true;
                CloseHistoryDetail();
            }
        }, RoutingStrategies.Bubble);

        // Search + branch/parent filter bar
        var filterBar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6, Margin = new Thickness(8, 2, 8, 6) };
        _historySearchBox = new TextBox
        {
            Name = "GitHistorySearchBox", Height = 28, MinHeight = 0, FontSize = 12,
            CornerRadius = new CornerRadius(8), Padding = new Thickness(26, 3, 26, 3),
            VerticalContentAlignment = VerticalAlignment.Center, Margin = default,
        };
        _historySearchBox.Bind(TextBox.PlaceholderTextProperty, new DynamicResourceExtension("GitHistorySearchPlaceholder"));

        var searchIcon = HubActionIcon.Create("Hub.Icon.Search", size: 12);
        searchIcon.HorizontalAlignment = HorizontalAlignment.Left;
        searchIcon.VerticalAlignment = VerticalAlignment.Center;
        searchIcon.Margin = new Thickness(8, 0, 0, 0);

        _historySearchClear = HistoryIconButton(HubActionIcon.Close(), "ClearSearch", () =>
        {
            _historySearchBox.Text = "";
            _historySearchTimer.Stop();
            _historySearchBox.Focus();
            ReloadHistory(force: true);
        }, size: 22);
        _historySearchClear.Name = "GitHistorySearchClear";
        _historySearchClear.IsVisible = false;
        _historySearchClear.HorizontalAlignment = HorizontalAlignment.Right;
        _historySearchClear.Margin = new Thickness(0, 0, 3, 0);

        _historySearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _historySearchTimer.Tick += (_, _) => { _historySearchTimer.Stop(); ReloadHistory(force: true); };
        _historySearchBox.TextChanged += (_, _) =>
        {
            _historySearchClear.IsVisible = !string.IsNullOrEmpty(_historySearchBox.Text);
            if (_suppressHistorySearch) return;
            _historySearchTimer.Stop();
            _historySearchTimer.Start();
        };

        var searchWrap = new Grid { Children = { _historySearchBox, searchIcon, _historySearchClear } };
        filterBar.Children.Add(searchWrap);

        _historyRefFilterLabel = Themed(new TextBlock
        {
            Text = HubStrings.Get("GitHistoryRefAuto"), MaxWidth = 110,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        }, "Hub.TextSecondary");
        var refIcon = HubActionIcon.Create("Hub.Icon.Branch", size: 11);
        refIcon.VerticalAlignment = VerticalAlignment.Center;
        var refCaret = Caret();
        refCaret.Width = 7; refCaret.Height = 3.5;
        _historyRefFilterButton = new Button
        {
            Name = "GitHistoryRefFilter", Classes = { "git-history-filter" },
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Children = { refIcon, _historyRefFilterLabel, refCaret } },
        };
        _historyRefFilterButton.Click += (_, _) => OpenHistoryRefFilterMenu();
        Grid.SetColumn(_historyRefFilterButton, 1);
        filterBar.Children.Add(_historyRefFilterButton);
        _historyHost.Children.Add(filterBar);

        // Fixed 3x3 adaptive split grid; track sizes are mutated in place, never replaced.
        _historySplitGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,0,0"), RowDefinitions = new RowDefinitions("*,0,0"), ClipToBounds = true };
        _historyListPane = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), ClipToBounds = true };
        _historyList = new ListBox
        {
            Name = "GitHistoryList", Classes = { "git-history-list" }, SelectionMode = SelectionMode.Single,
            ItemsSource = _historyItems,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<GitHistoryRowItem>((_, _) => new GitHistoryRowControl(this), supportsRecycling: true),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_historyList, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_historyList, ScrollBarVisibility.Auto);
        _historyList.TemplateApplied += (_, e) =>
        {
            if (_historyListScroll is not null) _historyListScroll.ScrollChanged -= OnHistoryListScrollChanged;
            _historyListScroll = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
            if (_historyListScroll is not null) _historyListScroll.ScrollChanged += OnHistoryListScrollChanged;
        };
        _historyList.SelectionChanged += (_, _) =>
        {
            if (!_suppressHistorySelection && _historyList.SelectedItem is GitHistoryRowItem item)
                OpenHistoryDetail(item.Commit);
        };
        _historyListPane.Children.Add(_historyList);

        _historyEmptyNotice = Themed(new TextBlock
        {
            Classes = { "inspector-empty" }, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16), IsVisible = false,
        }, "Hub.TextTertiary");
        _historyListPane.Children.Add(_historyEmptyNotice);

        _historyStatusText = Themed(new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center }, "Hub.TextTertiary");
        _historyLoadMoreButton = new Button
        {
            Content = HubStrings.Get("GitHistoryLoadMore"), Classes = { "quiet" },
            FontSize = 11, Padding = new Thickness(6, 1), MinHeight = 20, VerticalAlignment = VerticalAlignment.Center, IsVisible = false,
        };
        _historyLoadMoreButton.Click += (_, _) => _ = LoadHistoryPageAsync(reset: false);
        var footerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        footerRow.Children.Add(_historyStatusText);
        Grid.SetColumn(_historyLoadMoreButton, 1);
        footerRow.Children.Add(_historyLoadMoreButton);
        _historyFooter = new Border { Padding = new Thickness(10, 4), BorderThickness = new Thickness(0, 1, 0, 0), Child = footerRow, IsVisible = false };
        _historyFooter.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
        Grid.SetRow(_historyFooter, 1);
        _historyListPane.Children.Add(_historyFooter);

        _historyColSplitter = CreateHistorySplitter("col", GridResizeDirection.Columns, col: 1, row: 0, width: 4);
        _historyRowSplitter = CreateHistorySplitter("row", GridResizeDirection.Rows, col: 0, row: 1, height: 4);
        _historyDetailBody = new StackPanel { Spacing = 8, Margin = new Thickness(12, 8, 12, 12) };
        _historyDetailScroll = new ScrollViewer { Content = _historyDetailBody, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _historyDetailHost = new Border { Child = _historyDetailScroll, IsVisible = false, ClipToBounds = true };

        _historySplitGrid.Children.AddRange([_historyListPane, _historyColSplitter, _historyRowSplitter, _historyDetailHost]);
        Grid.SetRow(_historySplitGrid, 1);
        _historyHost.Children.Add(_historySplitGrid);
        return _historyHost;
    }

    private static GridSplitter CreateHistorySplitter(string kind, GridResizeDirection direction, int col, int row, double? width = null, double? height = null)
    {
        var splitter = new GridSplitter
        {
            Classes = { "git-history-splitter", kind }, ResizeDirection = direction, IsVisible = false,
            HorizontalAlignment = direction == GridResizeDirection.Columns ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
            VerticalAlignment = direction == GridResizeDirection.Rows ? VerticalAlignment.Center : VerticalAlignment.Stretch,
        };
        if (width is { } w) splitter.Width = w;
        if (height is { } h) splitter.Height = h;
        splitter.DragStarted += (_, _) => splitter.Classes.Add("dragging");
        splitter.DragCompleted += (_, _) => splitter.Classes.Remove("dragging");
        splitter.PointerCaptureLost += (_, _) => splitter.Classes.Remove("dragging");
        Grid.SetColumn(splitter, col);
        Grid.SetRow(splitter, row);
        return splitter;
    }

    private void OnHistoryListScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_historyListScroll is { } s && _historyHasMore && !_historyLoading && s.Extent.Height > 0
            && s.Offset.Y + s.Viewport.Height >= s.Extent.Height - HistoryAutoLoadThreshold)
            _ = LoadHistoryPageAsync(reset: false);
    }

    private void OpenHistoryRefFilterMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        void AddChoice(string key, bool isChecked, Action onPick)
        {
            var item = new MenuItem { Header = ScopeMenuHeader(HubStrings.Get(key), isChecked), IsChecked = isChecked, MinHeight = 28, Padding = new Thickness(8, 3) };
            item.Click += (_, _) => { menu.Hide(); onPick(); };
            menu.Items.Add(item);
        }

        AddChoice("GitHistoryRefAuto", _historyRefScope == GitHistoryRefScope.Auto, () => ApplyRefFilter(GitHistoryRefScope.Auto, null));
        AddChoice("GitHistoryRefAll", _historyRefScope == GitHistoryRefScope.All, () => ApplyRefFilter(GitHistoryRefScope.All, null));
        menu.Items.Add(new Separator());
        AddChoice("GitHistoryFirstParent", _historyFirstParent, () => { _historyFirstParent = !_historyFirstParent; ReloadHistory(force: true); });
        menu.Items.Add(new Separator());
        var pickRef = new MenuItem { Header = HubStrings.Get("GitHistoryPickRef"), MinHeight = 28, Padding = new Thickness(8, 3) };
        pickRef.Click += (_, _) => { menu.Hide(); OpenHistoryPickRefPalette(); };
        menu.Items.Add(pickRef);
        menu.ShowAt(_historyRefFilterButton);
    }

    private void ApplyRefFilter(GitHistoryRefScope scope, string? specificRef)
    {
        _historyRefScope = scope;
        _historySpecificRef = specificRef;
        var text = scope switch
        {
            GitHistoryRefScope.All => HubStrings.Get("GitHistoryRefAll"),
            GitHistoryRefScope.SpecificRef => specificRef ?? HubStrings.Get("GitHistoryRefAuto"),
            _ => HubStrings.Get("GitHistoryRefAuto"),
        };
        _historyRefFilterLabel.Text = text;
        ToolTip.SetTip(_historyRefFilterButton, text);
        ReloadHistory(force: true);
    }

    private void OpenHistoryPickRefPalette()
    {
        var root = _historyLoadedRoot ?? _root;
        if (string.IsNullOrEmpty(root)) return;
        ShowPalette(CreateRefPicker(root, HubStrings.Get("GitHistoryPickRef"), "InspectorBranchesReading",
            (query, _, refs) => BuildRefGroups(refs, query, "git:history-ref:",
                r => _historyRefScope == GitHistoryRefScope.SpecificRef && string.Equals(r.Name, _historySpecificRef, StringComparison.Ordinal),
                r => ApplyRefFilter(GitHistoryRefScope.SpecificRef, r.Name))));
    }

    private string HistorySignature(string root)
        => string.Join("\u001f", root, _repository?.Branch ?? "",
            _repository?.Ahead.ToString(CultureInfo.InvariantCulture) ?? "",
            _repository?.Behind.ToString(CultureInfo.InvariantCulture) ?? "",
            _historyRefScope, _historySpecificRef ?? "", _historyFirstParent ? "1" : "0",
            (_historySearchBox.Text ?? "").Trim());

    private void ResetHistoryState(bool resetFilters = false)
    {
        CancelHistoryLoad();
        if (resetFilters)
        {
            _historySearchTimer.Stop();
            _suppressHistorySearch = true;
            _historySearchBox.Text = "";
            _suppressHistorySearch = false;
            _historyRefScope = GitHistoryRefScope.Auto;
            _historySpecificRef = null;
            _historyFirstParent = false;
            var auto = HubStrings.Get("GitHistoryRefAuto");
            _historyRefFilterLabel.Text = auto;
            ToolTip.SetTip(_historyRefFilterButton, auto);
        }
        _historyLoadedSignature = null;
        _historyLoadedRoot = null;
        _historyFooterError = null;
        _historySkip = 0;
        _historyHasMore = false;
        _historyLoading = false;
        _historyGraphLayout.Reset();
        _historySeenIds.Clear();
        _historyItems.Clear();
        _historyDiffRebuilds.Clear();
        _openedHistoryFiles.Clear();
        _collapsedHistoryDirs.Clear();
        _selectedHistoryCommit = null;
        _selectedCommitPaths = null;
        _historyDetailBody.Children.Clear();
        UpdateHistorySplitLayout();
        UpdateHistoryFooter();
    }

    private void CancelHistoryLoad()
    {
        if (_historyLoadCts is null) return;
        ++_historyGeneration;
        try { _historyLoadCts.Cancel(); }
        catch (ObjectDisposedException) { }
        _historyLoadCts.Dispose();
        _historyLoadCts = null;
    }

    private void EnsureHistoryLoaded()
    {
        if (_scope != GitReviewScope.History || !_changesHost.IsVisible || _repositoryRefreshing) return;
        if (_repository is { IsReadable: false } unavailable)
        {
            ResetHistoryState();
            ShowHistoryNotice(RepositoryWhyKey(unavailable.Outcome));
            return;
        }
        if (_root is { Length: > 0 } root && _historyLoadedSignature == HistorySignature(root)) return;
        ReloadHistory(force: false);
    }

    private void ReloadHistory(bool force)
    {
        if (_scope != GitReviewScope.History) return;
        if (force) _historyLoadedSignature = null;
        _ = LoadHistoryPageAsync(reset: true);
    }

    private async Task LoadHistoryPageAsync(bool reset)
    {
        if (ReadCommitHistory is not { } read) { ShowHistoryNotice("InspectorCommitsFailed"); return; }
        if (reset)
        {
            _historyLoading = false;
            _historySkip = 0;
            _historyHasMore = false;
            _historyFooterError = null;
            _historyGraphLayout.Reset();
            _historySeenIds.Clear();
            _historyItems.Clear();
            _historyEmptyNotice.IsVisible = false;
        }
        else if (_historyLoading || !_historyHasMore) return;

        CancelHistoryLoad();
        var generation = ++_historyGeneration;
        var cts = new CancellationTokenSource();
        _historyLoadCts = cts;
        _historyLoading = true;
        _historyFooterError = null;
        UpdateHistoryFooter();

        try
        {
            var root = _root ?? _historyLoadedRoot ?? "";
            if (root.Length == 0 && ResolveRootRequested is { } resolve)
            {
                root = await resolve() ?? "";
                if (generation != _historyGeneration || cts.IsCancellationRequested) return;
                if (root.Length > 0) _root = root;
            }
            if (root.Length == 0) { ShowHistoryNotice("InspectorRepoNoWorkspace"); return; }

            var query = new GitCommitHistoryQuery(_historySkip, HistoryPageSize, _historyRefScope, _historySpecificRef, _historyFirstParent, _historySearchBox.Text);
            var page = await read(root, query, cts.Token);
            if (generation != _historyGeneration || cts.IsCancellationRequested) return;

            if (!page.IsReadable)
            {
                if (reset)
                {
                    _historyHasMore = false;
                    var key = page.Outcome switch
                    {
                        GitCommitListOutcome.NoCommits => string.IsNullOrWhiteSpace(query.Search) ? "GitHistoryEmpty" : "GitHistorySearchEmpty",
                        GitCommitListOutcome.NoWorkspace or GitCommitListOutcome.NotARepository
                            or GitCommitListOutcome.GitMissing or GitCommitListOutcome.UnsafeRepository => RepositoryWhyKey(page.Outcome),
                        _ => "InspectorCommitsFailed",
                    };
                    ShowHistoryNotice(key, page.Outcome == GitCommitListOutcome.Failed ? page.Detail : null);
                }
                else
                {
                    _historyFooterError = page.Detail ?? HubStrings.Get("InspectorCommitsFailed");
                }
                return;
            }

            _historyLoadedRoot = page.Root ?? root;
            _historyLoadedSignature = HistorySignature(_historyLoadedRoot);
            foreach (var commit in page.Commits)
            {
                if (_historySeenIds.Add(commit.Id))
                    _historyItems.Add(new(commit, _historyGraphLayout.Append(commit)));
            }
            _historySkip += page.RawCount > 0 ? page.RawCount : page.Commits.Count;
            _historyHasMore = page.HasMore;

            if (_historyItems.Count == 0)
                ShowHistoryNotice(string.IsNullOrWhiteSpace(query.Search) ? "GitHistoryEmpty" : "GitHistorySearchEmpty");
            else
                _historyEmptyNotice.IsVisible = false;

            if (_selectedHistoryCommit is { } active && reset
                && _historyItems.FirstOrDefault(i => string.Equals(i.Commit.Id, active.Id, StringComparison.Ordinal)) is { } matched)
            {
                _suppressHistorySelection = true;
                _historyList.SelectedItem = matched;
                _suppressHistorySelection = false;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (generation != _historyGeneration) return;
            if (reset) ShowHistoryNotice("InspectorCommitsFailed", ex.Message);
            else _historyFooterError = ex.Message;
        }
        finally
        {
            if (generation == _historyGeneration)
            {
                _historyLoading = false;
                UpdateHistoryFooter();
            }
        }
    }

    private void ShowHistoryNotice(string key, string? detail = null)
    {
        var text = HubStrings.Get(key);
        if (!string.IsNullOrWhiteSpace(detail)) text += "\n" + detail;
        _historyEmptyNotice.Text = text;
        _historyEmptyNotice.IsVisible = _historyItems.Count == 0;
        _historyFooter.IsVisible = false;
    }

    private void UpdateHistoryFooter()
    {
        if (_historyFooterError is { Length: > 0 } err)
        {
            _historyStatusText.Text = err;
            _historyLoadMoreButton.IsVisible = _historyHasMore;
            _historyFooter.IsVisible = true;
        }
        else if (_historyLoading)
        {
            _historyStatusText.Text = HubStrings.Get("GitHistoryLoadingMore");
            _historyLoadMoreButton.IsVisible = false;
            _historyFooter.IsVisible = true;
        }
        else if (_historyItems.Count == 0)
        {
            _historyFooter.IsVisible = false;
        }
        else
        {
            _historyStatusText.Text = string.Format(CultureInfo.CurrentCulture,
                HubStrings.Get(_historyHasMore ? "GitHistoryCountMoreFormat" : "GitHistoryCountFormat"), _historyItems.Count);
            _historyLoadMoreButton.IsVisible = _historyHasMore;
            _historyFooter.IsVisible = true;
        }
    }

    private void PopulateCommitActionsMenu(MenuFlyout menu, Func<GitHistoryCommit?> getCommit, bool includeFullSha)
    {
        void Add(string key, Action<GitHistoryCommit> onClick)
        {
            var item = new MenuItem { Header = HubStrings.Get(key) };
            item.Click += (_, _) => { menu.Hide(); if (getCommit() is { } c) onClick(c); };
            menu.Items.Add(item);
        }

        if (includeFullSha) Add("GitHistoryCopySha", c => _ = CopyToClipboardAsync(c.Id, HubStrings.Get("GitHistoryCopiedSha"), "git-sha-copied"));
        Add("GitHistoryCopyShortSha", c => _ = CopyToClipboardAsync(c.ShortId, HubStrings.Get("GitHistoryCopiedSha"), "git-sha-copied"));
        Add("GitHistoryCopyMessage", c => _ = CopyToClipboardAsync(
            string.IsNullOrEmpty(c.Body) ? c.Subject : c.Subject + "\n\n" + c.Body,
            HubStrings.Get("GitHistoryCopiedMessage"), "git-msg-copied"));
        menu.Items.Add(new Separator());
        Add("GitHistoryCreateBranchFrom", CreateBranchFromCommit);
        Add("GitHistoryCheckoutDetached", c => _ = CheckoutCommitDetachedAsync(c));
        Add("GitHistoryCompareWithWorktree", CompareCommitWithWorkingTree);
    }

    private static Button HistoryIconButton(Control content, string? tipKey, Action? onClick = null, double size = 24)
    {
        var button = new Button
        {
            Content = content, Classes = { "viewer-action" },
            Width = size, Height = size, MinWidth = size, MinHeight = size,
            Padding = default, VerticalAlignment = VerticalAlignment.Center,
        };
        if (tipKey is not null) ToolTip.SetTip(button, HubStrings.Get(tipKey));
        if (onClick is not null) button.Click += (_, _) => onClick();
        return button;
    }

    private static SelectableTextBlock HistorySelectableText(string text, double fontSize, string brushKey, FontWeight weight = FontWeight.Normal)
    {
        var block = new SelectableTextBlock { Text = text, FontSize = fontSize, FontWeight = weight, TextWrapping = TextWrapping.Wrap };
        block.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey));
        block.Bind(SelectableTextBlock.SelectionBrushProperty, new DynamicResourceExtension("Hub.Selection"));
        return block;
    }

    private sealed class GitHistoryRowControl : Grid
    {
        // Keep the base Grid style key so Grid.git-history-row* selectors match.
        protected override Type StyleKeyOverride => typeof(Grid);

        private readonly GitGraphCell _graph = new() { VerticalAlignment = VerticalAlignment.Stretch };
        private readonly TextBlock _subject = new() { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        private readonly StackPanel _badges = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        private readonly TextBlock _shortSha = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, FontFamily = ThemedFont("Hub.Font.Mono") };
        private readonly TextBlock _author = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
        private readonly TextBlock _time = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        private GitHistoryCommit? _commit;

        internal GitHistoryRowControl(InspectorPanel owner)
        {
            Height = GitGraphCell.RowHeight;
            ClipToBounds = true;
            Background = Brushes.Transparent;
            Classes.Add("git-history-row");
            ColumnDefinitions = new ColumnDefinitions("Auto,*");

            _subject.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));
            _shortSha.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));
            _author.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextSecondary"));
            _time.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));

            var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            top.Children.Add(_subject);
            Grid.SetColumn(_badges, 1);
            top.Children.Add(_badges);

            var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            bottom.Children.Add(_shortSha);
            Grid.SetColumn(_author, 1);
            bottom.Children.Add(_author);
            Grid.SetColumn(_time, 2);
            bottom.Children.Add(_time);

            var content = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto"), RowSpacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0), ClipToBounds = true };
            content.Children.Add(top);
            Grid.SetRow(bottom, 1);
            content.Children.Add(bottom);

            var copyIcon = HubActionIcon.Create("Hub.Icon.Copy", size: 12);
            var copyBtn = HistoryIconButton(copyIcon, "GitHistoryCopySha", size: 26);
            copyBtn.Classes.Clear();
            copyBtn.Classes.Add("inspector-file-menu");
            HubActionIcon.AttachCopyFeedback(copyBtn, copyIcon, async () =>
            {
                if (_commit is not { } c) return false;
                await owner.CopyToClipboardAsync(c.Id, HubStrings.Get("GitHistoryCopiedSha"), "git-sha-copied");
                return true;
            });

            var fade = new Border { Width = 22, IsHitTestVisible = false, Classes = { "git-history-actions-fade" } };
            var plate = new Border { Child = copyBtn, Padding = new Thickness(2, 0, 4, 0), Classes = { "git-history-actions-plate" } };
            Grid.SetColumn(plate, 1);
            var overlay = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Stretch, Classes = { "git-history-row-actions" }, Children = { fade, plate } };
            var right = new Grid { Children = { content, overlay } };
            Grid.SetColumn(right, 1);
            Children.Add(_graph);
            Children.Add(right);

            var menu = new RowMenuFlyout();
            owner.PopulateCommitActionsMenu(menu, () => _commit, includeFullSha: true);
            ContextFlyout = menu;
        }

        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            _badges.Children.Clear();
            if (DataContext is not GitHistoryRowItem item)
            {
                _commit = null;
                _graph.Row = null;
                return;
            }
            _commit = item.Commit;
            _graph.Row = item.Graph;
            _subject.Text = item.Commit.Subject;
            _subject.FontWeight = item.Commit.IsHead ? FontWeight.SemiBold : FontWeight.Normal;
            _shortSha.Text = item.Commit.ShortId;
            _author.Text = item.Commit.AuthorName;
            _time.Text = FormatGitRelativeTime(item.Commit.CommittedAt);
            ToolTip.SetTip(_time, item.Commit.CommittedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));

            for (var i = 0; i < Math.Min(2, item.Commit.Refs.Count); i++)
                _badges.Children.Add(BuildRefBadge(item.Commit.Refs[i]));
            if (item.Commit.Refs.Count > 2)
            {
                var overflow = new Border { Classes = { "git-ref-badge", "local" }, Child = new TextBlock { Text = $"+{item.Commit.Refs.Count - 2}", FontSize = 10 } };
                ToolTip.SetTip(overflow, string.Join(", ", item.Commit.Refs.Select(r => r.Name)));
                _badges.Children.Add(overflow);
            }
        }
    }

    private static Border BuildRefBadge(GitRefBadge badge)
    {
        var kindClass = badge.Kind switch
        {
            GitRefBadgeKind.HeadBranch or GitRefBadgeKind.HeadDetached => "head",
            GitRefBadgeKind.RemoteBranch => "remote",
            GitRefBadgeKind.Tag => "tag",
            _ => "local",
        };
        var text = badge.Kind == GitRefBadgeKind.HeadBranch ? "HEAD → " + badge.Name : badge.Name;
        var pill = new Border
        {
            Classes = { "git-ref-badge", kindClass },
            Child = new TextBlock
            {
                Text = text, FontSize = 10, MaxWidth = 110, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = badge.Kind is GitRefBadgeKind.HeadBranch or GitRefBadgeKind.HeadDetached ? FontWeight.SemiBold : FontWeight.Normal,
            },
        };
        ToolTip.SetTip(pill, text);
        return pill;
    }

    private void UpdateHistorySplitLayout()
    {
        var desired = _selectedHistoryCommit is null ? HistorySplitMode.Closed
            : _historyHost.Bounds.Width >= HistoryWideThreshold ? HistorySplitMode.Horizontal
            : HistorySplitMode.Vertical;
        if (desired == _historySplitMode) return;
        _historySplitMode = desired;

        switch (desired)
        {
            case HistorySplitMode.Horizontal:
                ApplyHistoryTracks(new(380), 260, GridLength.Auto, GridLength.Star, 280, GridLength.Star, 0, new(0), new(0), 0, col: 2, row: 0, showCol: true, showRow: false);
                break;
            case HistorySplitMode.Vertical:
                ApplyHistoryTracks(GridLength.Star, 0, new(0), new(0), 0, GridLength.Star, 100, GridLength.Auto, GridLength.Star, 100, col: 0, row: 2, showCol: false, showRow: true);
                break;
            default:
                ApplyHistoryTracks(GridLength.Star, 0, new(0), new(0), 0, GridLength.Star, 0, new(0), new(0), 0, col: 0, row: 0, showCol: false, showRow: false);
                break;
        }
    }

    private void ApplyHistoryTracks(GridLength c0, double c0Min, GridLength c1, GridLength c2, double c2Min,
        GridLength r0, double r0Min, GridLength r1, GridLength r2, double r2Min, int col, int row, bool showCol, bool showRow)
    {
        var cols = _historySplitGrid.ColumnDefinitions;
        var rows = _historySplitGrid.RowDefinitions;
        cols[0].MinWidth = c0Min; cols[0].Width = c0; cols[1].Width = c1; cols[2].MinWidth = c2Min; cols[2].Width = c2;
        rows[0].MinHeight = r0Min; rows[0].Height = r0; rows[1].Height = r1; rows[2].MinHeight = r2Min; rows[2].Height = r2;
        _historyColSplitter.IsVisible = showCol;
        _historyRowSplitter.IsVisible = showRow;
        _historyDetailHost.IsVisible = showCol || showRow;
        Grid.SetColumn(_historyDetailHost, col);
        Grid.SetRow(_historyDetailHost, row);
    }

    private void CloseHistoryDetail()
    {
        _selectedHistoryCommit = null;
        _selectedCommitPaths = null;
        _historyDetailGeneration++;
        _historyDiffRebuilds.Clear();
        _openedHistoryFiles.Clear();
        _suppressHistorySelection = true;
        _historyList.SelectedItem = null;
        _suppressHistorySelection = false;
        UpdateHistorySplitLayout();
    }

    private void OpenHistoryDetail(GitHistoryCommit commit)
    {
        _selectedHistoryCommit = commit;
        _selectedCommitPaths = null;
        _historyDiffRebuilds.Clear();
        _openedHistoryFiles.Clear();
        _collapsedHistoryDirs.Clear();
        _historyDetailScroll.Offset = default;
        UpdateHistorySplitLayout();
        RenderHistoryDetailContent(commit, paths: null, loading: true, ++_historyDetailGeneration);
        _ = LoadHistoryDetailPathsAsync(commit, _historyDetailGeneration);
    }

    private async Task LoadHistoryDetailPathsAsync(GitHistoryCommit commit, int generation)
    {
        var root = _historyLoadedRoot ?? _root ?? "";
        if (root.Length == 0 || ReadReviewRequested is not { } read)
        {
            if (generation == _historyDetailGeneration)
                RenderHistoryDetailContent(commit, GitChangedPaths.Stopped(GitCommitListOutcome.Failed), loading: false, generation);
            return;
        }
        try
        {
            var answer = await read(new(GitReviewScope.History, root, commit.Id, null, null, null, false));
            if (generation != _historyDetailGeneration || _selectedHistoryCommit?.Id != commit.Id) return;
            _selectedCommitPaths = answer.Paths ?? GitChangedPaths.Stopped(GitCommitListOutcome.Failed);
            RenderHistoryDetailContent(commit, _selectedCommitPaths, loading: false, generation);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (generation != _historyDetailGeneration) return;
            _selectedCommitPaths = GitChangedPaths.Stopped(GitCommitListOutcome.Failed, ex.Message);
            RenderHistoryDetailContent(commit, _selectedCommitPaths, loading: false, generation);
        }
    }

    private void RenderHistoryDetailContent(GitHistoryCommit commit, GitChangedPaths? paths, bool loading, int detailGeneration)
    {
        _historyDiffRebuilds.Clear();
        _historyDetailBody.Children.Clear();

        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 2 };
        var subject = HistorySelectableText(commit.Subject, 13.5, "Hub.TextPrimary", FontWeight.SemiBold);
        subject.VerticalAlignment = VerticalAlignment.Center;
        headerRow.Children.Add(subject);

        var copyIcon = HubActionIcon.Create("Hub.Icon.Copy", size: 12);
        var copyBtn = HistoryIconButton(copyIcon, "GitHistoryCopySha");
        copyBtn.VerticalAlignment = VerticalAlignment.Top;
        HubActionIcon.AttachCopyFeedback(copyBtn, copyIcon, async () =>
        {
            await CopyToClipboardAsync(commit.Id, HubStrings.Get("GitHistoryCopiedSha"), "git-sha-copied");
            return true;
        });
        Grid.SetColumn(copyBtn, 1);

        var moreMenu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        PopulateCommitActionsMenu(moreMenu, () => commit, includeFullSha: false);
        var moreBtn = HistoryIconButton(HubActionIcon.More(), null);
        moreBtn.VerticalAlignment = VerticalAlignment.Top;
        moreBtn.Flyout = moreMenu;
        Grid.SetColumn(moreBtn, 2);

        var closeBtn = HistoryIconButton(HubActionIcon.Close(), "GitHistoryCloseDetail", CloseHistoryDetail);
        closeBtn.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(closeBtn, 3);
        headerRow.Children.AddRange([copyBtn, moreBtn, closeBtn]);
        _historyDetailBody.Children.Add(headerRow);

        if (commit.Refs.Count > 0)
        {
            var refs = new WrapPanel { ItemSpacing = 4, LineSpacing = 4 };
            foreach (var badge in commit.Refs) refs.Children.Add(BuildRefBadge(badge));
            _historyDetailBody.Children.Add(refs);
        }

        var authorLine = string.IsNullOrEmpty(commit.AuthorEmail) ? commit.AuthorName : $"{commit.AuthorName} <{commit.AuthorEmail}>";
        _historyDetailBody.Children.Add(Themed(new TextBlock { Text = $"{authorLine} · {commit.CommittedAt:yyyy-MM-dd HH:mm}", FontSize = 11.5, TextWrapping = TextWrapping.Wrap }, "Hub.TextSecondary"));

        var shaRow = new WrapPanel { ItemSpacing = 6, LineSpacing = 4 };
        shaRow.Children.Add(Themed(new TextBlock { Text = commit.ShortId, FontFamily = ThemedFont("Hub.Font.Mono"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center }, "Hub.TextTertiary"));
        if (commit.Parents.Count > 0)
        {
            shaRow.Children.Add(Themed(new TextBlock { Text = "· " + HubStrings.Get(commit.Parents.Count > 1 ? "GitHistoryParentsLabel" : "GitHistoryParentLabel"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center }, "Hub.TextTertiary"));
            foreach (var parentId in commit.Parents)
            {
                var chip = new Button { Content = parentId[..Math.Min(7, parentId.Length)], Classes = { "git-parent-chip" }, FontFamily = ThemedFont("Hub.Font.Mono") };
                ToolTip.SetTip(chip, parentId);
                chip.Click += (_, _) => _ = NavigateToCommitAsync(parentId);
                shaRow.Children.Add(chip);
            }
        }
        _historyDetailBody.Children.Add(shaRow);

        if (!string.IsNullOrWhiteSpace(commit.Body))
        {
            var body = HistorySelectableText(commit.Body, 12, "Hub.TextBody");
            body.Margin = new Thickness(0, 2);
            _historyDetailBody.Children.Add(body);
        }

        var divider = new Border { Height = 1 };
        divider.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
        _historyDetailBody.Children.Add(divider);

        var filesHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        var filesLabel = paths is { IsReadable: true }
            ? (paths.Paths.Count == 1 ? HubStrings.Get("GitHistoryFileChangedSingular")
                : string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitHistoryFilesChangedFormat"), paths.Paths.Count))
            : "";
        filesHeader.Children.Add(Themed(new TextBlock { Text = filesLabel, FontSize = 11.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, "Hub.TextSecondary"));
        if (paths is { IsReadable: true } r && (r.Added > 0 || r.Removed > 0))
        {
            var counts = CountLabels(r.Added, r.Removed);
            Grid.SetColumn(counts, 1);
            filesHeader.Children.Add(counts);
        }
        var viewToggle = HistoryIconButton(
            HubActionIcon.Create(_historyTreeMode ? "Hub.Icon.TreeView" : "Hub.Icon.ListView", size: 12),
            _historyTreeMode ? "GitHistoryViewAsList" : "GitHistoryViewAsTree",
            () => { _historyTreeMode = !_historyTreeMode; RenderHistoryDetailContent(commit, _selectedCommitPaths, loading: false, detailGeneration); });
        viewToggle.Name = "GitHistoryFileViewToggle";
        Grid.SetColumn(viewToggle, 2);
        filesHeader.Children.Add(viewToggle);
        _historyDetailBody.Children.Add(filesHeader);

        if (loading) { _historyDetailBody.Children.Add(EmptyLine("InspectorRepoReading")); return; }
        if (paths is null || !paths.IsReadable)
        {
            _historyDetailBody.Children.Add(EmptyLine("InspectorCommitsFailed"));
            if (paths?.Detail is { Length: > 0 } err) _historyDetailBody.Children.Add(Prose(err));
            return;
        }
        if (paths.Paths.Count == 0) { _historyDetailBody.Children.Add(EmptyLine("InspectorCommitEmpty")); return; }

        bool IsStale() => detailGeneration != _historyDetailGeneration || _selectedHistoryCommit?.Id != commit.Id;
        Task<GitFileComparison?> ReadFile(GitChangedPath file, bool whole) => ReadCommitHistoryFileAsync(commit.Id, file, whole);
        Control FileRow(GitChangedPath file, string? displayName, double indent)
            => BuildPathRow(file, ReadFile, displayName, _historyDiffRebuilds, _openedHistoryFiles, indent, IsStale, restoreRepoScroll: false);

        if (_historyTreeMode) RenderHistoryTreeNodes(GitChangedPathTree.Build(paths.Paths), 0, detailGeneration, commit, FileRow);
        else foreach (var file in paths.Paths) _historyDetailBody.Children.Add(FileRow(file, null, 0));
    }

    private void RenderHistoryTreeNodes(IReadOnlyList<GitChangedTreeNode> nodes, int depth, int detailGeneration,
        GitHistoryCommit commit, Func<GitChangedPath, string?, double, Control> buildFileRow)
    {
        foreach (var node in nodes)
        {
            if (node.IsDirectory)
            {
                var collapsed = _collapsedHistoryDirs.Contains(node.FullPath);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*"), ClipToBounds = true };
                row.Children.Add(WorkspaceExplorer.CreateDirectoryChevron(expanded: !collapsed));
                var name = new TextBlock { Text = node.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Classes = { "workspace-file-label" } };
                Grid.SetColumn(name, 1);
                row.Children.Add(name);
                var dirBtn = new Button
                {
                    Content = row, Classes = { "workspace-file-row" },
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6 + depth * 14, 4, 6, 4), CornerRadius = new CornerRadius(6),
                };
                ToolTip.SetTip(dirBtn, node.FullPath);
                var key = node.FullPath;
                dirBtn.Click += (_, _) =>
                {
                    if (!_collapsedHistoryDirs.Add(key)) _collapsedHistoryDirs.Remove(key);
                    if (_selectedHistoryCommit?.Id == commit.Id)
                        RenderHistoryDetailContent(commit, _selectedCommitPaths, loading: false, detailGeneration);
                };
                _historyDetailBody.Children.Add(dirBtn);
                if (!collapsed) RenderHistoryTreeNodes(node.Children, depth + 1, detailGeneration, commit, buildFileRow);
            }
            else if (node.File is { } file)
            {
                _historyDetailBody.Children.Add(buildFileRow(file, node.Name, depth * 14));
            }
        }
    }

    private async Task<GitFileComparison?> ReadCommitHistoryFileAsync(string commitId, GitChangedPath path, bool whole)
    {
        if (ReadReviewRequested is not { } read) return null;
        var answer = await read(new(GitReviewScope.History, _historyLoadedRoot ?? _root ?? "", commitId, null, null, path.RelativePath, whole, OriginalPath: path.OriginalPath));
        return answer.File is { } file && string.Equals(file.Path, path.RelativePath, StringComparison.Ordinal) ? file : null;
    }

    private async Task NavigateToCommitAsync(string commitId)
    {
        if (_historyItems.FirstOrDefault(i => string.Equals(i.Commit.Id, commitId, StringComparison.Ordinal)) is { } existing)
        {
            _historyList.SelectedItem = existing;
            _historyList.ScrollIntoView(existing);
            return;
        }
        var root = _historyLoadedRoot ?? _root;
        if (string.IsNullOrEmpty(root) || ReadCommitHistory is not { } read) return;
        var generation = ++_historyDetailGeneration;
        var page = await read(root, new(0, 1, GitHistoryRefScope.SpecificRef, commitId), CancellationToken.None);
        if (generation != _historyDetailGeneration || !page.IsReadable || page.Commits.Count == 0) return;
        _suppressHistorySelection = true;
        _historyList.SelectedItem = null;
        _suppressHistorySelection = false;
        OpenHistoryDetail(page.Commits[0]);
    }

    private void CompareCommitWithWorkingTree(GitHistoryCommit commit)
    {
        _base = commit.ShortId;
        _branchPaths = GitChangedPaths.Stopped(GitCommitListOutcome.Ok);
        _pathsFor = null;
        SetScope(GitReviewScope.Branch);
    }

    private void CreateBranchFromCommit(GitHistoryCommit commit)
    {
        if (_repository is { IsReadable: true } state && !NotifyIfGitBusy())
            OpenCreateBranchFromRef(state, commit.Id, commit.ShortId);
    }

    private async Task CheckoutCommitDetachedAsync(GitHistoryCommit commit)
    {
        if (_repository is not { IsReadable: true } state || !TryCurrentState(state, out var current) || NotifyIfGitBusy()) return;
        var message = string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitHistoryCheckoutDetachedConfirm"), commit.ShortId);
        var answer = await HubDialog.ShowAsync(TopLevel.GetTopLevel(this) as Window,
            HubStrings.Get("GitCheckoutDetached"), message, HubDialogButtons.OkCancel, primaryCaption: HubStrings.Get("GitCheckoutTo"));
        if (answer == HubDialogResult.Ok)
            RequestGit(current, WorkspaceGitAction.CheckoutRef, title: commit.Id, refKind: GitRefKind.Tag, detach: true);
    }
}
