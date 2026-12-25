using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>One workspace surface, lifted by the shell's existing inspector host. Files are documents;
/// Explorer View provides independent navigation. Runtime states outlive conversation switches.</summary>
internal sealed class WorkspaceView : Grid, IDisposable
{
    private sealed class Document(string path, string title, Control content, Func<bool> dirty)
    {
        internal string Path { get; set; } = path;
        internal string Title { get; set; } = title;
        internal Control Content { get; } = content;
        internal Func<bool> Dirty { get; } = dirty;
    }
    private sealed class State(string? root, WorkspaceExplorer tree)
    {
        internal string? Root { get; } = root;
        internal WorkspaceExplorer Tree { get; } = tree;
        internal List<Document> Documents { get; } = [];
        internal List<string> RecentFiles { get; } = [];
        internal List<WorkspaceBrowserView> Browsers { get; } = [];
        internal HashSet<string> Tools { get; } = ["plan", "repo"];
        internal string? Selected { get; set; } = "plan";
        internal bool TreeVisible { get; set; }
        internal bool ManuallyHidden { get; set; }
        internal double TreeWidth { get; set; } = 230;
        internal Func<WorkspaceToolScope> ScopeFor { get; set; } = null!;
    }
    private readonly Dictionary<string, State> _states = new(WorkspaceExplorer.WorkspacePathComparer);
    private readonly ConcurrentDictionary<string, IReadOnlyList<(string TabId, Uri? Url, bool Active)>> _browserSnapshots = new(WorkspaceExplorer.WorkspacePathComparer);
    private readonly InspectorPanel _inspector;
    private readonly Window _owner;
    private readonly Action<string> _log;
    private readonly Func<BrowserHistoryStore> _browserHistory;
    private readonly Grid _body;
    private readonly ContentControl _content = new();
    private readonly ContentControl _treeHost = new();
    private readonly GridSplitter _splitter;
    private sealed class Tab(string id, Border plate, TextBlock label, MenuItem entry, Button select,
        BrowserTabIcon? icon, double iconSlot, double extraWidth)
    {
        internal string Id { get; } = id;
        internal Border Plate { get; } = plate;
        internal TextBlock Label { get; } = label;
        internal MenuItem Entry { get; } = entry;
        internal Button Select { get; } = select;
        internal BrowserTabIcon? Icon { get; } = icon;
        internal double IconSlot { get; } = iconSlot;
        internal double ExtraWidth { get; set; } = extraWidth;
    }
    private sealed class BrowserTabIcon : Grid
    {
        private readonly ActivityGlyph _activity = new() { Width = 12, Height = 12, IsVisible = false };
        private readonly Image _favicon = new() { Width = 12, Height = 12, IsVisible = false };
        private readonly Control _globe = HubActionIcon.Create("Hub.Icon.Globe");

        internal BrowserTabIcon()
        {
            Width = Height = 12;
            IsHitTestVisible = false;
            VerticalAlignment = VerticalAlignment.Center;
            _activity.Bind(ActivityGlyph.TrackBrushProperty, new DynamicResourceExtension("Hub.TextSecondary"));
            // Inset the stretched geometry so its outer stroke stays inside the clipped tab content.
            _globe.Width = _globe.Height = 10;
            _globe.HorizontalAlignment = HorizontalAlignment.Center;
            _globe.VerticalAlignment = VerticalAlignment.Center;
            Children.Add(_globe);
            Children.Add(_favicon);
            Children.Add(_activity);
        }

        internal void Apply(WorkspaceBrowserView browser)
        {
            _activity.ApplyPhase(browser.Loading ? ActivityPhase.RunningTool : ActivityPhase.ShowingText);
            _favicon.Source = browser.Favicon;
            _favicon.IsVisible = !browser.Loading && browser.Favicon is not null;
            _globe.IsVisible = !browser.Loading && browser.Favicon is null;
        }
    }
    private const double AddTabGap = 4;
    private const double TabHeight = 24;
    private const double TabRadius = 12;
    private const double TabPadLeft = 10;
    private const double TabPadRight = 10;
    private const double TabPadRightDirty = 24;
    private const double TabFadeWidth = 42;
    private const double MaxTabWidth = 200;
    private const double BrowserIconSlotWidth = 17;
    private const double ToolIconSlotWidth = 19;
    private const double FileIconSlotWidth = 22;
    private const double BrowserTabWidth = 180;
    private readonly List<Tab> _tabs = [];
    private readonly StackPanel _tabRows = new() { Orientation = Orientation.Horizontal, Spacing = 4,
        VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
    private readonly Grid _tabGrid;
    private readonly Button _overflow;
    private readonly MenuFlyout _overflowMenu = new();
    private readonly Button _folder;
    private readonly StackPanel _empty;
    private State? _state;
    private State? _tabsState;
    private string _key = "";
    private bool _drawer;
    private bool _sizing;
    private bool _closingTabs;
    private bool _browserObscured;
    private bool _assistantMode = true;
    private readonly List<MenuItem> _assistantToolMenuItems = [];
    private double _editorFontSize = CodeEditorView.DefaultWorkspaceFontSize;
    private enum TabCloseScope { Single, All, Others, Right }
    internal Control TabStrip { get; }
    internal Control? VisibleTreeSplitter => _splitter.IsEffectivelyVisible ? _splitter : null;
    internal bool HasOpenDocuments => _state?.Documents.Count > 0;
    internal event Action<string>? FileRequested;
    internal event Action<string>? ToolRequested;
    internal event Action? OpenRequested;
    internal event Action? OpenFolderRequested;
    internal event Action<string>? OpenInTerminalRequested;
    internal event Action<string>? AddToChatRequested;
    internal event Action<UserFeedback>? FeedbackRequested;
    internal event Action<string?, string, string, bool>? PathRenamed;
    internal event Action<string?, string, bool>? PathDeleted;
    internal event Action? DocumentsEmptied;
    internal event Action<string, int, int>? DocumentActivated;
    internal event Action<string, int, int>? DocumentCursorMoved;

    internal WorkspaceView(Window owner, InspectorPanel inspector, Action<string> log, Func<BrowserHistoryStore> browserHistory)
    {
        _owner = owner;
        _log = log;
        _browserHistory = browserHistory;
        _inspector = inspector;
        _inspector.SelectToolForCheck = ClickToolForCheck;
        ClipToBounds = true;
        _body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,0,0"), ClipToBounds = true };
        _body.Children.Add(_content);
        _splitter = new GridSplitter { Width = 4, ResizeDirection = GridResizeDirection.Columns,
            HorizontalAlignment = HorizontalAlignment.Stretch, IsVisible = false,
            Classes = { "workspace-splitter" } };
        Grid.SetColumn(_splitter, 1);
        _body.Children.Add(_splitter);
        Grid.SetColumn(_treeHost, 2);
        _body.Children.Add(_treeHost);
        _treeHost.Bind(BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceAlt"));
        _treeHost.Bind(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
        Children.Add(_body);
        _body.ColumnDefinitions[2].PropertyChanged += (_, args) =>
        {
            if (args.Property == ColumnDefinition.WidthProperty && !_sizing && !_drawer && _state is not null)
                _state.TreeWidth = Math.Clamp(_body.ColumnDefinitions[2].Width.Value, 180, 360);
        };
        SizeChanged += (_, _) => ApplyTreeLayout();
        _tabGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*"),
            Margin = new Thickness(12, 0, 0, 0), Height = 32, ClipToBounds = true };
        _tabGrid.Children.Add(_tabRows);
        _overflow = new Button { Name = "WorkspaceTabOverflow", Content = HubActionIcon.More(),
            Classes = { "titlebar" }, Margin = default, IsVisible = false, Flyout = _overflowMenu };
        _overflow.Bind(ToolTip.TipProperty, new DynamicResourceExtension("WorkspaceMoreTabs"));
        Grid.SetColumn(_overflow, 1);
        _tabGrid.Children.Add(_overflow);
        var plus = new Button { Name = "WorkspaceAddTab", Content = HubActionIcon.Create("Hub.Icon.Plus"),
            Classes = { "titlebar" }, Margin = new Thickness(AddTabGap, 0, 0, 0) };
        plus.Bind(ToolTip.TipProperty, new DynamicResourceExtension("WorkspaceAddTab"));
        var menu = new MenuFlyout();
        foreach (var (key, caption) in new[] { ("repo", "InspectorTabChanges"), ("plan", "InspectorTabPlan"), ("browser", "WorkspaceBrowserNew"), ("files", "WorkspaceFiles") })
        {
            var item = new MenuItem { Tag = key };
            item.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(caption));
            item.Click += (_, _) => { if (key == "files") ShowFiles(); else OpenTool(key); };
            if (key is "repo" or "plan") _assistantToolMenuItems.Add(item);
            menu.Items.Add(item);
        }
        plus.Flyout = menu;
        Grid.SetColumn(plus, 2);
        _tabGrid.Children.Add(plus);
        _folder = new Button { Name = "WorkspaceFilesToggle", Content = HubActionIcon.Create("Hub.Icon.Folder"),
            Classes = { "viewer-action" }, Width = 28, Height = 28, Padding = default,
            Margin = new Thickness(4, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center };
        _folder.Click += (_, _) => { if (_state?.TreeVisible == true) HideFiles(); else ShowFiles(); };
        inspector.SetExplorerToggle(_folder);
        _tabGrid.SizeChanged += (_, _) => LayoutTabs();
        TabStrip = _tabGrid;
        _empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Spacing = 8, MaxWidth = 240 };
        foreach (var (key, caption, icon) in new[] { ("repo", "InspectorTabChanges", "Hub.Icon.Changes"),
                     ("plan", "InspectorTabPlan", "Hub.Icon.Plan"), ("files", "WorkspaceFiles", "Hub.Icon.Folder") })
        {
            var button = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Classes = { "workspace-entry" } };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            row.Children.Add(HubActionIcon.Create(icon));
            var label = new TextBlock();
            label.Bind(TextBlock.TextProperty, new DynamicResourceExtension(caption));
            row.Children.Add(label);
            button.Content = row;
            button.Click += (_, _) => { if (key == "files") ShowFiles(); else OpenTool(key); };
            _empty.Children.Add(button);
        }
    }

