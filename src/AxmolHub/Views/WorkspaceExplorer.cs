using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>The same browser is docked or drawn as a drawer. Hiding it stops observation, not its browse state.
/// Browsing reads only expanded folders on demand with local ignore dimming; a search builds one path catalog lazily,
/// watched while active or queried.</summary>
internal sealed class WorkspaceExplorer : Grid, IDisposable
{
    private readonly Func<WorkspaceToolScope> _scopeFor;
    private readonly Func<Window?> _ownerFor;
    private readonly Func<bool> _isAssistantMode;
    private readonly Func<string, bool, bool> _hasDirtyDocumentsUnder;
    private readonly string? _root;
    private readonly StackPanel _rows = new() { Spacing = 2 };
    private readonly ScrollViewer _scroll;
    private readonly ContextMenu _contextMenu = new();
    private Button? _contextTargetButton;
    private bool _contextMenuOpen;
    private readonly Dictionary<string, WorkspaceDirectoryListing> _directories = new(WorkspacePathComparer);
    private readonly Dictionary<string, int> _directoryLoads = new(WorkspacePathComparer);
    private readonly HashSet<string> _expanded = new(WorkspacePathComparer);
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(WorkspacePathComparer);
    private readonly HashSet<string> _dirtyDirectories = new(WorkspacePathComparer);
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _searchTimer;
    private WorkspaceIgnoreRules? _ignoreRules;
    private string? _browseScope;
    private CancellationTokenSource? _browseCancellation;
    private CancellationTokenSource? _searchCancellation;
    private WorkspaceFileSearch? _searchResults;
    private Task<WorkspaceFileCatalog>? _catalogTask;
    private CancellationTokenSource? _catalogCancellation;
    private string? _catalogScope;
    private FileSystemWatcher? _searchWatcher;
    private readonly TextBox _filter;
    private string Query => _filter.Text?.Trim() ?? "";
    private readonly Button _close;
    private enum InlineEditKind { NewFile, NewFolder, Rename }
    private sealed class InlineEditState
    {
        public required InlineEditKind Kind { get; init; }
        public required string ParentDirectory { get; init; }
        public WorkspaceDirectoryEntry? RenameEntry { get; init; }
        public required StackPanel Container { get; init; }
        public required Grid RowGrid { get; init; }
        public required TextBox Input { get; init; }
        public required TextBlock Error { get; init; }
        public bool Ready { get; set; }
        public bool Finishing { get; set; }
        public bool NeedsInitialFocus { get; set; } = true;
    }
    private InlineEditState? _inlineEdit;
    private bool _rebuildingRows;
    private string? _selected;
    private string? _browseSelected;
    private string? _pendingScrollPath;
    private bool _pendingFocusRow;
    private bool _searching;
    private bool _active;
    private bool _disposed;
    private bool _fullRefreshNeeded;
    private bool _searchRefreshNeeded;
    private int _generation;
    private int _loadSequence;

    internal static StringComparer WorkspacePathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static StringComparison WorkspacePathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool IsUnderRoot(string? root, string path)
    {
        if (root is not { Length: > 0 } || string.IsNullOrWhiteSpace(path)) return false;
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static bool IsPathAffected(string candidate, string target, bool isDirectory)
    {
        if (WorkspacePathComparer.Equals(candidate, target)) return true;
        if (!isDirectory) return false;
        var prefix = Path.TrimEndingDirectorySeparator(target) + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, WorkspacePathComparison);
    }

    internal static string? TryRemapPath(string candidate, string oldPath, string newPath, bool isDirectory)
    {
        if (WorkspacePathComparer.Equals(candidate, oldPath)) return newPath;
        if (!isDirectory) return null;
        var prefix = Path.TrimEndingDirectorySeparator(oldPath) + Path.DirectorySeparatorChar;
        return candidate.Length > prefix.Length && candidate.StartsWith(prefix, WorkspacePathComparison)
            ? Path.Combine(newPath, candidate[prefix.Length..])
            : null;
    }

    internal event Action? CloseRequested;
    internal event Action<string>? FileRequested;
    internal event Action? OpenFolderRequested;
    internal event Action<string>? OpenInTerminalRequested;
    internal event Action<string>? AddToChatRequested;
    internal event Action<UserFeedback>? FeedbackRequested;
    internal event Action<string, string, bool>? PathRenamed;
    internal event Action<string, bool>? PathDeleted;

