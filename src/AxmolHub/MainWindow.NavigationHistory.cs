using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// Shell-wide back/forward history across top-level pages, AI assistant conversations, and workspace editor
/// file/cursor locations.
/// </summary>
public partial class MainWindow
{
    private readonly NavigationHistory _navigationHistory = new();
    private int _navigationHistoryBatchDepth;
    private bool _navigationHistoryBatchAllowArchived;
    private bool _navigationHistoryBatchCommitted;
    private string? _navigationHistoryBatchFilePath;
    private int _navigationHistoryBatchLine;
    private int _navigationHistoryBatchColumn;
    private bool _navigationHistoryBatchExplicitFileJump;
    private bool _replayingNavigationHistory;

    /// <summary>
    /// Explicit-commit scope for compound jumps (e.g. opening a conversation or jumping to a file line).
    /// Early returns or failures that never call <see cref="Commit"/> or <see cref="CommitFile"/> leave the
    /// history stack untouched.
    /// </summary>
    private struct NavigationHistoryBatchScope(MainWindow owner) : IDisposable
    {
        private bool _committed;
        private string? _filePath;
        private int _line;
        private int _column;
        private bool _explicitFileJump;
        private bool _disposed;

        public void Commit()
        {
            _committed = true;
            _filePath = null;
        }

        public void CommitFile(string filePath, int line, int column, bool explicitJump = true)
        {
            _committed = true;
            _filePath = filePath;
            _line = Math.Max(1, line);
            _column = Math.Max(1, column);
            _explicitFileJump = explicitJump;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner.EndNavigationHistoryBatch(_committed, _filePath, _line, _column, _explicitFileJump);
        }
    }

    private void InitializeNavigationHistory()
    {
        NavigateBackButton.Click += (_, _) => TryNavigateBack();
        NavigateForwardButton.Click += (_, _) => TryNavigateForward();
        DeleteOverlayHost.PropertyChanged += OnNavigationBlockingOverlayPropertyChanged;
        PictureViewerHost.PropertyChanged += OnNavigationBlockingOverlayPropertyChanged;
        NewWorkspaceOverlayHost.PropertyChanged += OnNavigationBlockingOverlayPropertyChanged;
        AddHandler(KeyDownEvent, OnNavigationHistoryKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnNavigationHistoryPointerPressed, RoutingStrategies.Tunnel);
        SyncNavigationHistoryChrome();
    }

    private void OnNavigationBlockingOverlayPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
            SyncNavigationHistoryButtons();
    }

    private NavigationHistoryBatchScope BeginNavigationHistoryBatch(bool allowArchived = false)
    {
        _navigationHistoryBatchDepth++;
        _navigationHistoryBatchAllowArchived |= allowArchived;
        return new NavigationHistoryBatchScope(this);
    }

    private void EndNavigationHistoryBatch(
        bool committed,
        string? filePath,
        int line,
        int column,
        bool explicitFileJump)
    {
        if (_navigationHistoryBatchDepth == 0) return;
        if (committed)
        {
            _navigationHistoryBatchCommitted = true;
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                _navigationHistoryBatchFilePath = filePath;
                _navigationHistoryBatchLine = line;
                _navigationHistoryBatchColumn = column;
                _navigationHistoryBatchExplicitFileJump = explicitFileJump;
            }
        }
        _navigationHistoryBatchDepth--;
        if (_navigationHistoryBatchDepth > 0) return;

        var shouldRecord = _navigationHistoryBatchCommitted;
        var allowArchived = _navigationHistoryBatchAllowArchived;
        var committedFilePath = _navigationHistoryBatchFilePath;
        var committedLine = _navigationHistoryBatchLine;
        var committedColumn = _navigationHistoryBatchColumn;
        var committedExplicitJump = _navigationHistoryBatchExplicitFileJump;
        _navigationHistoryBatchCommitted = false;
        _navigationHistoryBatchAllowArchived = false;
        _navigationHistoryBatchFilePath = null;
        _navigationHistoryBatchLine = 0;
        _navigationHistoryBatchColumn = 0;
        _navigationHistoryBatchExplicitFileJump = false;

        if (shouldRecord && !_replayingNavigationHistory)
        {
            if (committedFilePath is { Length: > 0 })
            {
                RecordCurrentFileLocation(
                    committedFilePath,
                    committedLine,
                    committedColumn,
                    committedExplicitJump,
                    allowArchived);
            }
            else
            {
                RecordCurrentNavigationLocation(allowArchived);
            }
        }
        else
        {
            SyncNavigationHistoryButtons();
        }
    }

    private bool IsPageVisibleInNavigationView(string pageKey)
        => string.Equals(pageKey, "Assistant", StringComparison.Ordinal)
            ? NavigationViews.ShowsAssistant(_preferences.NavigationView)
            : NavigationViews.ShowsWorkbench(_preferences.NavigationView);

    private void RecordCurrentNavigationLocation(bool allowArchived = false, bool syncButtons = true)
    {
        if (_replayingNavigationHistory
            || _navigationHistoryBatchDepth > 0
            || string.IsNullOrEmpty(_currentKey))
        {
            return;
        }

        var isAssistant = _currentKey == "Assistant";
        var active = isAssistant ? _chat.ActiveConversation : null;

        // Never turn a cleared active conversation into a synthetic ("Assistant", null) navigation stop when
        // history is already positioned on an Assistant session — that would truncate any valid forward branch.
        if (isAssistant
            && active is null
            && _navigationHistory.Current is { IsAssistant: true, ConversationId: not null })
        {
            if (syncButtons) SyncNavigationHistoryButtons();
            return;
        }

        var allowArchivedEntry = allowArchived || active?.Archived == true;
        var allowWhenPageHidden = !IsPageVisibleInNavigationView(_currentKey);
        _navigationHistory.Record(NavigationLocation.ForPage(
            _currentKey,
            active?.Id,
            allowArchivedEntry,
            allowWhenPageHidden));
        if (syncButtons)
            SyncNavigationHistoryButtons();
    }

    private void RecordCurrentFileLocation(
        string filePath,
        int line,
        int column,
        bool explicitJump,
        bool allowArchived = false)
    {
        if (_replayingNavigationHistory
            || _navigationHistoryBatchDepth > 0
            || _currentKey != "Assistant"
            || string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var active = _chat.ActiveConversation;
        var allowArchivedEntry = allowArchived || active?.Archived == true;
        var allowWhenPageHidden = !IsPageVisibleInNavigationView("Assistant");
        var changed = _navigationHistory.RecordFilePosition(
            NavigationLocation.ForFile(
                active?.Id,
                filePath,
                line,
                column,
                allowArchivedEntry,
                allowWhenPageHidden),
            explicitJump);
        if (changed)
            SyncNavigationHistoryButtons();
    }

    private void OnWorkspaceDocumentActivated(string path, int line, int column)
        => RecordCurrentFileLocation(path, line, column, explicitJump: true);

    private void OnWorkspaceDocumentCursorMoved(string path, int line, int column)
        => RecordCurrentFileLocation(path, line, column, explicitJump: false);

    private void OnChatNavigationStateChanged()
    {
        // ActiveConversation becoming null on Assistant comes from closing, archiving, deleting, or pruning
        // the current session — not from user navigation — so preserve any valid forward branch.
        if (_currentKey == "Assistant" && _chat.ActiveConversation is not null)
            RecordCurrentNavigationLocation(syncButtons: false);
        SyncNavigationHistoryButtons();
    }

    private void ResetNavigationHistory()
    {
        _navigationHistory.Clear();
        SyncNavigationHistoryButtons();
    }

    private bool CanRunNavigationHistoryFromButton =>
        !_relocatingData
        && !DeleteOverlayHost.IsVisible
        && !PictureViewerHost.IsVisible
        && !NewWorkspaceOverlayHost.IsVisible;

    private bool CanRunNavigationHistoryFromShortcut =>
        CanRunNavigationHistoryFromButton
        && !GlobalSearchOverlayHost.IsVisible
        && !SettingsOverlayHost.IsVisible;

    private Func<NavigationLocation, bool> CreateNavigationLocationValidator()
    {
        var showWorkbench = NavigationViews.ShowsWorkbench(_preferences.NavigationView);
        var showAssistant = NavigationViews.ShowsAssistant(_preferences.NavigationView);
        var hasActiveConversation = _chat.ActiveConversation is not null;
        var canReachConversation = _chat.CreateNavigationConversationValidator();
        Dictionary<string, bool>? fileExistsByPath = null;

        return location =>
        {
            var pageVisible = location.IsAssistant ? showAssistant : showWorkbench;
            if (!pageVisible && !location.AllowWhenPageHidden)
                return false;

            if (!location.IsAssistant)
                return true;

            if (location.ConversationId is null)
            {
                if (hasActiveConversation)
                    return false;
            }
            else if (!canReachConversation(location.ConversationId, location.AllowArchived))
            {
                return false;
            }

            if (!location.HasFile)
                return true;

            var path = location.FilePath!;
            fileExistsByPath ??= new Dictionary<string, bool>(
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal);
            if (!fileExistsByPath.TryGetValue(path, out var exists))
            {
                exists = File.Exists(path);
                fileExistsByPath[path] = exists;
            }
            return exists;
        };
    }

    internal bool TryNavigateBack() => StepNavigationHistory(forward: false);

    internal bool TryNavigateForward() => StepNavigationHistory(forward: true);

    private bool StepNavigationHistory(bool forward)
    {
        if (!CanRunNavigationHistoryFromButton) return false;

        var isValid = CreateNavigationLocationValidator();
        bool moved;
        _replayingNavigationHistory = true;
        try
        {
            moved = forward
                ? _navigationHistory.TryGoForward(isValid, ApplyNavigationLocation)
                : _navigationHistory.TryGoBack(isValid, ApplyNavigationLocation);
        }
        finally
        {
            _replayingNavigationHistory = false;
        }

        SyncNavigationHistoryButtons();
        return moved;
    }

    private bool TryOpenConversationWithFeedback(string conversationId)
    {
        var result = _chat.TryOpenConversation(conversationId);
        if (result.Status == ConversationOpenStatus.Opened)
            return true;
        if (result.Status == ConversationOpenStatus.Corrupted)
        {
            ShowFeedback(UserFeedback.Warning(
                HubStrings.Get("ConversationLoadFailed"),
                "open-conversation-corrupted"));
        }
        return false;
    }

    private bool ApplyNavigationLocation(NavigationLocation target)
    {
        if (!target.IsAssistant)
        {
            NavigateTo(target.PageKey);
            return true;
        }

        var targetSessionId = target.ConversationId;
        var currentSessionId = _chat.ActiveConversation?.Id;
        var switchingSession = targetSessionId is { Length: > 0 }
                               && !string.Equals(currentSessionId, targetSessionId, StringComparison.Ordinal);

        if (target.HasFile)
        {
            var filePath = target.FilePath!;
            // Authorize and verify readability under the target conversation's sandbox BEFORE switching the active
            // conversation or mutating page/inspector state, so missing, binary, or refused files skip cleanly.
            var targetRoot = targetSessionId is { Length: > 0 }
                ? _chat.WorkspaceRootFor(targetSessionId)
                : _chat.ActiveWorkspaceRoot;
            var targetScope = _chat.EditorScopeFor(targetSessionId ?? "", targetRoot);
            var resolved = WorkspacePaths.ResolveRead(targetScope.Sandbox, filePath, targetScope.Guards);
            if (!resolved.IsAllowed)
                return false;

            TextFileSnapshot? preloaded = null;
            if (_workspaceView?.HasOpenDocument(targetRoot, resolved.Full) != true)
            {
                var candidate = TextFile.Read(resolved.Full, TextFile.MaxEditorBytes);
                if (candidate.State != TextFileState.Text)
                    return false;
                preloaded = candidate;
            }

            if (switchingSession && !TryOpenConversationWithFeedback(targetSessionId!))
                return false;

            // Keep an expanded full-screen editor lifted when stepping between files in the same session;
            // restore to the side column when changing sessions or arriving from another page.
            var stayExpanded = _inspectorExpanded && _currentKey == "Assistant" && !switchingSession;
            if (!stayExpanded)
                RestoreInspector();

            NavigateTo("Assistant");
            if (OpenWorkspaceFile(resolved.Full, preloaded) is not null)
                return false;

            if (!stayExpanded && !_inspectorOpen)
                ShowWorkspace();

            _workspaceView?.GoToPosition(
                resolved.Full,
                target.Line ?? 1,
                target.Column ?? 1,
                suppressNavigationEvent: true,
                deferBringIntoView: true);
            return true;
        }

        // Confirm the target session can be opened before mutating the current page or inspector state.
        if (switchingSession && !TryOpenConversationWithFeedback(targetSessionId!))
            return false;

        RestoreInspector();
        NavigateTo("Assistant");
        return true;
    }

    private void SyncNavigationHistoryChrome()
    {
        SyncNavigationHistoryTooltips();
        SyncNavigationHistoryButtons();
    }

    private void SyncNavigationHistoryTooltips()
    {
        if (NavigateBackButton is null || NavigateForwardButton is null) return;

        var backShortcut = OperatingSystem.IsMacOS() ? "⌘[" : "Alt+←";
        var forwardShortcut = OperatingSystem.IsMacOS() ? "⌘]" : "Alt+→";
        ToolTip.SetTip(NavigateBackButton, string.Format(
            CultureInfo.CurrentCulture, HubStrings.Get("NavigateBackTip"), backShortcut));
        ToolTip.SetTip(NavigateForwardButton, string.Format(
            CultureInfo.CurrentCulture, HubStrings.Get("NavigateForwardTip"), forwardShortcut));
    }

    private void SyncNavigationHistoryButtons()
    {
        if (NavigateBackButton is null || NavigateForwardButton is null) return;

        if (!CanRunNavigationHistoryFromButton)
        {
            NavigateBackButton.IsEnabled = false;
            NavigateForwardButton.IsEnabled = false;
            return;
        }

        var isValid = CreateNavigationLocationValidator();
        NavigateBackButton.IsEnabled = _navigationHistory.CanGoBack(isValid);
        NavigateForwardButton.IsEnabled = _navigationHistory.CanGoForward(isValid);
    }

    private void OnNavigationHistoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (!CanRunNavigationHistoryFromShortcut) return;

        if (OperatingSystem.IsMacOS())
        {
            if (e.KeyModifiers != KeyModifiers.Meta) return;
            if (e.Key == Key.OemOpenBrackets)
            {
                TryNavigateBack();
                e.Handled = true;
            }
            else if (e.Key == Key.OemCloseBrackets)
            {
                TryNavigateForward();
                e.Handled = true;
            }
            return;
        }

        var isBack = (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Left)
                     || (e.KeyModifiers == KeyModifiers.None && e.Key == Key.BrowserBack);
        if (isBack)
        {
            TryNavigateBack();
            e.Handled = true;
            return;
        }

        var isForward = (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Right)
                        || (e.KeyModifiers == KeyModifiers.None && e.Key == Key.BrowserForward);
        if (isForward)
        {
            TryNavigateForward();
            e.Handled = true;
        }
    }

    private void OnNavigationHistoryPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!CanRunNavigationHistoryFromShortcut) return;

        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.XButton1Pressed)
        {
            TryNavigateBack();
            e.Handled = true;
        }
        else if (kind == PointerUpdateKind.XButton2Pressed)
        {
            TryNavigateForward();
            e.Handled = true;
        }
    }
}
