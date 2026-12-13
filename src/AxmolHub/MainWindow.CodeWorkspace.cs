using Avalonia.Controls;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

public partial class MainWindow
{
    private WorkspaceView? _workspaceView;
    private LocalPreviewServer? _localPreviewServer;
    private readonly object _localPreviewGate = new();
    private readonly Dictionary<string, List<string>> _recentWorkspaceFiles = new(StringComparer.Ordinal);
    private (string CanonicalRoot, string ScopeKey, Task<WorkspaceFileCatalog> CatalogTask, DateTime BuiltUtc)? _paletteFileCatalog;

    private static readonly HashSet<string> PreviewableImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico" };
    private const long MaxWorkspacePreviewImageBytes = 32 * 1024 * 1024;

    internal bool WorkspaceHasDirtyBuffers => _workspaceView?.HasDirtyBuffers == true;
    internal bool WorkspaceDocumentVisibleForCheck => _workspaceView?.DocumentSelectedForCheck == true;
    internal string WorkspaceDocumentTitleForCheck => _workspaceView?.SelectedTitleForCheck ?? "";
    internal Control? WorkspaceDocumentContentForCheck => _workspaceView?.SelectedContentForCheck;
    internal WorkspaceView? WorkspaceViewForCheck => _workspaceView;