    internal void SetContext(string? root, Func<WorkspaceToolScope> scopeFor)
    {
        var key = WorkspacePaths.CanonicalRoot(root) ?? "";
        if (_state is not null && WorkspaceExplorer.WorkspacePathComparer.Equals(key, _key))
        {
            _state.ScopeFor = scopeFor;
            _state.Tree.RefreshScope();
            return;
        }
        _state?.Tree.SetActive(false);
        _content.Content = null;
        _treeHost.Content = null;
        _key = key;
        if (!_states.TryGetValue(key, out var state))
            state = CreateState(key, root, scopeFor);
        state.ScopeFor = scopeFor;
        _state = state;
        _treeHost.Content = state.Tree;
        Render();
    }

    private State CreateState(string key, string? root, Func<WorkspaceToolScope> scopeFor)
    {
        State? created = null;
        var tree = new WorkspaceExplorer(
            root,
            () => created!.ScopeFor(),
            () => _owner,
            () => _assistantMode,
            (path, isDirectory) => created is not null && HasDirtyDocumentsUnder(created, path, isDirectory));
        created = new State(root, tree) { ScopeFor = scopeFor };
        tree.CloseRequested += HideFiles;
        tree.FileRequested += path => FileRequested?.Invoke(path);
        tree.OpenFolderRequested += () => OpenFolderRequested?.Invoke();
        tree.OpenInTerminalRequested += dir => OpenInTerminalRequested?.Invoke(dir);
        tree.AddToChatRequested += path => AddToChatRequested?.Invoke(path);
        tree.FeedbackRequested += feedback => FeedbackRequested?.Invoke(feedback);
        tree.PathRenamed += (oldPath, newPath, isDirectory) => HandlePathRenamed(created, oldPath, newPath, isDirectory);
        tree.PathDeleted += (path, isDirectory) => HandlePathDeleted(created, path, isDirectory);
        _states[key] = created;
        return created;
    }

    private static bool HasDirtyDocumentsUnder(State state, string path, bool isDirectory)
        => state.Documents.Any(document => WorkspaceExplorer.IsPathAffected(document.Path, path, isDirectory) && document.Dirty());

    private void HandlePathRenamed(State state, string oldPath, string newPath, bool isDirectory)
    {
        var tabsChanged = false;
        foreach (var document in state.Documents)
        {
            if (WorkspaceExplorer.TryRemapPath(document.Path, oldPath, newPath, isDirectory) is not { } mapped) continue;
            document.Path = mapped;
            document.Title = Path.GetFileName(mapped);
            if (document.Content is CodeEditorView editor) editor.UpdatePath(mapped);
            tabsChanged = true;
        }
        if (state.Selected is { } selected && WorkspaceExplorer.TryRemapPath(selected, oldPath, newPath, isDirectory) is { } mappedSelected)
            state.Selected = mappedSelected;
        for (var i = 0; i < state.RecentFiles.Count; i++)
        {
            if (WorkspaceExplorer.TryRemapPath(state.RecentFiles[i], oldPath, newPath, isDirectory) is { } mappedRecent)
                state.RecentFiles[i] = mappedRecent;
        }
        if (tabsChanged)
        {
            if (ReferenceEquals(_tabsState, state)) _tabsState = null;
            if (ReferenceEquals(state, _state)) Render();
        }
        PathRenamed?.Invoke(state.Root, oldPath, newPath, isDirectory);
    }

    private void HandlePathDeleted(State state, string path, bool isDirectory)
    {
        var affectedIndices = new List<int>();
        for (var i = 0; i < state.Documents.Count; i++)
        {
            if (WorkspaceExplorer.IsPathAffected(state.Documents[i].Path, path, isDirectory)) affectedIndices.Add(i);
        }
        var selectedAffected = state.Selected is { } selected && WorkspaceExplorer.IsPathAffected(selected, path, isDirectory);
        var firstIndex = affectedIndices.Count > 0 ? affectedIndices[0] : 0;
        for (var i = affectedIndices.Count - 1; i >= 0; i--)
        {
            var document = state.Documents[affectedIndices[i]];
            state.Documents.RemoveAt(affectedIndices[i]);
            UnsubscribeDocument(document);
        }
        state.RecentFiles.RemoveAll(recent => WorkspaceExplorer.IsPathAffected(recent, path, isDirectory));
        if (selectedAffected) ChooseRemaining(state, firstIndex);
        if (affectedIndices.Count > 0 && ReferenceEquals(state, _state))
        {
            Render();
            if (!_assistantMode && state.Documents.Count == 0) DocumentsEmptied?.Invoke();
        }
        PathDeleted?.Invoke(state.Root, path, isDirectory);
    }

