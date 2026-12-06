using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>The same browser is docked or drawn as a drawer. Hiding it stops observation, not its browse state.
/// Browsing reads only expanded folders on demand with local ignore dimming; a search builds one path catalog lazily,
/// watched while active or queried.</summary>
internal sealed class WorkspaceFileTree : Grid, IDisposable
{
    private readonly Func<WorkspaceToolScope> _scopeFor;
    private readonly string? _root;
    private readonly StackPanel _rows = new() { Spacing = 2 };
    private readonly Dictionary<string, WorkspaceDirectoryListing> _directories = new(WorkspacePathComparer);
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
    private string? _selected;
    private string? _browseSelected;
    private bool _searching;
    private bool _active;
    private bool _disposed;
    private bool _fullRefreshNeeded;
    private bool _searchRefreshNeeded;
    private int _generation;

    internal static StringComparer WorkspacePathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal event Action? CloseRequested;
    internal event Action<string>? FileRequested;
    internal event Action? OpenFolderRequested;

    internal WorkspaceFileTree(string? root, Func<WorkspaceToolScope> scopeFor)
    {
        _root = NormalizeRoot(root);
        _scopeFor = scopeFor;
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
        var scroll = new ScrollViewer
        {
            Content = _rows,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Grid.SetRow(scroll, 2);
        Children.Add(scroll);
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

    internal void Reveal(string path)
    {
        _selected = path;
        List<string>? missing = null;
        if (!_searching && _root is { Length: > 0 })
        {
            var relative = Path.GetRelativePath(_root, path);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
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
        if (!_active) return;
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
        foreach (var listing in listings) _directories.Add(listing.Key, listing.Value);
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

        foreach (var item in loaded)
        {
            if (IsVisibleDirectory(item.Key)) _directories[item.Key] = item.Value;
        }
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
            _directories.Remove(stale);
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

    private void RenderRows()
    {
        _rows.Children.Clear();
        if (_root is not { Length: > 0 })
        {
            var open = new Button { Name = "WorkspaceOpenFolder", Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Center, Classes = { "compact", "quiet" } };
            open.Bind(ContentControl.ContentProperty, new DynamicResourceExtension("GroupNewWorkspaceTip"));
            open.Click += (_, _) => OpenFolderRequested?.Invoke();
            _rows.Children.Add(open);
            return;
        }
        if (Query.Length > 0)
        {
            if (_searchResults is null) { Notice("WorkspaceSearchingFiles"); return; }
            if (_searchResults.Error is { } error) { AddError(error, 0); return; }
            foreach (var entry in _searchResults.Entries) AddEntry(entry, 0);
            if (_rows.Children.Count == 0) Notice("WorkspaceNoFileMatches");
            else if (_searchResults.Truncated) AddNotice("WorkspaceFileSearchLimit");
            return;
        }
        if (!_directories.ContainsKey(_root)) return;
        AddDirectory(_root, 0);
        if (_rows.Children.Count == 0) Notice("WorkspaceNoFiles");
    }

    private void AddDirectory(string directory, int depth)
    {
        if (!_directories.TryGetValue(directory, out var listing)) return;
        if (listing.Error is { } error) { AddError(error, depth); return; }
        foreach (var entry in listing.Entries)
        {
            AddEntry(entry, depth);
            if (entry.IsDirectory && _expanded.Contains(entry.Path)) AddDirectory(entry.Path, depth + 1);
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
        if (entry.IsDirectory)
        {
            // Match the arrow's aspect ratio so stretching does not pin spare ink to the slot's top-left.
            var arrow = new Avalonia.Controls.Shapes.Path
            {
                Width = 40.0 / 7, Height = 8, Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = new RotateTransform(_expanded.Contains(entry.Path) ? 90 : 0),
                RenderTransformOrigin = RelativePoint.Center, IsHitTestVisible = false,
            };
            arrow.Bind(Avalonia.Controls.Shapes.Path.DataProperty, new DynamicResourceExtension("Hub.Icon.ChevronRight"));
            arrow.Bind(Avalonia.Controls.Shapes.Path.FillProperty,
                new DynamicResourceExtension(entry.IsIgnored ? "Hub.TextTertiary" : "Hub.TextSecondary"));
            row.Children.Add(arrow);
        }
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
        };
        button.Classes.Set("selected", WorkspacePathComparer.Equals(_selected, entry.Path));
        button.Classes.Set("ignored", !searching && entry.IsIgnored);
        ToolTip.SetTip(button, entry.Path);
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
}