    private Control? BuildWorkspaceContent()
    {
        var panel = _chatPanel ??= CreateChatPanel();
        if (panel.BuildInspectorContent(_inspectorTab, _inspectorTurn) is not InspectorPanel inspector) return null;
        if (_workspaceView is null)
        {
            _workspaceView = new WorkspaceView(this, inspector, WriteLog, () => _browserHistory);
            inspector.GitTitleResizeHandle = () => _workspaceView.VisibleTreeSplitter
                ?? (InspectorResizeGrip.IsEffectivelyVisible ? InspectorResizeGrip : null);
            _workspaceView.ToolRequested += tab => _inspectorTab = tab;
            _workspaceView.FileRequested += path =>
            {
                var error = OpenWorkspaceFile(path);
                if (error is not null) _ = HubDialog.ShowAsync(this, HubStrings.Get("WorkspaceFiles"), HubStrings.Get(error));
            };
            _workspaceView.OpenRequested += ShowWorkspace;
            _workspaceView.OpenFolderRequested += () => _ = OpenWorkspaceFolderAsync();
            _workspaceView.OpenInTerminalRequested += dir => _ = OpenWorkspaceTerminalAsync(dir);
            _workspaceView.AddToChatRequested += AddWorkspaceFileToChat;
            _workspaceView.FeedbackRequested += ShowFeedback;
            _workspaceView.PathRenamed += OnWorkspacePathRenamed;
            _workspaceView.PathDeleted += OnWorkspacePathDeleted;
            _workspaceView.DocumentsEmptied += () =>
            {
                if (_currentKey != "Assistant") CloseInspector();
            };
            _workspaceView.DocumentActivated += OnWorkspaceDocumentActivated;
            _workspaceView.DocumentCursorMoved += OnWorkspaceDocumentCursorMoved;
            SettingsOverlayHost.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) SyncWorkspaceBrowserOverlay(); };
            PictureViewerHost.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) SyncWorkspaceBrowserOverlay(); };
            SyncWorkspaceBrowserOverlay();
            Closed += (_, _) => _workspaceView.Dispose();
            Closing += async (_, e) =>
            {
                var ready = _workspaceView.BrowsersReady;
                if (e.Cancel || ready.IsCompleted) return;
                e.Cancel = true;
                await ready;
                Close();
            };
        }
        var conversationId = _chat.ActiveConversation?.Id ?? "";
        var root = _chat.ActiveWorkspaceRoot;
        _workspaceView.SetAssistantMode(_currentKey == "Assistant");
        _workspaceView.SetContext(root, () => _chat.EditorScopeFor(conversationId, root));
        return _workspaceView;
    }

    private void SyncWorkspaceBrowserOverlay()
        => _workspaceView?.SetBrowserObscured(SettingsOverlayHost.IsVisible || PictureViewerHost.IsVisible || NewWorkspaceOverlayHost.IsVisible || GlobalSearchOverlayHost.IsVisible || DeleteOverlayHost.IsVisible);

    private void ShowWorkspace()
    {
        _inspectorOpen = true;
        SetInspectorPane(_workspaceView);
        SetInspectorColumnVisible();
        _workspaceView?.RefreshLayout();
        if (!_preferences.InspectorOpen)
        {
            _preferences.InspectorOpen = true;
            _preferencesStore.Save(_preferences);
        }
    }

    internal string? OpenWorkspaceFile(string path, TextFileSnapshot? preloaded = null)
    {
        var id = _chat.ActiveConversation?.Id ?? "";
        var root = _chat.ActiveWorkspaceRoot;
        var error = CodeFileWindow.ShowEditor(this, path, () => _chat.EditorScopeFor(id, root), RefreshInspector, preloaded);
        if (error is null && root is { Length: > 0 }) RecordWorkspaceRecentFile(root, path);
        return error;
    }

    private async Task OpenWorkspaceTerminalAsync(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            ShowFeedback(UserFeedback.Warning(HubStrings.Get("OpenTerminalFailed"), "open-terminal"));
            return;
        }
        var engineRoot = _workspace.EngineRootForWorkspace(_chat.ActiveWorkspaceRoot);
        if (!await TerminalLauncher.TryOpenAsync(directory, engineRoot, WriteLog))
            await HubDialog.ShowAsync(this, HubStrings.Get("OpenInTerminal"), HubStrings.Get("OpenTerminalFailed"));
    }

    private void AddWorkspaceFileToChat(string path)
    {
        var id = _chat.ActiveConversation?.Id ?? "";
        var root = _chat.ActiveWorkspaceRoot;
        var scope = _chat.EditorScopeFor(id, root);
        var read = WorkspacePaths.ResolveRead(scope.Sandbox, path, scope.Guards);
        if (!read.IsAllowed || !File.Exists(read.Full))
        {
            ShowFeedback(UserFeedback.Warning(HubStrings.Get("InspectorOpenFileUnavailable"), "add-to-chat"));
            return;
        }
        var panel = _chatPanel ??= CreateChatPanel();
        if (panel.AttachWorkspaceFile(read.Full))
            ShowFeedback(UserFeedback.Success(HubStrings.Get("WorkspaceAddedToChat"), "add-to-chat"));
    }

    private void OnWorkspacePathRenamed(string? root, string oldPath, string newPath, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        var canonical = WorkspacePaths.CanonicalRoot(root) ?? root;
        if (!_recentWorkspaceFiles.TryGetValue(canonical, out var list)) return;
        for (var i = 0; i < list.Count; i++)
        {
            if (WorkspaceExplorer.TryRemapPath(list[i], oldPath, newPath, isDirectory) is { } mapped)
                list[i] = mapped;
        }
    }

    private void OnWorkspacePathDeleted(string? root, string path, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        var canonical = WorkspacePaths.CanonicalRoot(root) ?? root;
        if (!_recentWorkspaceFiles.TryGetValue(canonical, out var list)) return;
        list.RemoveAll(item => WorkspaceExplorer.IsPathAffected(item, path, isDirectory));
    }

    internal static bool IsPreviewableImagePath(string path)
        => PreviewableImageExtensions.Contains(Path.GetExtension(path));

    private void RecordWorkspaceRecentFile(string root, string path)
    {
        var canonical = WorkspacePaths.CanonicalRoot(root) ?? root;
        if (!_recentWorkspaceFiles.TryGetValue(canonical, out var list))
            list = _recentWorkspaceFiles[canonical] = [];
        list.RemoveAll(existing => WorkspaceExplorer.WorkspacePathComparer.Equals(existing, path));
        list.Insert(0, path);
        if (list.Count > 30) list.RemoveRange(30, list.Count - 30);
        _workspaceView?.RecordRecentFile(root, path);
    }

    internal IReadOnlyList<string> GetRecentWorkspaceFiles(string root)
    {
        var result = new List<string>();
        var canonical = WorkspacePaths.CanonicalRoot(root) ?? root;
        if (_recentWorkspaceFiles.TryGetValue(canonical, out var remembered))
        {
            foreach (var path in remembered)
            {
                if (File.Exists(path) && !result.Contains(path, WorkspaceExplorer.WorkspacePathComparer))
                    result.Add(path);
            }
        }
        if (_workspaceView is not null)
        {
            foreach (var path in _workspaceView.GetRecentFilePaths(root))
            {
                if (File.Exists(path) && !result.Contains(path, WorkspaceExplorer.WorkspacePathComparer))
                    result.Add(path);
            }
        }
        return result;
    }

    internal async Task<IReadOnlyList<WorkspaceDirectoryEntry>> GetWorkspaceFilesForPaletteAsync(
        string root, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(root)) return [];
        if (_workspaceView?.TryGetCatalogFilesAsync(root, cancellationToken) is { } sharedTask)
            return await sharedTask;

        var id = _chat.ActiveConversation?.Id ?? "";
        var scope = _chat.EditorScopeFor(id, root);
        var canonical = WorkspacePaths.CanonicalRoot(root) ?? root;
        var scopeKey = System.Text.Json.JsonSerializer.Serialize(new { scope.Sandbox, scope.Guards });
        var now = DateTime.UtcNow;

        Task<WorkspaceFileCatalog> catalogTask;
        if (_paletteFileCatalog is { } cached
            && string.Equals(cached.CanonicalRoot, canonical, StringComparison.Ordinal)
            && string.Equals(cached.ScopeKey, scopeKey, StringComparison.Ordinal)
            && !cached.CatalogTask.IsFaulted
            && !cached.CatalogTask.IsCanceled
            && now - cached.BuiltUtc < TimeSpan.FromSeconds(20))
        {
            catalogTask = cached.CatalogTask;
        }
        else
        {
            catalogTask = Task.Run(() => WorkspaceFileCatalog.CreateAsync(scope, root, CancellationToken.None));
            _paletteFileCatalog = (canonical, scopeKey, catalogTask, now);
        }

        var catalog = await catalogTask.WaitAsync(cancellationToken);
        if (catalog.Error is not null) return [];
        return await catalog.FilesAsync(CancellationToken.None).WaitAsync(cancellationToken);
    }

    internal void OpenWorkspaceFileOrPreview(string path)
    {
        var id = _chat.ActiveConversation?.Id ?? "";
        var root = _chat.ActiveWorkspaceRoot;
        var scope = _chat.EditorScopeFor(id, root);
        var read = WorkspacePaths.ResolveRead(scope.Sandbox, path, scope.Guards);
        if (!read.IsAllowed || !File.Exists(read.Full))
        {
            ShowFeedback(UserFeedback.Warning(HubStrings.Get("InspectorOpenFileUnavailable"), "open-workspace-file"));
            return;
        }

        if (IsPreviewableImagePath(read.Full))
        {
            try
            {
                var info = new FileInfo(read.Full);
                if (info.Length <= 0 || info.Length > MaxWorkspacePreviewImageBytes)
                {
                    ShowFeedback(UserFeedback.Warning(HubStrings.Get("InspectorOpenFileUnavailable"), "open-workspace-file"));
                    return;
                }
                var fullPath = read.Full;
                if (root is { Length: > 0 }) RecordWorkspaceRecentFile(root, fullPath);
                var picture = new PictureRef(
                    fullPath,
                    Path.GetFileName(fullPath),
                    info.Length,
                    () => File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null);
                OpenPictureViewer([picture], 0);
                return;
            }
            catch (Exception ex)
            {
                ShowFeedback(UserFeedback.Warning(ex.Message, "open-workspace-file"));
                return;
            }
        }

        TextFileSnapshot? preloaded = null;
        if (_workspaceView?.HasOpenDocument(root, read.Full) != true)
        {
            var candidate = TextFile.Read(read.Full, TextFile.MaxEditorBytes);
            if (candidate.State != TextFileState.Text)
            {
                ShowFeedback(UserFeedback.Warning(HubStrings.Get("InspectorOpenFileUnavailable"), "open-workspace-file"));
                return;
            }
            preloaded = candidate;
        }

        using var batch = BeginNavigationHistoryBatch();
        NavigateTo("Assistant");
        var error = OpenWorkspaceFile(read.Full, preloaded);
        if (error is not null)
        {
            ShowFeedback(UserFeedback.Warning(HubStrings.Get(error), "open-workspace-file"));
            batch.Commit();
            return;
        }
        var resolved = _workspaceView?.SelectedDocumentPath ?? read.Full;
        var position = _workspaceView?.GetDocumentPosition(resolved) ?? (1, 1);
        batch.CommitFile(resolved, position.Line, position.Column, explicitJump: true);
    }

    internal bool SelectWorkspaceDocument(string path)
    {
        BuildWorkspaceContent();
        return _workspaceView?.SelectExisting(path) == true;
    }

    internal void ShowWorkspaceDocument(string path, string title, Control content, Func<bool>? isDirty = null)
    {
        BuildWorkspaceContent();
        _workspaceView?.OpenDocument(path, title, content, isDirty);
    }

    internal void CloseWorkspaceDocument(bool discard = false) => _workspaceView?.CloseSelected(discard);
    internal bool SaveWorkspaceBuffers() => _workspaceView?.SaveAll() != false;
    internal void DiscardWorkspaceBuffers() => _workspaceView?.DiscardAll();

    internal BrowserBridge CreateWorkspaceBrowserBridge() => new(
        OutboundAllowed: () => _preferences.AllowOutboundWebFetch,
        PeekTabUrl: (workspaceRoot, tabId) => _workspaceView?.PeekBrowserUrl(workspaceRoot, tabId),
        ListTabs: (workspaceRoot, ct) => _workspaceView is { } view
            ? view.ListBrowsersAsync(workspaceRoot, ct)
            : Task.FromResult<IReadOnlyList<BrowserTabSummary>>([]),
        Open: (workspaceRoot, request, ct) =>
        {
            Task<BrowserOpenResult> Run()
            {
                BuildWorkspaceContent();
                if (_workspaceView is not { } view)
                    return Task.FromResult(new BrowserOpenResult(false, null, null, null,
                        "The workspace browser view is unavailable."));
                var conversationId = _chat.ActiveConversation?.Id ?? "";
                return view.OpenBrowserForAssistantAsync(
                    workspaceRoot,
                    request,
                    () => _chat.EditorScopeFor(conversationId, workspaceRoot),
                    ShowWorkspace,
                    ct);
            }
            return Dispatcher.UIThread.CheckAccess() ? Run() : Dispatcher.UIThread.InvokeAsync(Run);
        },
        Read: (workspaceRoot, request, ct) => _workspaceView is { } view
            ? view.ReadBrowserForAssistantAsync(workspaceRoot, request, ct)
            : Task.FromResult(new BrowserReadResult(false, null, null, null, false, null, null, false, null, null,
                "No embedded browser tab is open in this workspace. Call browser_open first.")),
        Act: (workspaceRoot, request, ct) => _workspaceView is { } view
            ? view.ActBrowserForAssistantAsync(workspaceRoot, request, ct)
            : Task.FromResult(new BrowserActResult(false, null, null, null, null,
                "No embedded browser tab is open in this workspace. Call browser_open first.")),
        Capture: (workspaceRoot, request, ct) => _workspaceView is { } view
            ? view.CaptureBrowserForAssistantAsync(workspaceRoot, request, ct)
            : Task.FromResult(new BrowserScreenshotResult(false, null, null, null, null,
                "No embedded browser tab is open in this workspace. Call browser_open first.")),
        ServeLocal: ServeLocalPreviewFile);

    private Uri ServeLocalPreviewFile(string fullPath, string? queryAndFragment)
    {
        LocalPreviewServer server;
        lock (_localPreviewGate)
        {
            server = _localPreviewServer ??= new LocalPreviewServer(WriteLog);
        }
        return server.ServeFile(fullPath, queryAndFragment);
    }

    private void DisposeLocalPreviewServer()
    {
        LocalPreviewServer? server;
        lock (_localPreviewGate)
        {
            server = _localPreviewServer;
            _localPreviewServer = null;
        }
        server?.Dispose();
    }
}