    private WorkspaceBrowserView AddBrowser(State state)
    {
        var host = new WorkspaceBrowserHost(
            _browserHistory,
            current => state.Browsers
                .Where(other => !ReferenceEquals(other, current) && (other.CurrentUri ?? other.RequestedUri) is not null)
                .Select(other => new BrowserOpenTabCandidate(
                    other.TabId, (other.CurrentUri ?? other.RequestedUri)!.AbsoluteUri, other.PageTitle ?? other.TabTitle, other.Favicon))
                .ToArray(),
            tabId =>
            {
                if (state.Browsers.Find(item => string.Equals(item.TabId, tabId, StringComparison.Ordinal)) is { } target)
                    SelectBrowser(state, target);
            });
        var browser = new WorkspaceBrowserView(_log, host);
        state.Browsers.Add(browser);
        browser.StateChanged += b => { PublishBrowserSnapshot(state); SyncBrowserTab(b); };
        browser.Released += () => _body.Children.Remove(browser);
        // Keep every workspace browser attached: removing a hidden native control destroys its history.
        _body.Children.Insert(1, browser);
        PublishBrowserSnapshot(state);
        return browser;
    }

    internal void OpenTool(string tab)
    {
        if (_state is null) return;
        if (tab == "browser")
        {
            var browser = AddBrowser(_state);
            SelectBrowser(_state, browser);
            return;
        }
        tab = tab == "plan" ? tab : "repo";
        _state.Tools.Add(tab);
        _state.Selected = tab;
        Render();
        ToolRequested?.Invoke(tab);
        OpenRequested?.Invoke();
    }

    private void SelectBrowser(State state, WorkspaceBrowserView browser)
    {
        if (!ReferenceEquals(state, _state) || !state.Browsers.Contains(browser)) return;
        state.Selected = browser.TabId;
        PublishBrowserSnapshot(state);
        Render();
        OpenRequested?.Invoke();
    }

    internal void ShowFiles()
    {
        if (_state is null) return;
        _state.TreeVisible = true;
        _state.ManuallyHidden = false;
        ApplyTreeLayout();
        OpenRequested?.Invoke();
        Dispatcher.UIThread.Post(() => _state?.Tree.FocusFilter());
    }

    internal void HideFiles()
    {
        if (_state is null) return;
        _state.TreeVisible = false;
        _state.ManuallyHidden = true;
        ApplyTreeLayout();
    }

    internal void OpenDocument(string path, string title, Control content, Func<bool>? dirty = null)
    {
        if (_state is null) return;
        var existing = _state.Documents.Find(document => WorkspaceExplorer.WorkspacePathComparer.Equals(document.Path, path));
        if (existing is null)
        {
            existing = new Document(path, title, content, dirty ?? (() => false));
            _state.Documents.Add(existing);
            if (content is CodeEditorView editor)
            {
                var ownerState = _state;
                editor.EditorFontSize = _editorFontSize;
                editor.ZoomRequested += SetEditorFontSize;
                editor.StateChanged += RenderTabs;
                editor.CaretPositionChanged += OnEditorCaretPositionChanged;
                editor.CanRevealInExplorerView = target => WorkspaceExplorer.IsUnderRoot(ownerState.Root, target);
                editor.RevealInExplorerView = target => RevealFileInExplorerView(ownerState, target);
            }
        }
        _state.Selected = existing.Path;
        RecordRecent(_state, existing.Path);
        if (!_state.ManuallyHidden && Bounds.Width >= 640) _state.TreeVisible = true;
        _state.Tree.Reveal(path);
        Render();
        if (_drawer && _state.TreeVisible)
        {
            // Choosing a file dismisses a temporary narrow drawer, not the user's persistent close preference.
            _state.TreeVisible = false;
            ApplyTreeLayout();
        }
        OpenRequested?.Invoke();
        var position = (existing.Content as CodeEditorView)?.CurrentPosition ?? (1, 1);
        DocumentActivated?.Invoke(existing.Path, position.Line, position.Column);
    }

    private void OnEditorCaretPositionChanged(string path, int line, int column)
    {
        if (_state is null || !WorkspaceExplorer.WorkspacePathComparer.Equals(_state.Selected, path))
            return;
        DocumentCursorMoved?.Invoke(path, line, column);
    }

    private void SetEditorFontSize(double size)
    {
        if (_editorFontSize == size) return;
        _editorFontSize = size;
        foreach (var document in _states.Values.SelectMany(state => state.Documents))
            if (document.Content is CodeEditorView editor) editor.EditorFontSize = size;
    }

    private void RevealFileInExplorerView(State state, string path)
    {
        if (!ReferenceEquals(state, _state) || !WorkspaceExplorer.IsUnderRoot(state.Root, path)) return;
        state.TreeVisible = true;
        state.ManuallyHidden = false;
        state.Tree.Reveal(path, clearFilter: true, scrollIntoView: true, focusRow: true);
        ApplyTreeLayout();
        OpenRequested?.Invoke();
    }

    private void UnsubscribeDocument(Document document)
    {
        if (document.Content is not CodeEditorView editor) return;
        editor.ZoomRequested -= SetEditorFontSize;
        editor.StateChanged -= RenderTabs;
        editor.CaretPositionChanged -= OnEditorCaretPositionChanged;
        editor.CanRevealInExplorerView = null;
        editor.RevealInExplorerView = null;
    }

    internal bool SelectExisting(string path)
    {
        if (_state?.Documents.Find(document => WorkspaceExplorer.WorkspacePathComparer.Equals(document.Path, path)) is not { } document) return false;
        _state.Selected = document.Path;
        RecordRecent(_state, document.Path);
        _state.Tree.Reveal(document.Path);
        Render();
        OpenRequested?.Invoke();
        var position = (document.Content as CodeEditorView)?.CurrentPosition ?? (1, 1);
        DocumentActivated?.Invoke(document.Path, position.Line, position.Column);
        return true;
    }

    internal string? SelectedDocumentPath
        => _state?.Selected is { Length: > 0 } selected
           && _state.Documents.Find(document => WorkspaceExplorer.WorkspacePathComparer.Equals(document.Path, selected)) is { } document
            ? document.Path
            : null;

    internal bool HasOpenDocument(string? root, string path)
    {
        var key = WorkspacePaths.CanonicalRoot(root) ?? "";
        return _states.TryGetValue(key, out var state)
               && state.Documents.Any(document => WorkspaceExplorer.WorkspacePathComparer.Equals(document.Path, path));
    }

    internal (int Line, int Column)? GetDocumentPosition(string path)
        => _state?.Documents.Find(document => WorkspaceExplorer.WorkspacePathComparer.Equals(document.Path, path))?.Content
            is CodeEditorView editor
            ? editor.CurrentPosition
            : null;

