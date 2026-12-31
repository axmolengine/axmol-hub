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
    private readonly HashSet<string> _openingSystemFiles = new(WorkspaceExplorer.WorkspacePathComparer);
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
            _workspaceView.FileRequested += path => _ = OpenWorkspaceFileOrDefaultAsync(path);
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
        return OpenInBuiltInEditorCore(path, () => _chat.EditorScopeFor(id, root), preloaded, root, out _);
    }

    private string? OpenInBuiltInEditorCore(
        string path,
        Func<WorkspaceToolScope> scopeFor,
        TextFileSnapshot? preloaded,
        string? recentWorkspaceRoot,
        out string resolvedPath)
    {
        var error = CodeFileWindow.ShowEditor(this, path, scopeFor, RefreshInspector, preloaded);
        resolvedPath = error is null ? (_workspaceView?.SelectedDocumentPath ?? path) : path;
        if (error is null && recentWorkspaceRoot is { Length: > 0 })
            RecordWorkspaceRecentFile(recentWorkspaceRoot, resolvedPath);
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
        => _ = OpenWorkspaceFileOrDefaultAsync(path, navigateToAssistant: true, recordNavigationHistory: true);

    internal async Task OpenWorkspaceFileOrDefaultAsync(
        string path,
        Func<WorkspaceToolScope>? scopeFor = null,
        int? line = null,
        int? column = null,
        bool navigateToAssistant = false,
        bool recordNavigationHistory = false)
    {
        void WarnUnavailable()
            => ShowFeedback(UserFeedback.Warning(HubStrings.Get("InspectorOpenFileUnavailable"), "open-workspace-file"));

        try
        {
            var conversationId = _chat.ActiveConversation?.Id ?? "";
            var root = _chat.ActiveWorkspaceRoot;
            var effectiveScopeFor = scopeFor ?? (() => _chat.EditorScopeFor(conversationId, root));
            var scope = effectiveScopeFor();
            var read = WorkspacePaths.ResolveRead(scope.Sandbox, path, scope.Guards);
            if (!read.IsAllowed)
            {
                WarnUnavailable();
                return;
            }

            var inActiveScope = root is { Length: > 0 } && (scopeFor is null || IsInActiveWorkspaceScope(conversationId, root, read.Full));
            var recentRoot = inActiveScope ? root : null;
            var alreadyOpen = _workspaceView?.HasOpenDocument(root, read.Full) == true;

            if (!alreadyOpen && TryHandlePreviewableImage(scope, read.Full, recentRoot, out var imageFallbackToSystem))
            {
                if (imageFallbackToSystem)
                    await OpenUnsupportedFileWithSystemAsync(read.Full, recentRoot);
                return;
            }

            TextFileSnapshot? preloaded = null;
            if (!alreadyOpen)
            {
                var candidate = TextFile.Read(read.Full, TextFile.MaxEditorBytes);
                if (candidate.State is TextFileState.Missing or TextFileState.Failed)
                {
                    WarnUnavailable();
                    return;
                }

                if (candidate.State is TextFileState.Binary or TextFileState.UnsupportedEncoding or TextFileState.TooLarge)
                {
                    await OpenUnsupportedFileWithSystemAsync(read.Full, recentRoot);
                    return;
                }

                preloaded = candidate;
            }

            string? OpenEditor(out string resolvedPath)
            {
                if (navigateToAssistant) NavigateTo("Assistant");
                var error = OpenInBuiltInEditorCore(read.Full, effectiveScopeFor, preloaded, recentRoot, out resolvedPath);
                if (error is not null)
                {
                    ShowFeedback(UserFeedback.Warning(HubStrings.Get(error), "open-workspace-file"));
                    return error;
                }
                if (line is > 0)
                    _workspaceView?.GoToPosition(resolvedPath, line, column, suppressNavigationEvent: true, deferBringIntoView: true);
                return null;
            }

            if (recordNavigationHistory)
            {
                using var batch = BeginNavigationHistoryBatch();
                if (OpenEditor(out var resolved) is not null)
                {
                    if (navigateToAssistant) batch.Commit();
                    return;
                }
                var position = _workspaceView?.GetDocumentPosition(resolved) ?? (Math.Max(1, line ?? 1), Math.Max(1, column ?? 1));
                batch.CommitFile(resolved, position.Line, position.Column, explicitJump: true);
            }
            else
            {
                OpenEditor(out _);
            }
        }
        catch (Exception ex)
        {
            WriteLog("Open workspace file failed: " + ex.Message);
            ShowFeedback(UserFeedback.Warning(ex.Message, "open-workspace-file"));
        }
    }

    private bool IsInActiveWorkspaceScope(string conversationId, string root, string fullPath)
    {
        var activeScope = _chat.EditorScopeFor(conversationId, root);
        return WorkspacePaths.ResolveRead(activeScope.Sandbox, fullPath, activeScope.Guards).IsAllowed;
    }

    private bool TryHandlePreviewableImage(
        WorkspaceToolScope scope,
        string fullPath,
        string? recentRoot,
        out bool fallbackToSystem)
    {
        fallbackToSystem = false;
        if (!IsPreviewableImagePath(fullPath)) return false;

        long length;
        try
        {
            length = new FileInfo(fullPath).Length;
        }
        catch (Exception ex)
        {
            ShowFeedback(UserFeedback.Warning(ex.Message, "open-workspace-file"));
            return true;
        }

        if (length <= 0)
        {
            ShowFeedback(UserFeedback.Warning(HubStrings.Get("InspectorOpenFileUnavailable"), "open-workspace-file"));
            return true;
        }

        if (length > MaxWorkspacePreviewImageBytes)
        {
            fallbackToSystem = true;
            return true;
        }

        if (recentRoot is { Length: > 0 }) RecordWorkspaceRecentFile(recentRoot, fullPath);
        var paths = Path.GetDirectoryName(fullPath) is { Length: > 0 } parentDir
            && WorkspaceDirectoryReader.Read(scope, parentDir) is { Error: null, Entries: var entries }
            ? entries.Where(e => !e.IsDirectory && IsPreviewableImagePath(e.Path)).Select(e => e.Path).ToList()
            : [];
        var index = paths.FindIndex(p => WorkspaceExplorer.WorkspacePathComparer.Equals(p, fullPath));
        if (index < 0)
        {
            paths = [fullPath];
            index = 0;
        }

        OpenPictureViewer(
            paths.Select((p, i) => new PictureRef(
                p,
                Path.GetFileName(p),
                i == index ? length : 0,
                () => TryReadPreviewImageBytes(p))).ToList(),
            index);
        return true;
    }

    private static byte[]? TryReadPreviewImageBytes(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            return info.Exists && info.Length is > 0 and <= MaxWorkspacePreviewImageBytes
                ? File.ReadAllBytes(fullPath)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task OpenUnsupportedFileWithSystemAsync(string fullPath, string? workspaceRoot)
    {
        if (!_openingSystemFiles.Add(fullPath)) return;
        try
        {
            var fileName = Path.GetFileName(fullPath);
            if (SystemFileLauncher.IsExecutableTarget(fullPath))
            {
                var body = string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get("OpenExecutableConfirmBodyFormat"),
                    fileName);
                var answer = await HubDialog.ShowAsync(
                    this,
                    HubStrings.Get("OpenExecutableConfirmTitle"),
                    body,
                    HubDialogButtons.YesNo);
                if (answer != HubDialogResult.Yes) return;
            }

            await LaunchSystemPathAsync(fullPath, fileName, "open-workspace-file-system", warnOnError: true, workspaceRoot);
        }
        finally
        {
            _openingSystemFiles.Remove(fullPath);
        }
    }

    private async Task LaunchSystemPathAsync(
        string path,
        string? displayName,
        string feedbackKey,
        bool warnOnError,
        string? recentWorkspaceRoot = null)
    {
        try
        {
            var result = await SystemFileLauncher.TryOpenAsync(path);
            if (result.Opened)
            {
                if (recentWorkspaceRoot is { Length: > 0 }) RecordWorkspaceRecentFile(recentWorkspaceRoot, path);
                if (displayName is not null)
                {
                    ShowFeedback(UserFeedback.Info(
                        string.Format(
                            System.Globalization.CultureInfo.CurrentCulture,
                            HubStrings.Get("OpenedWithSystemAppFormat"),
                            displayName),
                        feedbackKey));
                }
            }
            else if (!result.Cancelled)
            {
                var message = string.IsNullOrWhiteSpace(result.Error)
                    ? HubStrings.Get("OpenWithSystemAppFailed")
                    : displayName is not null
                        ? string.Format(
                            System.Globalization.CultureInfo.CurrentCulture,
                            HubStrings.Get("OpenWithSystemAppFailedFormat"),
                            displayName,
                            result.Error)
                        : result.Error;
                ShowFeedback(warnOnError
                    ? UserFeedback.Warning(message, feedbackKey)
                    : UserFeedback.Error(message, feedbackKey));
            }
        }
        catch (Exception ex)
        {
            WriteLog("System file launch failed: " + ex.Message);
            ShowFeedback(warnOnError
                ? UserFeedback.Warning(ex.Message, feedbackKey)
                : UserFeedback.Error(ex.Message, feedbackKey));
        }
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