    internal WorkspaceExplorer(
        string? root,
        Func<WorkspaceToolScope> scopeFor,
        Func<Window?>? ownerFor = null,
        Func<bool>? isAssistantMode = null,
        Func<string, bool, bool>? hasDirtyDocumentsUnder = null)
    {
        _root = NormalizeRoot(root);
        _scopeFor = scopeFor;
        _ownerFor = ownerFor ?? (() => TopLevel.GetTopLevel(this) as Window);
        _isAssistantMode = isAssistantMode ?? (() => true);
        _hasDirtyDocumentsUnder = hasDirtyDocumentsUnder ?? ((_, _) => false);
        RowDefinitions = new RowDefinitions("Auto,Auto,*");
        ClipToBounds = true;
        Bind(BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceAlt"));
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(8) };
        var name = new TextBlock
        {
            Text = _root is { Length: > 0 }
                ? (Path.GetFileName(_root) is { Length: > 0 } leaf ? leaf : _root)
                : HubStrings.Get("WorkspaceFiles"),
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(name, _root);
        header.Children.Add(name);
        var actionsMenu = new MenuFlyout();
        var actions = new Button { Name = "WorkspaceFileActions", Content = HubActionIcon.More(),
            Width = 28, Height = 28, Margin = default, Classes = { "viewer-action" }, Flyout = actionsMenu };
        actions.Bind(ToolTip.TipProperty, new DynamicResourceExtension("WorkspaceActions"));
        var open = new MenuItem { Name = "WorkspaceOpenOtherFolder" };
        open.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(
            _root is { Length: > 0 } ? "WorkspaceOpenOtherFolder" : "GroupNewWorkspaceTip"));
        open.Click += (_, _) => OpenFolderRequested?.Invoke();
        actionsMenu.Items.Add(open);
        var refresh = new MenuItem { Name = "WorkspaceRefreshFiles", IsEnabled = _root is { Length: > 0 } };
        refresh.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension("WorkspaceRefreshFiles"));
        refresh.Click += (_, _) => _ = RefreshAsync();
        actionsMenu.Items.Add(refresh);
        var collapseAll = new MenuItem { Name = "WorkspaceCollapseAll", IsEnabled = false };
        collapseAll.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension("WorkspaceCollapseAll"));
        collapseAll.Click += (_, _) => CollapseAll();
        actionsMenu.Items.Add(collapseAll);
        actionsMenu.Opening += (_, _) => collapseAll.IsEnabled = _root is { Length: > 0 } && _expanded.Count > 0;
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        _close = ActionButton("WorkspaceCloseFiles", "Hub.Icon.Close");
        _close.Click += (_, _) => CloseRequested?.Invoke();
        Grid.SetColumn(_close, 2);
        header.Children.Add(_close);
        Children.Add(header);
        _filter = new TextBox { Name = "WorkspaceFileFilter", Margin = default, Height = 28, MinHeight = 0,
            FontSize = 12, CornerRadius = new CornerRadius(8), Padding = new Thickness(26, 3, 28, 3),
            VerticalContentAlignment = VerticalAlignment.Center };
        _filter.Bind(TextBox.PlaceholderTextProperty, new DynamicResourceExtension("WorkspaceFilterFiles"));
        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); _ = SearchAsync(); };
        _filter.TextChanged += (_, _) =>
        {
            CancelInlineEdit(restoreFocus: false);
            var searching = Query.Length > 0;
            if (searching && !_searching) _browseSelected = _selected;
            else if (!searching && _searching) _selected = _browseSelected;
            _searching = searching;
            CancelSearch();
            _searchResults = null;
            RenderRows();
            if (_active && Query.Length > 0) _searchTimer.Start();
        };
        var search = new Grid { Margin = new Thickness(8, 0, 8, 8), IsVisible = _root is { Length: > 0 } };
        search.Children.Add(_filter);
        var searchIcon = HubActionIcon.Create("Hub.Icon.Search");
        searchIcon.Width = searchIcon.Height = 12;
        searchIcon.HorizontalAlignment = HorizontalAlignment.Left;
        searchIcon.VerticalAlignment = VerticalAlignment.Center;
        searchIcon.Margin = new Thickness(8, 0, 0, 0);
        search.Children.Add(searchIcon);
        var clear = ActionButton("ClearSearch", "Hub.Icon.Close");
        clear.Name = "WorkspaceClearFileSearch";
        clear.Width = clear.Height = 24;
        clear.Padding = default;
        clear.IsVisible = false;
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        clear.VerticalAlignment = VerticalAlignment.Center;
        clear.Margin = new Thickness(0, 0, 3, 0);
        clear.Click += (_, _) => { _filter.Text = ""; FocusFilter(); };
        _filter.TextChanged += (_, _) => clear.IsVisible = !string.IsNullOrEmpty(_filter.Text);
        search.Children.Add(clear);
        Grid.SetRow(search, 1);
        Children.Add(search);
        _scroll = new ScrollViewer
        {
            Content = _rows,
            Background = Brushes.Transparent,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            ContextMenu = _contextMenu,
        };
        _scroll.AddHandler(Control.ContextRequestedEvent, OnTreeContextRequested, RoutingStrategies.Tunnel);
        _contextMenu.Opened += (_, _) =>
        {
            _contextMenuOpen = true;
            _contextTargetButton?.Classes.Set("context-open", true);
        };
        _contextMenu.Closed += OnContextMenuClosed;
        Grid.SetRow(_scroll, 2);
        Children.Add(_scroll);
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); _ = FlushPendingRefreshAsync(); };
    }

    private static string? NormalizeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return Path.TrimEndingDirectorySeparator(root);
        }
    }

    private static Button ActionButton(string tip, string icon)
    {
        var glyph = icon == "Hub.Icon.Close" ? HubActionIcon.Close() : HubActionIcon.Create(icon);
        // Match the close glyph's eight-unit footprint rather than the larger toolbar ring.
        if (glyph is Avalonia.Controls.Shapes.Path ring) ring.Width = ring.Height = 8;
        var button = new Button { Name = tip, Content = glyph,
            Width = 28, Height = 28, Margin = default, Classes = { "viewer-action" } };
        button.Bind(ToolTip.TipProperty, new DynamicResourceExtension(tip));
        return button;
    }

    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active) _ = RefreshAsync();
        else
        {
            CancelInlineEdit(restoreFocus: false);
            if (_contextMenu.IsOpen) _contextMenu.Close();
            ClearContextHighlight();
            _pendingScrollPath = null;
            _pendingFocusRow = false;
            ++_generation;
            _refreshTimer.Stop();
            _dirtyDirectories.Clear();
            _fullRefreshNeeded = false;
            _searchRefreshNeeded = false;
            CancelBrowse();
            CancelSearch();
            InvalidateCatalog();
            StopWatchers();
        }
    }

    internal void FocusFilter() => _filter.Focus();

    internal void Reveal(string path, bool clearFilter = false, bool scrollIntoView = false, bool focusRow = false)
    {
        if (clearFilter && Query.Length > 0) _filter.Text = "";
        _selected = path;
        if (scrollIntoView)
        {
            _pendingScrollPath = path;
            _pendingFocusRow = focusRow;
        }
        List<string>? missing = null;
        if (!_searching && _root is { Length: > 0 } && IsUnderRoot(_root, path))
        {
            var immediateParent = Path.GetDirectoryName(path);
            var parent = immediateParent;
            while (parent is not null && !WorkspacePathComparer.Equals(parent, _root))
            {
                _expanded.Add(parent);
                if (!_directories.ContainsKey(parent)) (missing ??= []).Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
            if (!_directories.ContainsKey(_root)) (missing ??= []).Add(_root);
            if (immediateParent is not null
                && _directories.TryGetValue(immediateParent, out var listing)
                && !listing.Entries.Any(entry => WorkspacePathComparer.Equals(entry.Path, path)))
            {
                (missing ??= []).Add(immediateParent);
            }
        }
        RenderRows();
        if (_active && !_searching && missing is { Count: > 0 })
            _ = LoadDirectoriesAsync(missing, includeExpandedDescendants: false);
    }

    internal void RefreshScope()
    {
        var key = ScopeKey(_scopeFor());
        if ((_browseScope is null || _browseScope == key) && (_catalogScope is null || _catalogScope == key)) return;
        StopWatchers();
        _directories.Clear();
        _directoryLoads.Clear();
        _dirtyDirectories.Clear();
        _searchResults = null;
        ResetIgnoreRules();
        InvalidateCatalog();
        _ = RefreshAsync();
    }

    internal Task RefreshAsync()
    {
        InvalidateCatalog();
        return RefreshVisibleAsync(resetIgnoreRules: true);
    }

    internal async Task<IReadOnlyList<WorkspaceDirectoryEntry>> GetFilesSnapshotAsync(CancellationToken cancellationToken)
    {
        if (_root is not { Length: > 0 }) return [];
        // A watcher invalidates the catalog, not the palette query. Retry just this source once;
        // under sustained churn an empty file group still lets the query publish its message hits.
        for (var attempt = 0; attempt < 2 && !_disposed; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GetIgnoreRules(_scopeFor());
            EnsureSearchWatcher();
            var loading = CatalogAsync();
            var lifetime = _catalogCancellation!.Token;
            try
            {
                var catalog = await loading.WaitAsync(cancellationToken);
                lifetime.ThrowIfCancellationRequested();
                if (catalog.Error is not null) return [];
                var files = await catalog.FilesAsync(lifetime).WaitAsync(cancellationToken);
                lifetime.ThrowIfCancellationRequested();
                return files;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
        }
        return [];
    }

    private async Task FlushPendingRefreshAsync()
    {
        if (!_active || _contextMenuOpen || _inlineEdit is not null) return;
        if (_fullRefreshNeeded)
        {
            _fullRefreshNeeded = false;
            _searchRefreshNeeded = false;
            _dirtyDirectories.Clear();
            await RefreshVisibleAsync(resetIgnoreRules: true);
            return;
        }

        var refreshSearch = _searchRefreshNeeded;
        _searchRefreshNeeded = false;
        if (_dirtyDirectories.Count > 0)
        {
            var dirty = _dirtyDirectories.ToArray();
            _dirtyDirectories.Clear();
            await LoadDirectoriesAsync(dirty, includeExpandedDescendants: false);
        }
        if (refreshSearch && _active && Query.Length > 0)
            await SearchAsync();
    }

    private async Task RefreshVisibleAsync(bool resetIgnoreRules)
    {
        if (!_active) return;
        if (_root is not { Length: > 0 }) { RenderRows(); return; }
        CancelSearch();
        _searchResults = null;
        _dirtyDirectories.Clear();
        _fullRefreshNeeded = false;
        _searchRefreshNeeded = false;
        if (Query.Length > 0)
        {
            RenderRows();
            EnsureSearchWatcher();
        }
        if (resetIgnoreRules) ResetIgnoreRules();
        var generation = ++_generation;
        var loadId = ++_loadSequence;
        var token = ResetBrowseCancellation();
        var scope = _scopeFor();
        var rules = GetIgnoreRules(scope);
        var expanded = _expanded.ToHashSet(WorkspacePathComparer);
        // Observe before enumerating so writes made while the asynchronous read is in flight do not fall into a watch gap.
        SyncWatchers(expanded.Append(_root));
        if (_directories.Count == 0) Notice("WorkspaceReadingFiles");
        Dictionary<string, WorkspaceDirectoryListing> listings;
        try
        {
            listings = await Task.Run(() =>
            {
                var result = new Dictionary<string, WorkspaceDirectoryListing>(WorkspacePathComparer);
                var pending = new Stack<string>();
                pending.Push(_root);
                while (pending.TryPop(out var directory))
                {
                    token.ThrowIfCancellationRequested();
                    var listing = WorkspaceDirectoryReader.Read(scope, directory, token,
                        isIgnored: rules.ForDirectory(directory));
                    result[directory] = listing;
                    foreach (var child in listing.Entries)
                        if (child.IsDirectory && expanded.Contains(child.Path)) pending.Push(child.Path);
                }
                return result;
            }, token);
        }
        catch (OperationCanceledException) { return; }
        if (!_active || generation != _generation) return;
        _directories.Clear();
        _directoryLoads.Clear();
        foreach (var listing in listings)
        {
            _directories.Add(listing.Key, listing.Value);
            _directoryLoads[listing.Key] = loadId;
        }
        RenderRows();
        SyncWatchers(VisibleWatchedDirectories());
        // Catch folders expanded concurrently while this refresh was in flight.
        var missingExpanded = MissingExpandedDirectories();
        if (missingExpanded.Count > 0)
            _ = LoadDirectoriesAsync(missingExpanded, includeExpandedDescendants: true);
        if (Query.Length > 0) await SearchAsync();
    }

    private async Task LoadDirectoriesAsync(IEnumerable<string> startDirectories, bool includeExpandedDescendants)
    {
        if (!_active || _root is not { Length: > 0 }) return;
        var targets = startDirectories.Where(IsVisibleDirectory).Distinct(WorkspacePathComparer).ToArray();
        if (targets.Length == 0) return;

        var generation = _generation;
        var loadId = ++_loadSequence;
        // Stamp targets before awaiting disk reads so an older in-flight snapshot cannot overwrite a newer refresh.
        foreach (var target in targets)
        {
            _directoryLoads[target] = loadId;
            if (!includeExpandedDescendants) continue;
            foreach (var dir in _expanded)
                if (IsPathAffected(dir, target, isDirectory: true)) _directoryLoads[dir] = loadId;
        }
        var token = EnsureBrowseToken();
        var scope = _scopeFor();
        var rules = GetIgnoreRules(scope);
        var expanded = _expanded.ToHashSet(WorkspacePathComparer);
        SyncWatchers(VisibleWatchedDirectories().Concat(targets));
        Dictionary<string, WorkspaceDirectoryListing> loaded;
        try
        {
            loaded = await Task.Run(() =>
            {
                var result = new Dictionary<string, WorkspaceDirectoryListing>(WorkspacePathComparer);
                var pending = new Stack<string>(targets);
                while (pending.TryPop(out var directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (result.ContainsKey(directory)) continue;
                    var listing = WorkspaceDirectoryReader.Read(scope, directory, token,
                        isIgnored: rules.ForDirectory(directory));
                    result[directory] = listing;
                    if (!includeExpandedDescendants) continue;
                    foreach (var child in listing.Entries)
                        if (child.IsDirectory && expanded.Contains(child.Path)) pending.Push(child.Path);
                }
                return result;
            }, token);
        }
        catch (OperationCanceledException) { return; }
        if (!_active || generation != _generation) return;

        var applied = false;
        foreach (var item in loaded)
        {
            if (!IsVisibleDirectory(item.Key)) continue;
            if (_directoryLoads.TryGetValue(item.Key, out var latest) && loadId < latest) continue;
            _directories[item.Key] = item.Value;
            _directoryLoads[item.Key] = loadId;
            applied = true;
        }
        if (!applied) return;
        PruneUnreachableDirectories();
        RenderRows();
        SyncWatchers(VisibleWatchedDirectories());
    }

    private bool IsVisibleDirectory(string directory)
        => _root is { Length: > 0 }
           && (WorkspacePathComparer.Equals(directory, _root) || _expanded.Contains(directory));

    private void PruneUnreachableDirectories()
    {
        if (_root is not { Length: > 0 } || !_directories.ContainsKey(_root)) return;
        var reachable = new HashSet<string>(WorkspacePathComparer);
        var pending = new Stack<string>();
        pending.Push(_root);
        while (pending.TryPop(out var directory))
        {
            if (!reachable.Add(directory)) continue;
            if (!_directories.TryGetValue(directory, out var listing)) continue;
            foreach (var entry in listing.Entries)
                if (entry.IsDirectory && _expanded.Contains(entry.Path)) pending.Push(entry.Path);
        }
        foreach (var stale in _directories.Keys.Where(key => !reachable.Contains(key)).ToArray())
        {
            _directories.Remove(stale);
            _directoryLoads.Remove(stale);
        }
    }

    private List<string> MissingExpandedDirectories()
    {
        var missing = new List<string>();
        if (_root is not { Length: > 0 } || !_directories.ContainsKey(_root)) return missing;
        var seen = new HashSet<string>(WorkspacePathComparer);
        var pending = new Stack<string>();
        pending.Push(_root);
        while (pending.TryPop(out var directory))
        {
            if (!seen.Add(directory)) continue;
            if (!_directories.TryGetValue(directory, out var listing))
            {
                missing.Add(directory);
                continue;
            }
            foreach (var entry in listing.Entries)
                if (entry.IsDirectory && _expanded.Contains(entry.Path)) pending.Push(entry.Path);
        }
        return missing;
    }

    private IEnumerable<string> VisibleWatchedDirectories()
    {
        if (_root is not { Length: > 0 }) yield break;
        if (!_directories.ContainsKey(_root))
        {
            yield return _root;
            yield break;
        }
        var seen = new HashSet<string>(WorkspacePathComparer);
        var pending = new Stack<string>();
        pending.Push(_root);
        while (pending.TryPop(out var directory))
        {
            if (!seen.Add(directory)) continue;
            if (_directories.TryGetValue(directory, out var listing))
            {
                if (listing.Error is not null) continue;
                yield return directory;
                foreach (var entry in listing.Entries)
                    if (entry.IsDirectory && _expanded.Contains(entry.Path)) pending.Push(entry.Path);
            }
            else if (_expanded.Contains(directory))
            {
                yield return directory;
            }
        }
    }

    private void CancelBrowse()
    {
        _browseCancellation?.Cancel();
        _browseCancellation?.Dispose();
        _browseCancellation = null;
    }

    private CancellationToken ResetBrowseCancellation()
    {
        CancelBrowse();
        _browseCancellation = new CancellationTokenSource();
        return _browseCancellation.Token;
    }

    private CancellationToken EnsureBrowseToken()
        => (_browseCancellation ??= new CancellationTokenSource()).Token;

    private WorkspaceIgnoreRules GetIgnoreRules(WorkspaceToolScope scope)
    {
        var key = ScopeKey(scope);
        if (_ignoreRules is null || _browseScope != key)
        {
            _browseScope = key;
            _ignoreRules = new WorkspaceIgnoreRules(scope, _root!);
        }
        return _ignoreRules;
    }

    private void ResetIgnoreRules()
    {
        _ignoreRules = null;
        _browseScope = null;
    }

    private void CancelSearch()
    {
        _searchTimer.Stop();
        _searchCancellation?.Cancel();
        _searchCancellation = null;
    }

    private async Task SearchAsync()
    {
        CancelSearch();
        if (!_active || _root is not { Length: > 0 } || Query.Length == 0) return;
        var query = Query;
        using var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        try
        {
            EnsureSearchWatcher();
            var catalog = await CatalogAsync().WaitAsync(cancellation.Token);
            if (!_active || _searchCancellation != cancellation || _catalogCancellation is null) return;
            var lifetime = _catalogCancellation.Token;
            var files = await catalog.FilesAsync(lifetime).WaitAsync(cancellation.Token);
            var results = catalog.Error is { } error ? new WorkspaceFileSearch([], error, false)
                : await Task.Run(() => WorkspaceFileCatalog.Search(files, query, cancellation.Token));
            if (!_active || _searchCancellation != cancellation || Query != query
                || _catalogScope != ScopeKey(_scopeFor())) return;
            _searchResults = results;
            RenderRows();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_searchCancellation == cancellation) _searchCancellation = null;
        }
    }

    private static string ScopeKey(WorkspaceToolScope scope)
        => System.Text.Json.JsonSerializer.Serialize(new { scope.Sandbox, scope.Guards });

    private void InvalidateCatalog()
    {
        _catalogCancellation?.Cancel();
        _catalogCancellation?.Dispose();
        _catalogCancellation = null;
        _catalogTask = null;
        _catalogScope = null;
    }

    private Task<WorkspaceFileCatalog> CatalogAsync()
    {
        var scope = _scopeFor();
        var key = ScopeKey(scope);
        if (_catalogScope != key) InvalidateCatalog();
        if (_catalogTask is not null) return _catalogTask;
        _catalogScope = key;
        var lifetime = new CancellationTokenSource();
        _catalogCancellation = lifetime;
        var token = lifetime.Token;
        return _catalogTask = Task.Run(() => WorkspaceFileCatalog.CreateAsync(scope, _root!, token));
    }

    private void EnsureSearchWatcher()
    {
        if (_searchWatcher is not null || _root is not { Length: > 0 }
            || !WorkspacePaths.ResolveDirectory(_scopeFor().Sandbox, _root, _scopeFor().Guards).IsAllowed) return;
        try
        {
            var watcher = new FileSystemWatcher(_root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            };
            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnChanged;
            watcher.Changed += OnChanged;
            watcher.Error += (_, _) => QueueFullRefresh();
            watcher.EnableRaisingEvents = true;
            _searchWatcher = watcher;
            InvalidateCatalog();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private void SyncWatchers(IEnumerable<string> directories)
    {
        var scope = _scopeFor();
        var allowed = directories.Where(directory =>
            WorkspacePaths.ResolveDirectory(scope.Sandbox, directory, scope.Guards).IsAllowed).ToHashSet(WorkspacePathComparer);
        foreach (var obsolete in _watchers.Keys.Where(directory => !allowed.Contains(directory)).ToArray())
        {
            _watchers[obsolete].Dispose();
            _watchers.Remove(obsolete);
        }
        foreach (var directory in allowed)
        {
            if (_watchers.ContainsKey(directory)) continue;
            try
            {
                var watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                };
                watcher.Changed += OnChanged;
                watcher.Created += OnChanged;
                watcher.Deleted += OnChanged;
                watcher.Renamed += OnChanged;
                watcher.Error += (_, _) => QueueFullRefresh();
                watcher.EnableRaisingEvents = true;
                _watchers.Add(directory, watcher);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs args)
    {
        var name = Path.GetFileName(args.FullPath);
        var relative = _root is null ? "" : Path.GetRelativePath(_root, args.FullPath).Replace('\\', '/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rulesChanged = WorkspacePathComparer.Equals(name, ".gitignore")
            || relative.Equals(".git/index", comparison)
            || relative.Equals(".git/info/exclude", comparison)
            || relative.Equals(".git/config", comparison)
            || relative.Equals(".git/HEAD", comparison);
        if (args.ChangeType == WatcherChangeTypes.Changed && !rulesChanged) return;
        if (relative.StartsWith(".git/", comparison) && !rulesChanged) return;

        var rules = _ignoreRules;
        var ignoredByGit = !rulesChanged && args.ChangeType != WatcherChangeTypes.Renamed
            && rules?.IsIgnored(args.FullPath, Directory.Exists(args.FullPath)) == true;
        var invalidatesCatalog = !ignoredByGit;
        var parent = Path.GetDirectoryName(args.FullPath);
        var oldParent = args is RenamedEventArgs renamed ? Path.GetDirectoryName(renamed.OldFullPath) : null;

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            // Separate catalog invalidation from visible tree repainting so the command palette
            // always sees newly created, deleted, or renamed files even while the tree pane is closed.
            if (invalidatesCatalog) InvalidateCatalog();
            if (!_active) return;
            if (rulesChanged)
            {
                _fullRefreshNeeded = true;
                RestartRefreshTimer();
                return;
            }
            var needsTimer = false;
            if (parent is { Length: > 0 } && IsVisibleDirectory(parent))
            {
                _dirtyDirectories.Add(parent);
                needsTimer = true;
            }
            if (oldParent is { Length: > 0 } && IsVisibleDirectory(oldParent))
            {
                _dirtyDirectories.Add(oldParent);
                needsTimer = true;
            }
            if (invalidatesCatalog && Query.Length > 0)
            {
                _searchRefreshNeeded = true;
                needsTimer = true;
            }
            if (needsTimer) RestartRefreshTimer();
        });
    }

    private void QueueFullRefresh() => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed) return;
        InvalidateCatalog();
        if (!_active) return;
        _fullRefreshNeeded = true;
        RestartRefreshTimer();
    });

    private void RestartRefreshTimer()
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private void FlushDeferredRefreshIfNeeded()
    {
        if (!_contextMenuOpen && _inlineEdit is null
            && (_fullRefreshNeeded || _dirtyDirectories.Count > 0 || _searchRefreshNeeded))
        {
            _ = FlushPendingRefreshAsync();
        }
    }

    private void RenderRows()
    {
        var active = _inlineEdit;
        var wasFocused = active?.Input.IsFocused == true;
        var selStart = active?.Input.SelectionStart ?? 0;
        var selEnd = active?.Input.SelectionEnd ?? 0;
        var caret = active?.Input.CaretIndex ?? 0;
        var inlineAttached = false;

        void InsertInlineEditRow(InlineEditState edit, int depth, bool searching)
        {
            edit.RowGrid.ColumnDefinitions = new ColumnDefinitions(searching ? "22,*" : "18,*");
            edit.Container.Margin = searching ? new Thickness(4, 0) : default;
            edit.RowGrid.Margin = new Thickness(searching ? 8 : 6 + depth * 14, searching ? 2 : 1, 6, searching ? 2 : 1);
            edit.Error.Margin = new Thickness(searching ? 8 + 22 : 6 + depth * 14 + 18, 0, 6, 2);
            _rows.Children.Add(edit.Container);
            inlineAttached = true;
        }

        void AddDirectoryRows(string directory, int depth)
        {
            if (active is { Kind: InlineEditKind.NewFile or InlineEditKind.NewFolder }
                && WorkspacePathComparer.Equals(active.ParentDirectory, directory))
            {
                InsertInlineEditRow(active, depth, searching: false);
            }
            if (!_directories.TryGetValue(directory, out var listing)) return;
            if (listing.Error is { } error) { AddError(error, depth); return; }
            foreach (var entry in listing.Entries)
            {
                if (active is { Kind: InlineEditKind.Rename, RenameEntry: { } target }
                    && WorkspacePathComparer.Equals(target.Path, entry.Path))
                {
                    InsertInlineEditRow(active, depth, searching: false);
                }
                else
                {
                    AddEntry(entry, depth);
                }
                if (entry.IsDirectory && _expanded.Contains(entry.Path)) AddDirectoryRows(entry.Path, depth + 1);
            }
        }

        _rebuildingRows = true;
        try
        {
            // Detach before clearing so the live TextBox can be re-inserted without discarding user input.
            if (active?.Container.Parent is Panel parent) parent.Children.Remove(active.Container);
            _rows.Children.Clear();
            if (_root is not { Length: > 0 })
            {
                var open = new Button { Name = "WorkspaceOpenFolder", Margin = new Thickness(8),
                    HorizontalAlignment = HorizontalAlignment.Center, Classes = { "compact", "quiet" } };
                open.Bind(ContentControl.ContentProperty, new DynamicResourceExtension("GroupNewWorkspaceTip"));
                open.Click += (_, _) => OpenFolderRequested?.Invoke();
                _rows.Children.Add(open);
            }
            else if (Query.Length > 0)
            {
                if (_searchResults is null) Notice("WorkspaceSearchingFiles");
                else if (_searchResults.Error is { } error) AddError(error, 0);
                else
                {
                    foreach (var entry in _searchResults.Entries)
                    {
                        if (active is { Kind: InlineEditKind.Rename, RenameEntry: { } target }
                            && WorkspacePathComparer.Equals(target.Path, entry.Path))
                        {
                            InsertInlineEditRow(active, 0, searching: true);
                        }
                        else
                        {
                            AddEntry(entry, 0);
                        }
                    }
                    if (_rows.Children.Count == 0) Notice("WorkspaceNoFileMatches");
                    else if (_searchResults.Truncated) AddNotice("WorkspaceFileSearchLimit");
                }
            }
            else if (!_directories.ContainsKey(_root))
            {
                if (active is { Kind: InlineEditKind.NewFile or InlineEditKind.NewFolder }
                    && WorkspacePathComparer.Equals(active.ParentDirectory, _root))
                {
                    InsertInlineEditRow(active, 0, searching: false);
                }
            }
            else
            {
                AddDirectoryRows(_root, 0);
                if (_rows.Children.Count == 0) Notice("WorkspaceNoFiles");
            }
        }
        finally
        {
            _rebuildingRows = false;
        }

        if (active is not null && ReferenceEquals(_inlineEdit, active))
        {
            if (!inlineAttached)
            {
                active.Finishing = true;
                _inlineEdit = null;
                FlushDeferredRefreshIfNeeded();
            }
            else if (active.NeedsInitialFocus)
            {
                Dispatcher.UIThread.Post(() => FocusInlineEdit(active), DispatcherPriority.Input);
            }
            else if (wasFocused)
            {
                active.Input.Focus();
                active.Input.CaretIndex = caret;
                active.Input.SelectionStart = selStart;
                active.Input.SelectionEnd = selEnd;
            }
        }
    }

    private void AddError(string error, int depth)
    {
        _rows.Children.Add(new TextBlock { Text = HubStrings.Get("WorkspaceFilesUnavailable") + error,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8 + depth * 14, 4, 8, 4) });
    }

    private void AddEntry(WorkspaceDirectoryEntry entry, int depth)
    {
        var searching = Query.Length > 0;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(searching ? "22,Auto,*" : "18,*"), ClipToBounds = true };
        if (entry.IsDirectory) row.Children.Add(CreateDirectoryChevron(_expanded.Contains(entry.Path), entry.IsIgnored));
        else if (searching) row.Children.Add(FileTypeIcon(entry.Name));
        var label = new TextBlock
        {
            Text = entry.Name, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Classes = { "workspace-file-label" },
        };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        if (searching)
        {
            label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));
            var directory = Path.GetDirectoryName(Path.GetRelativePath(_root!, entry.Path)) ?? "";
            var location = new TextBlock
            {
                Text = directory.Replace('\\', '/'), Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            location.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextSecondary"));
            Grid.SetColumn(location, 2);
            row.Children.Add(location);
            // A short basename gets its natural width; a long one yields a small, bounded slot to its directory.
            row.SizeChanged += (_, _) =>
            {
                var width = Math.Max(0, row.Bounds.Width - 22);
                var maximum = directory.Length == 0 ? width : width * 0.72;
                if (Math.Abs(label.MaxWidth - maximum) > 0.1) label.MaxWidth = maximum;
            };
        }
        var button = new Button
        {
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(searching ? 8 : 6 + depth * 14, searching ? 5 : 4, 6, searching ? 5 : 4),
            Margin = searching ? new Thickness(4, 0) : default,
            CornerRadius = new CornerRadius(6), Classes = { "workspace-file-row" },
            Tag = entry,
        };
        button.Classes.Set("selected", WorkspacePathComparer.Equals(_selected, entry.Path));
        button.Classes.Set("ignored", !searching && entry.IsIgnored);
        ToolTip.SetTip(button, entry.Path);
        button.KeyDown += (_, e) => OnRowKeyDown(entry, e);
        button.Click += (_, _) =>
        {
            if (entry.IsDirectory)
            {
                if (_expanded.Remove(entry.Path))
                {
                    PruneUnreachableDirectories();
                    SyncWatchers(VisibleWatchedDirectories());
                    RenderRows();
                }
                else
                {
                    _expanded.Add(entry.Path);
                    RenderRows();
                    _ = LoadDirectoriesAsync([entry.Path], includeExpandedDescendants: true);
                }
            }
            else
            {
                _selected = entry.Path;
                RenderRows();
                FileRequested?.Invoke(entry.Path);
            }
        };
        _rows.Children.Add(button);
        if (_active && _pendingScrollPath is { } scrollTarget && WorkspacePathComparer.Equals(scrollTarget, entry.Path))
        {
            var shouldFocus = _pendingFocusRow;
            _pendingScrollPath = null;
            _pendingFocusRow = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (!button.IsAttachedToVisualTree() || _inlineEdit is not null) return;
                button.BringIntoView();
                if (shouldFocus) button.Focus();
            }, DispatcherPriority.Loaded);
        }
    }

    private void OnRowKeyDown(WorkspaceDirectoryEntry entry, KeyEventArgs e)
    {
        if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None)
        {
            if (WorkspaceFileActions.CanManage(_scopeFor(), entry.Path))
            {
                e.Handled = true;
                BeginInlineRename(entry);
            }
            return;
        }
        var isDelete = (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
            || (OperatingSystem.IsMacOS() && e.Key == Key.Back && e.KeyModifiers == KeyModifiers.Meta);
        if (isDelete && WorkspaceFileActions.CanManage(_scopeFor(), entry.Path))
        {
            e.Handled = true;
            _ = DeleteEntryAsync(entry);
        }
    }

    private void OnTreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_root is not { Length: > 0 } || IsInsideScrollBar(e.Source as Visual))
        {
            e.Handled = true;
            return;
        }
        if (_inlineEdit is { } active)
        {
            var source = e.Source as Visual;
            // Preserve the standard TextBox edit menu (Cut/Copy/Paste) while blocking the tree menu on the inline row.
            if (IsVisualDescendant(source, active.Input)) return;
            if (IsVisualDescendant(source, active.Container))
            {
                e.Handled = true;
                return;
            }
        }
        var rowButton = FindRowButton(e.Source as Visual);
        var entry = rowButton?.Tag as WorkspaceDirectoryEntry;
        PrepareContextMenu(entry, rowButton);
    }

    private static bool IsVisualDescendant(Visual? source, Visual target)
    {
        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, target)) return true;
        }
        return false;
    }

    private static bool IsInsideScrollBar(Visual? source)
    {
        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (current is ScrollBar) return true;
        }
        return false;
    }

    private static Button? FindRowButton(Visual? source)
    {
        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (current is Button button && button.Classes.Contains("workspace-file-row"))
                return button;
        }
        return null;
    }

    private void OnContextMenuClosed(object? sender, RoutedEventArgs e)
    {
        if (_contextMenu.IsOpen) return;
        _contextMenuOpen = false;
        ClearContextHighlight();
        FlushDeferredRefreshIfNeeded();
    }

    private void ClearContextHighlight()
    {
        if (_contextTargetButton is null) return;
        _contextTargetButton.Classes.Set("context-open", false);
        _contextTargetButton = null;
    }

    private void PrepareContextMenu(WorkspaceDirectoryEntry? entry, Button? rowButton)
    {
        if (_contextMenu.IsOpen) _contextMenu.Close();
        ClearContextHighlight();
        _contextTargetButton = rowButton;
        _contextMenu.Items.Clear();

        if (_root is not { Length: > 0 } root) return;

        var scope = _scopeFor();
        var searching = Query.Length > 0;
        var hasPreviousSection = false;

        void AddSection(Action populate)
        {
            var before = _contextMenu.Items.Count;
            if (hasPreviousSection) _contextMenu.Items.Add(new Separator());
            var afterSeparator = _contextMenu.Items.Count;
            populate();
            if (_contextMenu.Items.Count == afterSeparator)
            {
                if (hasPreviousSection) _contextMenu.Items.RemoveAt(before);
            }
            else
            {
                hasPreviousSection = true;
            }
        }

        MenuItem AddItem(string tag, string captionKey, Action click, bool enabled = true)
        {
            var item = new MenuItem { Tag = tag, IsEnabled = enabled };
            item.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(captionKey));
            item.Click += (_, _) => click();
            _contextMenu.Items.Add(item);
            return item;
        }

        void EmitFeedback(UserFeedback feedback) => FeedbackRequested?.Invoke(feedback);

        if (entry is { IsDirectory: false })
        {
            if (searching)
            {
                AddSection(() =>
                {
                    AddItem("revealInExplorerView", "WorkspaceRevealInExplorerView",
                        () => Reveal(entry.Path, clearFilter: true, scrollIntoView: true, focusRow: true));
                });
            }

            if (_isAssistantMode())
            {
                AddSection(() =>
                {
                    var canRead = WorkspacePaths.ResolveRead(scope.Sandbox, entry.Path, scope.Guards).IsAllowed;
                    AddItem("addToChat", "WorkspaceAddToChat", () => AddToChatRequested?.Invoke(entry.Path), enabled: canRead);
                });
            }

            AddSection(() =>
            {
                _contextMenu.Items.Add(FileRevealMenu.Create(_ownerFor, () => entry.Path, directory: false));
                _contextMenu.Items.Add(FileRevealMenu.CreateCopyPath(_ownerFor, () => entry.Path, relative: false, report: EmitFeedback));
                _contextMenu.Items.Add(FileRevealMenu.CreateCopyPath(_ownerFor,
                    () => FileRevealMenu.RelativePathFor(_root, entry.Path), relative: true, report: EmitFeedback));
            });

            AddSection(() =>
            {
                var canManage = WorkspaceFileActions.CanManage(scope, entry.Path);
                AddItem("rename", "WorkspaceRename", () => BeginInlineRename(entry), enabled: canManage);
                AddItem("delete", "WorkspaceDelete", () => _ = DeleteEntryAsync(entry), enabled: canManage);
            });
            return;
        }

        if (entry is { IsDirectory: true })
        {
            var canCreate = WorkspaceFileActions.CanCreateIn(scope, entry.Path);
            var canManage = WorkspaceFileActions.CanManage(scope, entry.Path);

            AddSection(() =>
            {
                AddItem("newFile", "WorkspaceNewFile", () => BeginInlineCreate(entry.Path, isDirectory: false), enabled: canCreate);
                AddItem("newFolder", "WorkspaceNewFolder", () => BeginInlineCreate(entry.Path, isDirectory: true), enabled: canCreate);
            });

            AddSection(() =>
            {
                _contextMenu.Items.Add(FileRevealMenu.Create(_ownerFor, () => entry.Path, directory: true));
                AddItem("openInTerminal", "OpenInTerminal", () => OpenInTerminalRequested?.Invoke(entry.Path),
                    enabled: Directory.Exists(entry.Path));
                _contextMenu.Items.Add(FileRevealMenu.CreateCopyPath(_ownerFor, () => entry.Path, relative: false, report: EmitFeedback));
                _contextMenu.Items.Add(FileRevealMenu.CreateCopyPath(_ownerFor,
                    () => FileRevealMenu.RelativePathFor(_root, entry.Path), relative: true, report: EmitFeedback));
            });

            AddSection(() =>
            {
                AddItem("rename", "WorkspaceRename", () => BeginInlineRename(entry), enabled: canManage);
                AddItem("delete", "WorkspaceDelete", () => _ = DeleteEntryAsync(entry), enabled: canManage);
            });

            AddSection(() =>
            {
                AddItem("refresh", "WorkspaceRefreshFolder", () => _ = RefreshDirectoryAsync(entry.Path));
            });
            return;
        }

        // Empty space targets the workspace root directory.
        var canCreateRoot = WorkspaceFileActions.CanCreateIn(scope, root);
        AddSection(() =>
        {
            AddItem("newFile", "WorkspaceNewFile", () => BeginInlineCreate(root, isDirectory: false), enabled: canCreateRoot);
            AddItem("newFolder", "WorkspaceNewFolder", () => BeginInlineCreate(root, isDirectory: true), enabled: canCreateRoot);
        });

        AddSection(() =>
        {
            _contextMenu.Items.Add(FileRevealMenu.Create(_ownerFor, () => root, directory: true));
            AddItem("openInTerminal", "OpenInTerminal", () => OpenInTerminalRequested?.Invoke(root),
                enabled: Directory.Exists(root));
            _contextMenu.Items.Add(FileRevealMenu.CreateCopyPath(_ownerFor, () => root, relative: false, report: EmitFeedback));
        });

        AddSection(() =>
        {
            AddItem("refresh", "WorkspaceRefreshFiles", () => _ = RefreshAsync());
            AddItem("collapseAll", "WorkspaceCollapseAll", CollapseAll, enabled: _expanded.Count > 0);
        });
    }

    internal bool HasActiveInlineEdit => _inlineEdit is not null;

    internal bool CancelInlineEdit(bool restoreFocus = true)
    {
        if (_inlineEdit is not { } active) return false;
        active.Finishing = true;
        _inlineEdit = null;
        if (restoreFocus && _active)
        {
            if (active.RenameEntry is { } entry)
            {
                _pendingScrollPath = entry.Path;
                _pendingFocusRow = true;
            }
            else if (_root is { Length: > 0 } && !WorkspacePathComparer.Equals(active.ParentDirectory, _root))
            {
                _pendingScrollPath = active.ParentDirectory;
                _pendingFocusRow = true;
            }
        }
        RenderRows();
        FlushDeferredRefreshIfNeeded();
        return true;
    }

    internal static Avalonia.Controls.Shapes.Path CreateDirectoryChevron(bool expanded, bool ignored = false)
    {
        // Match the arrow's aspect ratio so stretching does not pin spare ink to the slot's top-left.
        var arrow = new Avalonia.Controls.Shapes.Path
        {
            Width = 40.0 / 7, Height = 8, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = new RotateTransform(expanded ? 90 : 0),
            RenderTransformOrigin = RelativePoint.Center, IsHitTestVisible = false,
        };
        arrow.Bind(Avalonia.Controls.Shapes.Path.DataProperty, new DynamicResourceExtension("Hub.Icon.ChevronRight"));
        arrow.Bind(Avalonia.Controls.Shapes.Path.FillProperty,
            new DynamicResourceExtension(ignored ? "Hub.TextTertiary" : "Hub.TextSecondary"));
        return arrow;
    }

    private void BeginInlineCreate(string parentDirectory, bool isDirectory)
    {
        if (_contextMenu.IsOpen) _contextMenu.Close();
        CancelInlineEdit(restoreFocus: false);
        // Clear any active search filter before creating the state because TextChanged cancels inline edits.
        if (Query.Length > 0) _filter.Text = "";

        List<string> missing = [];
        if (_root is { Length: > 0 })
        {
            if (WorkspacePathComparer.Equals(parentDirectory, _root) || IsUnderRoot(_root, parentDirectory))
            {
                var current = parentDirectory;
                while (current is { Length: > 0 } && !WorkspacePathComparer.Equals(current, _root))
                {
                    _expanded.Add(current);
                    if (!_directories.ContainsKey(current)) missing.Add(current);
                    current = Path.GetDirectoryName(current);
                }
            }
            if (!_directories.ContainsKey(_root)) missing.Add(_root);
        }

        Control icon;
        if (isDirectory)
        {
            icon = CreateDirectoryChevron(expanded: false);
        }
        else
        {
            var fileIcon = HubActionIcon.Create("Hub.Icon.File");
            fileIcon.HorizontalAlignment = HorizontalAlignment.Center;
            fileIcon.VerticalAlignment = VerticalAlignment.Center;
            icon = fileIcon;
        }

        var state = BuildInlineEditState(
            isDirectory ? InlineEditKind.NewFolder : InlineEditKind.NewFile,
            parentDirectory,
            renameEntry: null,
            initialText: "",
            placeholder: HubStrings.Get(isDirectory ? "WorkspaceNewFolderPlaceholder" : "WorkspaceNewFilePlaceholder"),
            icon: icon);
        _inlineEdit = state;
        RenderRows();
        if (missing.Count > 0 && _active)
            _ = LoadDirectoriesAsync(missing, includeExpandedDescendants: false);
    }

    private void BeginInlineRename(WorkspaceDirectoryEntry entry)
    {
        if (_contextMenu.IsOpen) _contextMenu.Close();
        CancelInlineEdit(restoreFocus: false);

        Control? icon = entry.IsDirectory
            ? CreateDirectoryChevron(_expanded.Contains(entry.Path), entry.IsIgnored)
            : Query.Length > 0 ? FileTypeIcon(entry.Name) : null;

        var state = BuildInlineEditState(
            InlineEditKind.Rename,
            Path.GetDirectoryName(entry.Path) ?? _root ?? "",
            renameEntry: entry,
            initialText: entry.Name,
            placeholder: null,
            icon: icon);
        _inlineEdit = state;
        RenderRows();
    }

    private InlineEditState BuildInlineEditState(
        InlineEditKind kind,
        string parentDirectory,
        WorkspaceDirectoryEntry? renameEntry,
        string initialText,
        string? placeholder,
        Control? icon)
    {
        var input = new TextBox
        {
            Text = initialText,
            Classes = { "workspace-inline-input" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (placeholder is { Length: > 0 }) input.PlaceholderText = placeholder;

        var error = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        error.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.DangerText"));

        var rowGrid = new Grid { ClipToBounds = true };
        if (icon is not null) rowGrid.Children.Add(icon);
        Grid.SetColumn(input, 1);
        rowGrid.Children.Add(input);

        var container = new StackPanel { Spacing = 2 };
        container.Children.Add(rowGrid);
        container.Children.Add(error);

        var state = new InlineEditState
        {
            Kind = kind,
            ParentDirectory = parentDirectory,
            RenameEntry = renameEntry,
            Container = container,
            RowGrid = rowGrid,
            Input = input,
            Error = error,
        };

        input.TextChanged += (_, _) =>
        {
            if (state.Error.IsVisible)
            {
                state.Error.Text = "";
                state.Error.IsVisible = false;
                state.Input.Classes.Set("inline-error", false);
            }
        };
        input.GotFocus += (_, _) => state.Ready = true;
        input.LostFocus += (_, _) =>
        {
            if (_rebuildingRows || !state.Ready || state.Finishing || !ReferenceEquals(_inlineEdit, state)) return;
            _ = CommitInlineEditAsync(state, fromBlur: true);
        };
        input.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                _ = CommitInlineEditAsync(state, fromBlur: false);
            }
            else if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                CancelInlineEdit(restoreFocus: true);
            }
        }, RoutingStrategies.Tunnel);

        return state;
    }

    private void FocusInlineEdit(InlineEditState state)
    {
        if (!ReferenceEquals(_inlineEdit, state) || state.Finishing || !_active || !state.Input.IsAttachedToVisualTree())
            return;
        state.Container.BringIntoView();
        state.Input.Focus();
        if (state.RenameEntry is { } entry)
        {
            if (!entry.IsDirectory && state.Input.Text is { Length: > 0 } name && name.LastIndexOf('.') is > 0 and var dot)
            {
                state.Input.SelectionStart = 0;
                state.Input.SelectionEnd = dot;
            }
            else
            {
                state.Input.SelectAll();
            }
        }
        else
        {
            state.Input.CaretIndex = state.Input.Text?.Length ?? 0;
        }
        state.NeedsInitialFocus = false;
        if (state.Input.IsFocused) state.Ready = true;
    }

    private async Task CommitInlineEditAsync(InlineEditState state, bool fromBlur)
    {
        if (!ReferenceEquals(_inlineEdit, state) || state.Finishing) return;
        state.Finishing = true;

        var typed = (state.Input.Text ?? "").Trim();
        if (fromBlur && typed.Length == 0)
        {
            _inlineEdit = null;
            RenderRows();
            FlushDeferredRefreshIfNeeded();
            return;
        }

        void HandleFailure(string message, bool notifyOnBlur)
        {
            if (fromBlur)
            {
                _inlineEdit = null;
                RenderRows();
                FlushDeferredRefreshIfNeeded();
                if (notifyOnBlur) FeedbackRequested?.Invoke(UserFeedback.Error(message, "workspace-file-action"));
            }
            else
            {
                ShowInlineError(state, message);
            }
        }

        var scope = _scopeFor();
        if (state.RenameEntry is { } renameEntry)
        {
            var renameError = WorkspaceFileActions.ValidateRenameTarget(scope, renameEntry.Path, typed);
            if (renameError is not null)
            {
                HandleFailure(HubStrings.Get(renameError), notifyOnBlur: false);
                return;
            }

            var renameResult = WorkspaceFileActions.Rename(scope, renameEntry.Path, typed);
            if (!renameResult.Succeeded || renameResult.Path is not { Length: > 0 } renamed)
            {
                HandleFailure(FormatActionError(renameResult), notifyOnBlur: true);
                return;
            }

            _inlineEdit = null;
            if (!fromBlur)
            {
                _pendingScrollPath = renamed;
                _pendingFocusRow = true;
            }
            if (string.Equals(renamed, renameEntry.Path, StringComparison.Ordinal)) RenderRows();
            else await ApplyPathRenamedAsync(renameEntry.Path, renamed, renameEntry.IsDirectory);
            FlushDeferredRefreshIfNeeded();
            return;
        }

        var isDirectory = state.Kind == InlineEditKind.NewFolder;
        var validationError = WorkspaceFileActions.ValidateCreateTarget(scope, state.ParentDirectory, typed, isDirectory);
        if (validationError is not null)
        {
            HandleFailure(HubStrings.Get(validationError), notifyOnBlur: false);
            return;
        }

        var result = isDirectory
            ? WorkspaceFileActions.CreateDirectory(scope, state.ParentDirectory, typed)
            : WorkspaceFileActions.CreateFile(scope, state.ParentDirectory, typed);
        if (!result.Succeeded || result.Path is not { Length: > 0 } created)
        {
            HandleFailure(FormatActionError(result), notifyOnBlur: true);
            return;
        }

        _inlineEdit = null;
        InvalidateCatalog();
        var refreshTargets = new List<string>();
        if (_root is { Length: > 0 })
        {
            if (IsUnderRoot(_root, created))
            {
                var current = Path.GetDirectoryName(created);
                while (current is { Length: > 0 } && !WorkspacePathComparer.Equals(current, _root))
                {
                    _expanded.Add(current);
                    refreshTargets.Add(current);
                    current = Path.GetDirectoryName(current);
                }
            }
            refreshTargets.Add(_root);
        }
        _selected = created;
        _pendingScrollPath = created;
        _pendingFocusRow = isDirectory && !fromBlur;
        RenderRows();
        await LoadDirectoriesAsync(refreshTargets, includeExpandedDescendants: false);
        FlushDeferredRefreshIfNeeded();
        if (!isDirectory) FileRequested?.Invoke(created);
    }

    private static void ShowInlineError(InlineEditState state, string message)
    {
        state.Finishing = false;
        state.Error.Text = message;
        state.Error.IsVisible = true;
        state.Input.Classes.Set("inline-error", true);
        state.Input.Focus();
    }

    private static string FormatActionError(WorkspaceFileActionResult result)
    {
        var message = result.ErrorKey is { Length: > 0 } key ? HubStrings.Get(key) : HubStrings.Get("OperationFailed");
        if (!string.IsNullOrWhiteSpace(result.Detail) && result.ErrorKey == "OperationFailed")
            message += " " + result.Detail;
        return message;
    }

    private async Task DeleteEntryAsync(WorkspaceDirectoryEntry entry)
    {
        var title = HubStrings.Get(entry.IsDirectory ? "WorkspaceDeleteFolderTitle" : "WorkspaceDeleteFileTitle");
        var message = HubStrings.Get(entry.IsDirectory ? "WorkspaceDeleteFolderConfirm" : "WorkspaceDeleteFileConfirm");
        if (_hasDirtyDocumentsUnder(entry.Path, entry.IsDirectory))
            message += "\n\n" + HubStrings.Get("WorkspaceDeleteUnsavedWarning");

        var answer = await DeleteConfirmation.ShowAsync(
            _ownerFor(),
            title,
            entry.Name,
            entry.Path,
            message,
            HubStrings.Get("WorkspaceDeleteAction"));
        if (answer is not { } useRecycleBin) return;

        var result = await WorkspaceFileActions.DeleteAsync(_scopeFor(), entry.Path, useRecycleBin);
        if (result.Kind != FileOperationResultKind.Succeeded)
        {
            if (result.Kind != FileOperationResultKind.Cancelled)
                await HubDialog.ShowAsync(_ownerFor(), title, DeleteConfirmation.FailureReason(result));
            return;
        }

        await ApplyPathDeletedAsync(entry.Path, entry.IsDirectory);
    }

    private async Task ApplyPathRenamedAsync(string oldPath, string newPath, bool isDirectory)
    {
        if (isDirectory)
        {
            var updatedExpanded = new HashSet<string>(WorkspacePathComparer);
            foreach (var expanded in _expanded)
                updatedExpanded.Add(TryRemapPath(expanded, oldPath, newPath, isDirectory: true) ?? expanded);
            _expanded.Clear();
            foreach (var expanded in updatedExpanded) _expanded.Add(expanded);

            var remappedListings = _directories
                .Where(pair => IsPathAffected(pair.Key, oldPath, isDirectory: true))
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var stale in remappedListings)
            {
                _directories.Remove(stale);
                _directoryLoads.Remove(stale);
            }
        }

        if (_selected is { } sel && TryRemapPath(sel, oldPath, newPath, isDirectory) is { } mappedSel)
            _selected = mappedSel;
        if (_browseSelected is { } browseSel && TryRemapPath(browseSel, oldPath, newPath, isDirectory) is { } mappedBrowse)
            _browseSelected = mappedBrowse;

        InvalidateCatalog();
        PathRenamed?.Invoke(oldPath, newPath, isDirectory);

        var parent = Path.GetDirectoryName(newPath);
        if (parent is { Length: > 0 } && IsVisibleDirectory(parent))
            await LoadDirectoriesAsync([parent], includeExpandedDescendants: isDirectory);
        else
            RenderRows();
        if (Query.Length > 0) await SearchAsync();
    }

    private async Task ApplyPathDeletedAsync(string path, bool isDirectory)
    {
        _expanded.RemoveWhere(expanded => IsPathAffected(expanded, path, isDirectory));
        if (_selected is { } sel && IsPathAffected(sel, path, isDirectory)) _selected = null;
        if (_browseSelected is { } browseSel && IsPathAffected(browseSel, path, isDirectory)) _browseSelected = null;

        InvalidateCatalog();
        PathDeleted?.Invoke(path, isDirectory);

        var parent = Path.GetDirectoryName(path);
        if (parent is { Length: > 0 } && IsVisibleDirectory(parent))
            await LoadDirectoriesAsync([parent], includeExpandedDescendants: false);
        else
        {
            PruneUnreachableDirectories();
            SyncWatchers(VisibleWatchedDirectories());
            RenderRows();
        }
        if (Query.Length > 0) await SearchAsync();
    }

    private async Task RefreshDirectoryAsync(string directory)
    {
        InvalidateCatalog();
        if (IsVisibleDirectory(directory))
            await LoadDirectoriesAsync([directory], includeExpandedDescendants: true);
        else if (Path.GetDirectoryName(directory) is { Length: > 0 } parent && IsVisibleDirectory(parent))
            await LoadDirectoriesAsync([parent], includeExpandedDescendants: false);
    }

    private void CollapseAll()
    {
        CancelInlineEdit(restoreFocus: false);
        if (_expanded.Count == 0) return;
        _expanded.Clear();
        PruneUnreachableDirectories();
        SyncWatchers(VisibleWatchedDirectories());
        RenderRows();
    }

    internal static Control FileTypeIcon(string name)
    {
        var (caption, brushKey) = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".cs" => ("C#", "Hub.SuccessText"),
            ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hxx" => ("C+", "Hub.Link"),
            ".c" or ".h" => ("C", "Hub.Link"),
            ".js" or ".jsx" => ("JS", "Hub.WarningText"),
            ".ts" or ".tsx" => ("TS", "Hub.Link"),
            ".py" => ("Py", "Hub.WarningText"),
            ".lua" => ("Lu", "Hub.Link"),
            ".json" => ("{}", "Hub.WarningText"),
            ".sh" or ".ps1" => (">_", "Hub.SuccessText"),
            ".axaml" or ".xaml" or ".xml" or ".csproj" or ".props" => ("<>", "Hub.Link"),
            ".md" => ("MD", "Hub.TextSecondary"),
            _ => ((string?)null, "Hub.TextSecondary"),
        };
        Control icon;
        if (caption is not null)
        {
            var code = new TextBlock { Text = caption, FontSize = 10, FontWeight = FontWeight.SemiBold };
            code.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey));
            icon = code;
        }
        else
        {
            var document = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M0 0H6L10 4V13H0Z M6 0V4H10 M2 7H8 M2 10H8"),
                Width = 10, Height = 13, Stretch = Stretch.None,
                StrokeThickness = 1, StrokeJoin = PenLineJoin.Round,
            };
            document.Bind(Avalonia.Controls.Shapes.Path.StrokeProperty, new DynamicResourceExtension("Hub.TextSecondary"));
            icon = document;
        }
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.IsHitTestVisible = false;
        return new Grid { Width = 18, Height = 16, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false, Children = { icon } };
    }

    private void Notice(string key)
    {
        _rows.Children.Clear();
        AddNotice(key);
    }

    private void AddNotice(string key)
    {
        var text = new TextBlock { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        text.Bind(TextBlock.TextProperty, new DynamicResourceExtension(key));
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextSecondary"));
        _rows.Children.Add(text);
    }

    private void StopWatchers()
    {
        _searchWatcher?.Dispose();
        _searchWatcher = null;
        foreach (var watcher in _watchers.Values) watcher.Dispose();
        _watchers.Clear();
    }

    public void Dispose()
    {
        _disposed = true;
        _inlineEdit = null;
        if (_active) SetActive(false);
        else
        {
            // A palette snapshot can also own a catalog and watcher on an inactive tree.
            CancelBrowse();
            InvalidateCatalog();
            StopWatchers();
        }
    }

    internal Button CloseButtonForCheck => _close;
    internal TextBox FilterForCheck => _filter;
    internal string? SelectedForCheck => _selected;
    internal IReadOnlyCollection<string> ExpandedForCheck => _expanded;
    internal int EntryCountForCheck => _directories.Values.Sum(listing => listing.Entries.Count);

    internal ContextMenu OpenContextMenuForCheck(string? path)
    {
        Button? rowButton = null;
        WorkspaceDirectoryEntry? entry = null;
        if (path is not null)
        {
            rowButton = _rows.Children.OfType<Button>().FirstOrDefault(button =>
                button.Tag is WorkspaceDirectoryEntry candidate && WorkspacePathComparer.Equals(candidate.Path, path));
            entry = rowButton?.Tag as WorkspaceDirectoryEntry;
        }
        PrepareContextMenu(entry, rowButton);
        return _contextMenu;
    }

    internal TextBox? InlineEditInputForCheck => _inlineEdit?.Input;
    internal TextBlock? InlineEditErrorForCheck => _inlineEdit?.Error;
    internal bool HasRowForCheck(string path) => _rows.Children.OfType<Button>().Any(button =>
        button.Tag is WorkspaceDirectoryEntry candidate && WorkspacePathComparer.Equals(candidate.Path, path));
}