    internal IReadOnlyList<string> GetRecentFilePaths(string root)
    {
        var key = Path.GetFullPath(Path.TrimEndingDirectorySeparator(root));
        if (!_states.TryGetValue(key, out var state)) return [];
        var result = new List<string>(state.RecentFiles.Count + state.Documents.Count);
        foreach (var path in state.RecentFiles)
        {
            if (!result.Contains(path, WorkspaceExplorer.WorkspacePathComparer)) result.Add(path);
        }
        foreach (var doc in state.Documents)
        {
            if (!result.Contains(doc.Path, WorkspaceExplorer.WorkspacePathComparer)) result.Add(doc.Path);
        }
        return result;
    }

    internal void RecordRecentFile(string root, string path)
    {
        var key = Path.GetFullPath(Path.TrimEndingDirectorySeparator(root));
        if (_states.TryGetValue(key, out var state)) RecordRecent(state, path);
    }

    internal Task<IReadOnlyList<WorkspaceDirectoryEntry>>? TryGetCatalogFilesAsync(string root, CancellationToken cancellationToken)
    {
        var key = Path.GetFullPath(Path.TrimEndingDirectorySeparator(root));
        if (_states.TryGetValue(key, out var state))
            return state.Tree.GetFilesSnapshotAsync(cancellationToken);
        return null;
    }

    private static void RecordRecent(State state, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        state.RecentFiles.RemoveAll(existing => WorkspaceExplorer.WorkspacePathComparer.Equals(existing, path));
        state.RecentFiles.Insert(0, path);
        if (state.RecentFiles.Count > 30) state.RecentFiles.RemoveRange(30, state.RecentFiles.Count - 30);
    }

    internal void GoToPosition(
        string path,
        int? line,
        int? column,
        bool suppressNavigationEvent = false,
        bool deferBringIntoView = false)
    {
        if (_state?.Documents.Find(document => WorkspaceExplorer.WorkspacePathComparer.Equals(document.Path, path))?.Content
            is CodeEditorView editor)
            editor.GoToPosition(line, column, suppressNavigationEvent, deferBringIntoView);
    }

    internal void SetAssistantMode(bool assistantMode)
    {
        if (_assistantMode == assistantMode) return;
        _assistantMode = assistantMode;
        foreach (var item in _assistantToolMenuItems) item.IsVisible = assistantMode;
        if (_state is not null)
        {
            if (!assistantMode && _state.Selected is "plan" or "repo")
                _state.Selected = _state.Documents.FirstOrDefault()?.Path ?? _state.Browsers.FirstOrDefault()?.TabId;
            else if (assistantMode && _state.Selected is null)
                ChooseRemaining(_state);
            Render();
        }
    }

    internal bool CancelActiveInlineEditIfOpen()
        => _state?.Tree.CancelInlineEdit(restoreFocus: true) == true;

    internal bool CloseActiveSearchIfOpen()
        => _state?.Documents.Find(document => document.Path == _state.Selected)?.Content is CodeEditorView editor
           && editor.CloseSearchIfOpen();

    private void Render()
    {
        if (_state is null) return;
        _content.Content = null;
        if (_assistantMode && _state.Selected is "plan" or "repo")
        {
            _inspector.SelectTab(_state.Selected);
            _content.Content = _inspector;
        }
        else if (_state.Browsers.Any(browser => browser.TabId == _state.Selected)) _content.Content = null;
        else _content.Content = _state.Documents.Find(document => document.Path == _state.Selected)?.Content ?? _empty;
        RenderTabs();
        ApplyTreeLayout();
        SyncChangesVisibility();
    }

    private bool _paneShown;
    private State? _visibleChanges;

    internal void SetPaneShown(bool shown)
    {
        var becameShown = shown && !_paneShown;
        _paneShown = shown;
        SyncChangesVisibility();
        // Re-run tab layout once the newly revealed title-bar slot has been arranged.
        if (becameShown) Dispatcher.UIThread.Post(LayoutTabs, DispatcherPriority.Loaded);
    }

    private void SyncChangesVisibility()
    {
        // A workspace switch can replace one visible Changes list with another without hiding the pane.
        var showing = _paneShown && _state?.Selected == "repo" ? _state : null;
        if (ReferenceEquals(showing, _visibleChanges)) return;
        _visibleChanges = showing;
        if (showing is not null) _inspector.RefreshChanges();
    }

    private void RenderTabs()
    {
        if (_state is null) return;
        var state = _state;
        var ids = TabIds(state);
        // Update existing tab plates in place when the roster is unchanged so clicking a tab keeps
        // its live visual and :pointerover state instead of briefly hiding and re-fading the close overlay.
        if (ReferenceEquals(_tabsState, state) && _tabs.Count == ids.Length
            && _tabs.Select(tab => tab.Id).SequenceEqual(ids))
        {
            for (var i = 0; i < _tabs.Count; i++)
            {
                var tab = _tabs[i];
                var dirty = state.Documents.Find(document => document.Path == tab.Id)?.Dirty() == true;
                var rightPad = dirty ? TabPadRightDirty : TabPadRight;
                tab.Plate.Classes.Set("selected", state.Selected == tab.Id);
                tab.Plate.Classes.Set("dirty", dirty);
                tab.Select.Padding = new Thickness(TabPadLeft, 0, rightPad, 0);
                tab.ExtraWidth = TabPadLeft + tab.IconSlot + rightPad + 2;
            }
            LayoutTabs();
            foreach (var browser in state.Browsers) SyncBrowserTab(browser);
            return;
        }
        _tabsState = state;
        _tabRows.Children.Clear();
        _tabs.Clear();
        if (_assistantMode)
        {
            foreach (var tool in new[] { "plan", "repo" })
            {
                if (!state.Tools.Contains(tool)) continue;
                AddTab(tool, null, tool == "plan" ? "InspectorTabPlan" : "InspectorTabChanges", () => OpenTool(tool),
                    () => _ = CloseTabsAsync(state, tool));
            }
        }
        foreach (var browser in state.Browsers)
            AddTab(browser.TabId, null, "WorkspaceBrowserNewTab", () => SelectBrowser(state, browser),
                () => _ = CloseTabsAsync(state, browser.TabId), browser: browser);
        foreach (var document in state.Documents)
            AddTab(document.Path, Path.GetFileName(document.Title), null,
                () => SelectExisting(document.Path), () => _ = CloseTabsAsync(state, document.Path), document.Dirty(), document.Content as CodeEditorView);
        LayoutTabs();
        foreach (var browser in state.Browsers) SyncBrowserTab(browser);
    }

    private void SyncBrowserTab(WorkspaceBrowserView browser)
    {
        if (_state?.Browsers.Contains(browser) != true || _tabs.Find(tab => tab.Id == browser.TabId) is not { } tab) return;
        var fallback = browser.TabTitle is null ? "WorkspaceBrowserNewTab" : "WorkspaceBrowser";
        if (browser.PageTitle is { } caption)
        {
            tab.Label.Text = caption;
            tab.Entry.Header = caption;
        }
        else
        {
            tab.Label.Bind(TextBlock.TextProperty, new DynamicResourceExtension(fallback));
            tab.Entry.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(fallback));
        }
        tab.Icon?.Apply(browser);
        if (tab.Entry.Icon is BrowserTabIcon menuIcon) menuIcon.Apply(browser);
        foreach (var control in new Control[] { tab.Select, tab.Entry })
        {
            if (browser.TabTitle is { } title) ToolTip.SetTip(control, title);
            else control.Bind(ToolTip.TipProperty, new DynamicResourceExtension(fallback));
        }
    }

    private void AddTab(string id, string? caption, string? resource, Action select, Action close, bool dirty = false,
        CodeEditorView? editor = null, WorkspaceBrowserView? browser = null)
    {
        var row = new Grid { VerticalAlignment = VerticalAlignment.Stretch };
        var plate = new Border { Child = row, Classes = { "workspace-tab" }, Height = TabHeight,
            CornerRadius = new CornerRadius(TabRadius), VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
        plate.Classes.Set("selected", _state?.Selected == id);
        plate.Classes.Set("dirty", dirty);
        var label = new TextBlock { Text = caption, FontSize = 12, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Classes = { "workspace-tab-label" } };
        if (resource is not null) label.Bind(TextBlock.TextProperty, new DynamicResourceExtension(resource));
        BrowserTabIcon? icon = null;
        Control leadingIcon;
        double iconSlot;
        if (browser is not null)
        {
            icon = new BrowserTabIcon { HorizontalAlignment = HorizontalAlignment.Left };
            leadingIcon = icon;
            iconSlot = BrowserIconSlotWidth;
        }
        else if (id is "plan" or "repo")
        {
            var toolIcon = HubActionIcon.Create(id == "plan" ? "Hub.Icon.Plan" : "Hub.Icon.Changes");
            toolIcon.Width = toolIcon.Height = 13;
            toolIcon.StrokeThickness = 1.25;
            toolIcon.HorizontalAlignment = HorizontalAlignment.Left;
            toolIcon.VerticalAlignment = VerticalAlignment.Center;
            toolIcon.ClearValue(Avalonia.Controls.Shapes.Shape.StrokeProperty);
            toolIcon.Classes.Add("workspace-tab-icon");
            leadingIcon = toolIcon;
            iconSlot = ToolIconSlotWidth;
        }
        else
        {
            var fileIcon = WorkspaceExplorer.FileTypeIcon(caption ?? id);
            fileIcon.HorizontalAlignment = HorizontalAlignment.Left;
            fileIcon.Classes.Add("workspace-tab-file-icon");
            leadingIcon = fileIcon;
            iconSlot = FileIconSlotWidth;
        }
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions($"{iconSlot},*"),
            Children = { leadingIcon, label }, ClipToBounds = true };
        Grid.SetColumn(label, 1);
        var rightPad = dirty ? TabPadRightDirty : TabPadRight;
        var button = new Button { Content = titleRow, Height = TabHeight,
            Classes = { "workspace-tab-select" }, Padding = new Thickness(TabPadLeft, 0, rightPad, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch, ClipToBounds = true };
        if (resource is null) ToolTip.SetTip(button, id);
        var state = _state!;
        ContextMenu TabMenu() => CreateTabMenu(state, id, editor);
        plate.ContextMenu = TabMenu();
        plate.Name = browser is not null ? "WorkspaceBrowserTab" : editor is not null ? "WorkspaceDocumentTab" : id == "plan" ? "WorkspacePlanTab" : "WorkspaceChangesTab";
        plate.Tag = id;
        button.Click += (_, _) => select();
        row.Children.Add(button);
        // Overlay fade + close action on the right so hovering never shifts the tab's width.
        var fade = new Border
        {
            Width = TabFadeWidth,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(0, TabRadius, TabRadius, 0),
            IsHitTestVisible = false,
            Classes = { "workspace-tab-fade" },
        };
        row.Children.Add(fade);
        var closeGlyph = HubActionIcon.Close(9, 1.25);
        closeGlyph.Classes.Add("workspace-tab-close-glyph");
        if (closeGlyph is Panel closePanel && closePanel.Children.FirstOrDefault() is Avalonia.Controls.Shapes.Path closePath)
        {
            closePath.ClearValue(Avalonia.Controls.Shapes.Shape.StrokeProperty);
            closePath.Classes.Add("workspace-tab-close-path");
        }
        Control closeContent = closeGlyph;
        if (resource is null)
        {
            var dot = HubActionIcon.Unsaved();
            dot.Classes.Add("workspace-tab-dirty-dot");
            closeContent = new Grid { Width = 9, Height = 9, Children = { closeGlyph, dot } };
        }
        var x = new Button { Content = closeContent, Width = 20, Height = 20,
            Name = resource is null ? "WorkspaceCloseDocumentTab" : "WorkspaceClose" + (browser is not null ? "Browser" : id == "plan" ? "Plan" : "Changes") + "Tab",
            Classes = { "workspace-tab-close" }, Padding = new Thickness(0), Margin = new Thickness(0, 0, 2, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        x.Bind(ToolTip.TipProperty, new DynamicResourceExtension("WorkspaceCloseTab"));
        x.Click += (_, _) => close();
        row.Children.Add(x);
        _tabRows.Children.Add(plate);
        var entry = new MenuItem { Tag = id };
        if (resource is not null) entry.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(resource));
        else { entry.Header = caption; ToolTip.SetTip(entry, id); }
        entry.ContextMenu = TabMenu();
        entry.Click += (_, _) => select();
        var extraWidth = TabPadLeft + iconSlot + rightPad + 2;
        _tabs.Add(new Tab(id, plate, label, entry, button, icon, iconSlot, extraWidth));
        if (browser is not null)
        {
            entry.Icon = new BrowserTabIcon();
            button.PointerEntered += (_, _) => _ = browser.RefreshMetadataAsync();
            entry.PointerEntered += (_, _) => _ = browser.RefreshMetadataAsync();
        }
        label.PropertyChanged += (_, args) =>
        {
            if (browser is null && args.Property == TextBlock.TextProperty) Dispatcher.UIThread.Post(LayoutTabs);
        };
    }

    private void LayoutTabs()
    {
        // Measure captions independently of hidden plates. Resizing or changing language must be able to
        // restore a hidden tab without first showing every tab and causing an endless layout invalidation.
        var widths = _tabs.Select(tab =>
        {
            if (tab.Icon is not null) return BrowserTabWidth;
            tab.Label.Measure(new Size(double.PositiveInfinity, TabHeight));
            return Math.Min(MaxTabWidth, Math.Ceiling(tab.Label.DesiredSize.Width) + tab.ExtraWidth);
        }).ToArray();
        var available = Math.Max(0, _tabGrid.Bounds.Width - 28 - AddTabGap);
        var total = widths.Sum() + Math.Max(0, _tabs.Count - 1) * _tabRows.Spacing;
        var overflow = total > available;
        var remaining = Math.Max(0, available - (overflow ? 28 : 0));
        var visible = new HashSet<int>();
        var selected = _tabs.FindIndex(tab => tab.Id == _state?.Selected);
        if (selected >= 0 && remaining >= (_tabs[selected].Icon is not null ? BrowserTabWidth : 32))
        {
            visible.Add(selected);
            if (_tabs[selected].Icon is null) widths[selected] = Math.Min(widths[selected], remaining);
            remaining -= widths[selected] + _tabRows.Spacing;
        }
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (i == selected || widths[i] > remaining) continue;
            visible.Add(i);
            remaining -= widths[i] + _tabRows.Spacing;
        }
        _overflowMenu.Items.Clear();
        for (var i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            tab.Plate.IsVisible = visible.Contains(i);
            tab.Plate.Width = widths[i];
            if (!tab.Plate.IsVisible) _overflowMenu.Items.Add(tab.Entry);
        }
        _overflow.IsVisible = _overflowMenu.Items.Count > 0;
    }

    private string[] TabIds(State state)
        => (_assistantMode ? new[] { "plan", "repo" }.Where(state.Tools.Contains) : [])
            .Concat(state.Browsers.Select(browser => browser.TabId))
            .Concat(state.Documents.Select(document => document.Path)).ToArray();

    private ContextMenu CreateTabMenu(State state, string id, CodeEditorView? editor)
    {
        var menu = new ContextMenu();
        if (editor is not null) editor.AddFileReveal(menu);
        else if (id == "plan")
        {
            string? PlanPathFor() => _inspector.PlanFilePathFor?.Invoke();
            FileRevealMenu.Add(menu, _owner, PlanPathFor);
            FileRevealMenu.AddCopyPath(menu, _owner, PlanPathFor, relative: false,
                report: feedback => FeedbackRequested?.Invoke(feedback));
        }
        if (state.Documents.Any(document => document.Path == id))
        {
            var revealInExplorerView = new MenuItem { Tag = "revealInExplorerView" };
            revealInExplorerView.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension("WorkspaceRevealInExplorerView"));
            revealInExplorerView.Click += (_, _) => RevealFileInExplorerView(state, id);
            menu.Opened += (_, _) => revealInExplorerView.IsEnabled = ReferenceEquals(state, _state)
                && WorkspaceExplorer.IsUnderRoot(state.Root, id);
            menu.Items.Add(revealInExplorerView);
            FileRevealMenu.AddCopyPath(menu, _owner, () => id, relative: false,
                report: feedback => FeedbackRequested?.Invoke(feedback));
            FileRevealMenu.AddCopyPath(menu, _owner, () => FileRevealMenu.RelativePathFor(state.Root, id), relative: true,
                report: feedback => FeedbackRequested?.Invoke(feedback));
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        foreach (var (scope, tag, caption) in new[]
                 {
                     (TabCloseScope.Single, "close", "WorkspaceCloseTab"),
                     (TabCloseScope.All, "closeAll", "WorkspaceCloseAllTabs"),
                     (TabCloseScope.Others, "closeOthers", "WorkspaceCloseOtherTabs"),
                     (TabCloseScope.Right, "closeRight", "WorkspaceCloseTabsToRight"),
                 })
        {
            var item = new MenuItem { Tag = tag };
            item.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(caption));
            item.Click += (_, _) => _ = CloseTabsAsync(state, id, scope);
            menu.Items.Add(item);
            menu.Opened += (_, _) => item.IsEnabled = !_closingTabs && ReferenceEquals(state, _state)
                && CloseTargets(state, id, scope).Length > 0;
        }
        return menu;
    }

    private string[] CloseTargets(State state, string id, TabCloseScope scope)
    {
        var ids = TabIds(state);
        var index = Array.IndexOf(ids, id);
        if (index < 0) return [];
        return scope switch
        {
            TabCloseScope.All => ids,
            TabCloseScope.Others => ids.Where(target => target != id).ToArray(),
            TabCloseScope.Right => ids.Skip(index + 1).ToArray(),
            _ => [id],
        };
    }

    private async Task CloseTabsAsync(State state, string id, TabCloseScope scope = TabCloseScope.Single, bool discard = false)
    {
        if (_closingTabs || !ReferenceEquals(state, _state)) return;
        // Snapshot both the workspace and document instances before the first confirmation can yield.
        var targets = CloseTargets(state, id, scope)
            .Select(target => (Id: target, Document: state.Documents.Find(document => document.Path == target))).ToArray();
        _closingTabs = true;
        try
        {
            foreach (var target in targets)
            {
                if (target.Document is { } document)
                {
                    if (!state.Documents.Contains(document)) continue;
                    if (!await CloseDocumentAsync(state, document, discard)) break;
                }
                else
                {
                    if (state.Browsers.Find(browser => browser.TabId == target.Id) is { } browser)
                    {
                        var index = state.Browsers.IndexOf(browser);
                        browser.Dispose();
                        state.Browsers.Remove(browser);
                        if (state.Selected == target.Id && state.Browsers.Count > 0)
                            state.Selected = state.Browsers[Math.Min(index, state.Browsers.Count - 1)].TabId;
                        PublishBrowserSnapshot(state);
                    }
                    state.Tools.Remove(target.Id);
                    if (state.Selected == target.Id) ChooseRemaining(state);
                }
                if (ReferenceEquals(state, _state)) Render();
            }
        }
        finally { _closingTabs = false; }
    }

    private void ChooseRemaining(State state, int documentIndex = 0)
    {
        state.Selected = state.Documents.Count > 0
            ? state.Documents[Math.Clamp(documentIndex, 0, state.Documents.Count - 1)].Path
            : _assistantMode && state.Tools.Contains("repo") ? "repo"
            : _assistantMode && state.Tools.Contains("plan") ? "plan"
            : state.Browsers.FirstOrDefault()?.TabId;
    }

    private async Task<bool> CloseDocumentAsync(State state, Document document, bool discard)
    {
        if (document.Dirty() && !discard)
        {
            var answer = await HubDialog.ShowAsync(_owner, HubStrings.Get("CodeUnsavedTitle"),
                document.Path + "\n\n" + HubStrings.Get("CodeUnsavedClose"), HubDialogButtons.SaveDiscardCancel);
            if (answer == HubDialogResult.Cancel) return false;
            if (answer == HubDialogResult.Save && (document.Content is not CodeEditorView editor || !editor.Save()))
            {
                if (ReferenceEquals(state, _state)) { state.Selected = document.Path; Render(); }
                return false;
            }
        }
        var index = state.Documents.IndexOf(document);
        if (index < 0) return true;
        state.Documents.RemoveAt(index);
        UnsubscribeDocument(document);
        if (state.Selected == document.Path) ChooseRemaining(state, index);
        if (!_assistantMode && state.Documents.Count == 0 && ReferenceEquals(state, _state))
            DocumentsEmptied?.Invoke();
        return true;
    }

    internal void CloseSelected(bool discard = false)
    {
        if (_state is { Selected: { } id } state && (state.Documents.Any(document => document.Path == id)
            || state.Browsers.Any(browser => browser.TabId == id)))
            _ = CloseTabsAsync(state, id, discard: discard);
    }

    private void ApplyTreeLayout()
    {
        if (_state is null) return;
        _sizing = true;
        try
        {
            _drawer = Bounds.Width < 640;
            var visible = _state.TreeVisible;
            _folder.Classes.Set("selected", visible);
            _folder.Bind(ToolTip.TipProperty, new DynamicResourceExtension(visible ? "WorkspaceCloseFiles" : "WorkspaceShowFiles"));
            _treeHost.IsVisible = visible;
            _state.Tree.SetActive(visible && IsEffectivelyVisible);
            _splitter.IsVisible = visible && !_drawer;
            Grid.SetColumn(_treeHost, _drawer ? 0 : 2);
            Grid.SetColumnSpan(_treeHost, _drawer ? 3 : 1);
            _treeHost.HorizontalAlignment = _drawer ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            _treeHost.Width = _drawer ? Math.Min(300, Math.Max(0, Bounds.Width)) : double.NaN;
            // In docked mode _splitter owns the 1px hairline; in drawer mode _treeHost draws it directly.
            _treeHost.BorderThickness = _drawer ? new Thickness(1, 0, 0, 0) : default;
            _body.ColumnDefinitions[1].Width = new GridLength(visible && !_drawer ? 4 : 0);
            _body.ColumnDefinitions[2].Width = new GridLength(visible && !_drawer ? _state.TreeWidth : 0);
            _content.IsEnabled = !visible || !_drawer;
            SyncBrowsers();
        }
        finally { _sizing = false; }
    }

    internal void ClickToolForCheck(string tool)
    {
        var index = tool == "plan" ? 0 : (_state?.Tools.Contains("plan") == true ? 1 : 0);
        if (_tabRows.Children.ElementAtOrDefault(index) is Border { Child: Grid row }
            && row.Children.FirstOrDefault() is Button button)
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }
    internal ContextMenu? TabMenuForCheck(string id) => _tabs.Find(tab => tab.Id == id)?.Plate.ContextMenu;
    internal void RefreshLayout() => ApplyTreeLayout();
    internal void SetExpanded(bool expanded) => _inspector.SetExpanded(expanded);

    internal bool HasDirtyBuffers => _states.Values.Any(state => state.Documents.Any(document => document.Dirty()));
    internal bool SaveAll()
    {
        foreach (var document in _states.Values.SelectMany(state => state.Documents).Where(document => document.Dirty()))
            if (document.Content is not CodeEditorView editor || !editor.Save()) return false;
        return true;
    }
    internal void DiscardAll()
    {
        foreach (var state in _states.Values)
            state.Documents.RemoveAll(document =>
            {
                if (!document.Dirty()) return false;
                UnsubscribeDocument(document);
                return true;
            });
        if (_state is not null && !_state.Documents.Any(document => document.Path == _state.Selected)
            && _state.Selected is not ("plan" or "repo") && !_state.Browsers.Any(browser => browser.TabId == _state.Selected)) ChooseRemaining(_state);
        Render();
    }
    internal WorkspaceBrowserView? BrowserForCheck => _state?.Browsers.Find(browser => browser.TabId == _state.Selected)
        ?? _state?.Browsers.FirstOrDefault();

    internal void SelectBrowserForCheck(string id)
    {
        if (_state?.Browsers.Find(browser => browser.TabId == id) is { } browser) SelectBrowser(_state, browser);
    }

    internal void SetBrowserObscured(bool obscured)
    {
        _browserObscured = obscured;
        SyncBrowsers();
    }

    private bool BrowserObscured => _browserObscured || (_drawer && _state?.TreeVisible == true);

    private void SyncBrowsers()
    {
        foreach (var state in _states.Values)
            foreach (var browser in state.Browsers)
                browser.SetActive(ReferenceEquals(state, _state) && state.Selected == browser.TabId, BrowserObscured);
    }

    internal Task BrowsersReady => Task.WhenAll(_body.Children.OfType<WorkspaceBrowserView>().Select(browser => browser.Ready));

    internal IDisposable PreserveBrowsersForReparenting()
        => new BrowserReparenting(_body.Children.OfType<WorkspaceBrowserView>().Select(browser => browser.BeginReparenting()).OfType<IDisposable>().ToArray());

    private sealed class BrowserReparenting(IDisposable[] scopes) : IDisposable
    {
        public void Dispose() { foreach (var scope in scopes.Reverse()) scope.Dispose(); }
    }

    public void Dispose()
    {
        foreach (var state in _states.Values)
        {
            foreach (var document in state.Documents) UnsubscribeDocument(document);
            foreach (var browser in state.Browsers) browser.Dispose();
            state.Tree.Dispose();
        }
        _browserSnapshots.Clear();
        _tabsState = null;
        _tabRows.Children.Clear();
        _tabs.Clear();
    }

    private void PublishBrowserSnapshot(State state)
    {
        var key = WorkspacePaths.CanonicalRoot(state.Root) ?? "";
        _browserSnapshots[key] = state.Browsers
            .Select(browser => (browser.TabId, browser.CurrentUri, state.Selected == browser.TabId))
            .ToArray();
    }

    internal Uri? PeekBrowserUrl(string? workspaceRoot, string? tabId)
    {
        var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
        if (!_browserSnapshots.TryGetValue(key, out var list) || list.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(tabId))
            return list.FirstOrDefault(item => string.Equals(item.TabId, tabId, StringComparison.Ordinal)).Url;
        var active = list.FirstOrDefault(item => item.Active);
        return active.TabId is not null ? active.Url : list[^1].Url;
    }

    private WorkspaceBrowserView? ResolveBrowserForState(State? state, string? tabId, out string? error)
    {
        error = null;
        if (state is null || state.Browsers.Count == 0)
        {
            error = "No embedded browser tab is open in this workspace. Call browser_open first.";
            return null;
        }
        if (!string.IsNullOrWhiteSpace(tabId))
        {
            var found = state.Browsers.Find(browser => string.Equals(browser.TabId, tabId, StringComparison.Ordinal));
            if (found is null) error = $"Browser tab '{tabId}' was not found in this workspace.";
            return found;
        }
        return state.Browsers.Find(browser => browser.TabId == state.Selected) ?? state.Browsers[^1];
    }

    internal Task<IReadOnlyList<BrowserTabSummary>> ListBrowsersAsync(string? workspaceRoot, CancellationToken cancellationToken)
        => RunOnUiAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
            if (!_states.TryGetValue(key, out var state) || state.Browsers.Count == 0)
                return Task.FromResult<IReadOnlyList<BrowserTabSummary>>([]);
            IReadOnlyList<BrowserTabSummary> tabs = state.Browsers
                .Select(browser => new BrowserTabSummary(
                    browser.TabId,
                    browser.CurrentUri?.AbsoluteUri,
                    browser.PageTitle ?? browser.TabTitle,
                    state.Selected == browser.TabId,
                    browser.Loading,
                    browser.RequestedUri?.AbsoluteUri,
                    browser.LastErrorDetail))
                .ToArray();
            return Task.FromResult(tabs);
        });

    internal Task<BrowserOpenResult> OpenBrowserForAssistantAsync(
        string? workspaceRoot,
        BrowserOpenRequest request,
        Func<WorkspaceToolScope> scopeFor,
        Action ensureAttached,
        CancellationToken cancellationToken)
        => RunOnUiAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
            if (!_states.TryGetValue(key, out var state))
                state = CreateState(key, workspaceRoot, scopeFor);
            else
                state.ScopeFor = scopeFor;

            WorkspaceBrowserView browser;
            if (!string.IsNullOrWhiteSpace(request.TabId))
            {
                var found = state.Browsers.Find(item => string.Equals(item.TabId, request.TabId, StringComparison.Ordinal));
                if (found is null)
                    return new BrowserOpenResult(false, null, null, null, $"Browser tab '{request.TabId}' was not found in this workspace.");
                browser = found;
            }
            else if (!request.NewTab && state.Browsers.Count > 0)
            {
                browser = state.Browsers.Find(item => item.TabId == state.Selected) ?? state.Browsers[^1];
            }
            else
            {
                browser = AddBrowser(state);
            }

            if (ReferenceEquals(state, _state))
            {
                state.Selected = browser.TabId;
                PublishBrowserSnapshot(state);
                Render();
                ensureAttached();
                // Wait for the inspector layout pass before attaching or navigating a native WebView;
                // initializing WKWebView while the pane is still hidden or at transitional bounds can
                // leave macOS CoreAnimation layers stuck in a half-resized state.
                if (!browser.IsNativeVisible || browser.Bounds.Width <= 1 || browser.Bounds.Height <= 1)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        ApplyTreeLayout();
                        LayoutTabs();
                    }, DispatcherPriority.Loaded);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            else
            {
                state.Selected = browser.TabId;
                PublishBrowserSnapshot(state);
                SyncBrowsers();
            }

            return await browser.NavigateAndWaitAsync(request.Target, request.Timeout, cancellationToken);
        });

    internal Task<BrowserReadResult> ReadBrowserForAssistantAsync(
        string? workspaceRoot,
        BrowserReadRequest request,
        CancellationToken cancellationToken)
        => RunOnUiAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
            _states.TryGetValue(key, out var state);
            var browser = ResolveBrowserForState(state, request.TabId, out var error);
            if (browser is null)
                return new BrowserReadResult(false, null, null, null, false, null, null, false, null, null, error);
            return await browser.ReadPageAsync(request, cancellationToken);
        });

    internal Task<BrowserActResult> ActBrowserForAssistantAsync(
        string? workspaceRoot,
        BrowserActRequest request,
        CancellationToken cancellationToken)
        => RunOnUiAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
            _states.TryGetValue(key, out var state);
            var browser = ResolveBrowserForState(state, request.TabId, out var error);
            if (browser is null)
                return new BrowserActResult(false, null, null, null, null, error);
            if (request.Action == "close")
            {
                var closedId = browser.TabId;
                var closedUrl = (browser.CurrentUri ?? browser.RequestedUri)?.AbsoluteUri;
                var closedTitle = browser.PageTitle ?? browser.TabTitle;
                var index = state!.Browsers.IndexOf(browser);
                browser.Dispose();
                state.Browsers.Remove(browser);
                if (state.Selected == closedId)
                {
                    if (state.Browsers.Count > 0)
                        state.Selected = state.Browsers[Math.Min(index, state.Browsers.Count - 1)].TabId;
                    else
                        ChooseRemaining(state);
                }
                PublishBrowserSnapshot(state);
                if (ReferenceEquals(state, _state)) Render();
                return new BrowserActResult(true, closedId, closedUrl, closedTitle, "Closed browser tab.", null);
            }
            return await browser.ExecuteActionAsync(request, cancellationToken);
        });

    internal Task<BrowserScreenshotResult> CaptureBrowserForAssistantAsync(
        string? workspaceRoot,
        BrowserScreenshotRequest request,
        CancellationToken cancellationToken)
        => RunOnUiAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
            _states.TryGetValue(key, out var state);
            var browser = ResolveBrowserForState(state, request.TabId, out var error);
            if (browser is null)
                return new BrowserScreenshotResult(false, null, null, null, null, error);
            if (!ReferenceEquals(state, _state))
                return new BrowserScreenshotResult(false, browser.TabId, null, null, null,
                    "The browser tab is not in the visible workspace. Open its workspace before taking a screenshot.");
            if (BrowserObscured)
                return new BrowserScreenshotResult(false, browser.TabId, null, null, null,
                    "The embedded browser is covered. Close the overlay or file drawer before taking a screenshot.");
            if (!browser.IsNativeVisible) SelectBrowser(state!, browser);
            return await browser.CaptureScreenshotAsync(request.Timeout, cancellationToken);
        });

    private static Task<T> RunOnUiAsync<T>(Func<Task<T>> action)
        => Dispatcher.UIThread.CheckAccess()
            ? action()
            : Dispatcher.UIThread.InvokeAsync(action);
    internal bool DocumentSelectedForCheck => _state?.Documents.Any(document => document.Path == _state.Selected) == true;
    internal Control? SelectedContentForCheck => _content.Content as Control;
    internal string SelectedTitleForCheck => _state?.Documents.Find(document => document.Path == _state.Selected)?.Title ?? "";
    internal WorkspaceExplorer TreeForCheck => _state!.Tree;
    internal Button FolderForCheck => _folder;
    internal bool TreeVisibleForCheck => _state?.TreeVisible == true;
    internal bool DrawerForCheck => _drawer;
    internal bool TabLayoutForCheck(MainWindow shell)
    {
        var slot = shell.InspectorTabSlotBoundsForCheck;
        var strip = shell.InspectorTabsBoundsForCheck;
        var edge = shell.InspectorBorderBoundsForCheck;
        var actions = shell.InspectorExpandToggleVisibleForCheck
            ? shell.InspectorExpandToggleBoundsForCheck : shell.InspectorToggleBoundsForCheck;
        var plus = _tabGrid.Children.OfType<Button>().Single(button => button.Name == "WorkspaceAddTab");
        var visible = _tabs.Where(tab => tab.Plate.IsVisible).ToArray();
        var hidden = _tabs.Where(tab => !tab.Plate.IsVisible).ToArray();
        var capacity = _tabGrid.Bounds.Width - 28 - AddTabGap - (_overflow.IsVisible ? 28 : 0);
        return Math.Abs(slot.X - (shell.InspectorExpandedForCheck ? shell.ClientBoundsForCheck.X : edge.X)) < 0.5
            && Math.Abs(strip.X - slot.X - 12) < 0.5 && strip.Right <= actions.Left + 0.5
            && Math.Abs(plus.Bounds.Width - plus.Bounds.Height) < 0.5
            && Math.Abs(_folder.Bounds.Width - _folder.Bounds.Height) < 0.5
            && (capacity < (_tabs.Find(tab => tab.Id == _state?.Selected)?.Icon is not null ? BrowserTabWidth : 32)
                || visible.Any(tab => tab.Id == _state?.Selected))
            && visible.Where(tab => tab.Icon is not null).All(tab => Math.Abs(tab.Plate.Bounds.Width - BrowserTabWidth) < 0.5)
            && visible.All(tab => tab.Plate.Bounds.Right <= capacity + 0.5)
            && _overflow.IsVisible == (hidden.Length > 0)
            && _overflowMenu.Items.OfType<MenuItem>().Select(item => item.Tag as string)
                .SequenceEqual(hidden.Select(tab => tab.Id));
    }

    internal void SelectOverflowForCheck(string id)
        => _overflowMenu.Items.OfType<MenuItem>().Single(item => item.Tag as string == id)
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));

    internal void CloseToolForCheck(string tool)
    {
        if (_state is { } state) _ = CloseTabsAsync(state, tool);
    }
}
