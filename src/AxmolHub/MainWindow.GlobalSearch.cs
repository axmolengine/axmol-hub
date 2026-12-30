using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// Shell-wide command palette and universal search overlay.
/// Hosted on <c>ClientRoot</c>'s second row with the shared 28px bottom margin so the title bar stays draggable
/// and the status strip remains interactive while the palette is open.
/// </summary>
public partial class MainWindow
{
    private GlobalSearchView? _globalSearch;
    private Control? _globalSearchReturnFocus;
    private Control? _globalSearchFocusHandoff;

    private const double GlobalSearchMinWidth = 360;
    private const double GlobalSearchMaxWidth = 640;
    private const double GlobalSearchMinHeight = 240;
    private const double GlobalSearchMaxHeight = 520;

    private void InitializeGlobalSearch()
    {
        GlobalSearchButton.Click += (_, _) => ToggleGlobalSearch(GlobalSearchScope.All);
        GlobalSearchScrim.PointerPressed += (_, e) =>
        {
            CloseGlobalSearch();
            e.Handled = true;
        };
        GlobalSearchOverlayHost.SizeChanged += (_, _) => SyncGlobalSearchSize();
        AddHandler(KeyDownEvent, OnGlobalShortcutsKeyDown, RoutingStrategies.Tunnel);
    }

    private void SyncGlobalSearchSize()
    {
        var host = GlobalSearchOverlayHost.Bounds;
        if (host.Width <= 0 || host.Height <= 0) return;

        GlobalSearchCardFrame.Width = Math.Clamp(host.Width - 48, GlobalSearchMinWidth, GlobalSearchMaxWidth);
        GlobalSearchCardFrame.MaxHeight = Math.Clamp(host.Height - 72, GlobalSearchMinHeight, GlobalSearchMaxHeight);
    }

    private void SyncGlobalSearchChrome()
    {
        var tip = string.Format(
            CultureInfo.CurrentCulture,
            HubStrings.Get("GlobalSearchTip"),
            GlobalSearchCatalog.PrimaryShortcut("K"));
        ToolTip.SetTip(GlobalSearchButton, tip);
        _globalSearch?.Refresh();
    }

    private bool CanOpenGlobalOverlay()
        => !(_relocatingData || DeleteOverlayHost.IsVisible || PictureViewerHost.IsVisible || NewWorkspaceOverlayHost.IsVisible);

    private void ShowGlobalOverlay(GlobalSearchView view)
    {
        _globalSearchReturnFocus = SettingsOverlayHost.IsVisible
            ? _settingsReturnFocus
            : FocusManager?.GetFocusedElement() as Control;
        CloseSettings(restoreFocus: false);
        _globalSearch = view;
        GlobalSearchHost.Content = view;
        GlobalSearchOverlayHost.IsVisible = true;
        SyncGlobalSearchSize();
        SyncWorkspaceBrowserOverlay();
        FocusManager?.Focus(null);
        view.FocusInput();
        Dispatcher.UIThread.Post(() => _globalSearch?.FocusInput(), DispatcherPriority.Loaded);
    }

    internal void OpenGlobalSearch(GlobalSearchScope initialScope = GlobalSearchScope.All)
    {
        // Do not discard an active workspace-picker or clone-repository form, confirmation dialog, or lightbox.
        if (!CanOpenGlobalOverlay()) return;
        if (GlobalSearchOverlayHost.IsVisible)
        {
            if (_globalSearch?.IsPickerMode != true)
            {
                _globalSearch?.SetScope(initialScope);
                return;
            }
            CloseGlobalSearch(restoreFocus: false);
        }

        // Pre-warm the incremental conversation content index and active workspace file catalog
        // in the background while the user is typing their first characters.
        _ = WarmSearchSourcesAsync();
        ShowGlobalOverlay(new GlobalSearchView(
            initialScope,
            QueryGlobalSearchSync,
            QueryGlobalSearchAsync,
            () => _chat.ActiveWorkspaceRoot,
            () => CloseGlobalSearch(restoreFocus: true),
            ExecuteGlobalSearchAction));
    }

    internal void OpenPalettePicker(PalettePickerOptions options)
    {
        if (!CanOpenGlobalOverlay()) return;
        if (GlobalSearchOverlayHost.IsVisible && _globalSearch is not null)
        {
            _globalSearch.SetPicker(options);
            return;
        }
        ShowGlobalOverlay(new GlobalSearchView(
            options,
            () => CloseGlobalSearch(restoreFocus: true),
            ExecuteGlobalSearchAction));
    }

    private async Task WarmSearchSourcesAsync()
    {
        try
        {
            await _chat.WarmSearchIndexAsync();
        }
        catch (Exception)
        {
            // Background warmup is best-effort; foreground searches handle errors independently.
        }
    }

    private void ExecuteGlobalSearchAction(Action action)
    {
        var returnFocus = _globalSearchReturnFocus;
        CloseGlobalSearch(restoreFocus: false);
        _globalSearchFocusHandoff = returnFocus;
        try
        {
            action();
        }
        finally
        {
            _globalSearchFocusHandoff = null;
        }
    }

    internal void CloseGlobalSearch(bool restoreFocus = true)
    {
        if (!GlobalSearchOverlayHost.IsVisible) return;
        _globalSearch?.CancelPending();
        GlobalSearchOverlayHost.IsVisible = false;
        GlobalSearchHost.Content = null;
        _globalSearch = null;
        SyncWorkspaceBrowserOverlay();

        var target = _globalSearchReturnFocus;
        _globalSearchReturnFocus = null;
        if (restoreFocus && target is not null && target.IsEffectivelyVisible)
        {
            Dispatcher.UIThread.Post(() => target.Focus(), DispatcherPriority.Input);
        }
    }

    private void ToggleGlobalSearch(GlobalSearchScope targetScope = GlobalSearchScope.All)
    {
        if (GlobalSearchOverlayHost.IsVisible)
        {
            if (_globalSearch is { IsPickerMode: true })
            {
                CloseGlobalSearch(restoreFocus: false);
                OpenGlobalSearch(targetScope);
                return;
            }
            if (_globalSearch is not null && _globalSearch.Scope != targetScope)
            {
                _globalSearch.SetScope(targetScope);
                return;
            }
            CloseGlobalSearch();
        }
        else
        {
            OpenGlobalSearch(targetScope);
        }
    }

    private GlobalSearchCatalog.Context BuildGlobalSearchContext()
    {
        var activeRoot = _chat.ActiveWorkspaceRoot;
        var recentFiles = activeRoot is { Length: > 0 }
            ? GetRecentWorkspaceFiles(activeRoot)
            : Array.Empty<string>();

        return new GlobalSearchCatalog.Context(
            Chat: _chat,
            Workspace: _workspace,
            Preferences: _preferences,
            CurrentPageKey: _currentKey,
            ActiveWorkspaceRoot: activeRoot,
            RecentWorkspaceFiles: recentFiles,
            IsDarkTheme: ActualThemeVariant == ThemeVariant.Dark,
            CanToggleInspector: _currentKey == "Assistant",
            OpenConversation: OpenConversationFromGlobalSearch,
            OpenConversationAtTurn: OpenConversationAtTurnFromGlobalSearch,
            OpenArchivedConversation: OpenArchivedConversation,
            OpenWorkspaceFolder: path => OpenWorkspaceWithFeedback(path),
            OpenWorkspaceFileOrPreview: OpenWorkspaceFileOrPreview,
            StartNewConversation: StartNewConversationFromGlobal,
            PickWorkspaceFolder: () => _ = OpenWorkspaceFolderAsync(),
            OpenNewWorkspaceFromProjects: OpenNewWorkspace,
            OpenCloneRepository: OpenCloneRepository,
            NavigateToPage: page => NavigateTo(page),
            OpenSettings: (category, target) => OpenSettings(category, target),
            ToggleTheme: ToggleThemeFromGlobalSearch,
            ToggleSidebar: () => SetSidebarExpanded(!IsSidebarExpanded),
            ToggleInspector: ToggleInspectorColumn,
            CheckForUpdates: () => _ = CheckForUpdatesFromMenuAsync());
    }

    private GlobalSearchSyncResult QueryGlobalSearchSync(
        GlobalSearchScope scope,
        string query,
        int fileExpansionLevel)
        => GlobalSearchCatalog.QuerySync(BuildGlobalSearchContext(), scope, query, fileExpansionLevel);

    private async Task<GlobalSearchAsyncResult> QueryGlobalSearchAsync(
        GlobalSearchScope scope,
        string query,
        GlobalSearchSyncResult syncResult,
        int fileExpansionLevel,
        Action expandFilesInPlace,
        Action switchToFilesScopeInPlace,
        CancellationToken cancellationToken)
    {
        var context = BuildGlobalSearchContext();
        var contentLimit = scope == GlobalSearchScope.Chats ? 40 : 8;

        Task<IReadOnlyList<ConversationContentMatch>>? contentTask = syncResult.NeedsContentSearch
            ? _chat.SearchConversationContentAsync(query, syncResult.MatchedChatIds, contentLimit, cancellationToken)
            : null;

        Task<GlobalSearchCatalog.FileSearchPlan>? filePlanTask = null;
        if (syncResult.NeedsFileSearch && context.ActiveWorkspaceRoot is { Length: > 0 } root)
        {
            var recentFiles = context.RecentWorkspaceFiles;
            var catalogFilesTask = GetWorkspaceFilesForPaletteAsync(root, cancellationToken);
            // Run relative-path computation and fuzzy ranking off the UI thread with full cancellation support.
            filePlanTask = RankWorkspaceFilesAsync(
                catalogFilesTask, scope, root, query, recentFiles, fileExpansionLevel, cancellationToken);
        }

        if (contentTask is not null && filePlanTask is not null)
        {
            await Task.WhenAll(contentTask, filePlanTask);
        }

        GlobalSearchGroup? contentGroup = null;
        if (contentTask is not null)
        {
            var matches = await contentTask;
            contentGroup = GlobalSearchCatalog.BuildContentGroup(context, matches);
        }

        IReadOnlyList<GlobalSearchGroup> fileGroups = [];
        string? footerHint = null;
        if (filePlanTask is not null)
        {
            var plan = await filePlanTask;
            (fileGroups, footerHint) = GlobalSearchCatalog.BuildFileGroups(
                context,
                scope,
                plan,
                expandFilesInPlace,
                switchToFilesScopeInPlace);
        }

        return new GlobalSearchAsyncResult(contentGroup, fileGroups, footerHint);
    }

    private static async Task<GlobalSearchCatalog.FileSearchPlan> RankWorkspaceFilesAsync(
        Task<IReadOnlyList<WorkspaceDirectoryEntry>> filesTask,
        GlobalSearchScope scope,
        string root,
        string query,
        IReadOnlyList<string> recentFiles,
        int fileExpansionLevel,
        CancellationToken cancellationToken)
    {
        var allFiles = await filesTask.ConfigureAwait(false);
        return await Task.Run(
            () => GlobalSearchCatalog.ComputeFileSearch(
                scope, root, query, recentFiles, allFiles, fileExpansionLevel, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private void RevealAssistantChat()
    {
        // Restore an expanded full-screen inspector so switching to or starting a conversation reveals the chat.
        RestoreInspector();
        NavigateTo("Assistant");
    }

    private void OpenConversationFromGlobalSearch(string conversationId)
    {
        using var batch = BeginNavigationHistoryBatch();
        if (!TryOpenConversationWithFeedback(conversationId)) return;
        RevealAssistantChat();
        batch.Commit();
    }

    private void OpenConversationAtTurnFromGlobalSearch(string conversationId, int turnSourceIndex, bool isArchived)
    {
        using var batch = BeginNavigationHistoryBatch(allowArchived: isArchived);
        if (_chat.ActiveConversation?.Id == conversationId)
        {
            RevealAssistantChat();
            // Already viewing this conversation: scroll directly without calling OpenConversation(),
            // which would trigger a redundant RenderMessages() and restore the old viewport anchor.
            _chatPanel?.ScrollToTurn(conversationId, turnSourceIndex);
            batch.Commit();
            return;
        }
        // Register the pending jump before TryOpenConversation triggers RenderMessages so switching conversations
        // lands directly on the matched turn instead of briefly following the tail.
        var panelExisted = _chatPanel is not null;
        _chatPanel?.ScrollToTurn(conversationId, turnSourceIndex);
        if (!TryOpenConversationWithFeedback(conversationId))
        {
            _chatPanel?.ClearPendingTurnJump(conversationId);
            return;
        }
        RevealAssistantChat();
        if (!panelExisted)
            _chatPanel?.ScrollToTurn(conversationId, turnSourceIndex);
        batch.Commit();
    }

    private void StartNewConversationFromGlobal()
    {
        using var batch = BeginNavigationHistoryBatch();
        _chat.StartOrOpenEmptyConversation();
        RevealAssistantChat();
        batch.Commit();
    }

    private void ToggleThemeFromGlobalSearch()
    {
        var next = ActualThemeVariant == ThemeVariant.Dark ? "light" : "dark";
        if (UseTheme(next) is { Length: > 0 } error)
        {
            ShowFeedback(UserFeedback.Warning(error, "theme-switch"));
        }
    }

    private void OnGlobalShortcutsKeyDown(object? sender, KeyEventArgs e)
    {
        if (GlobalSearchOverlayHost.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                if (_globalSearch?.HasOpenDropDown == true) return;
                CloseGlobalSearch();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Tab && _globalSearch is { IsPickerMode: false })
            {
                _globalSearch.CycleScope(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : +1);
                e.Handled = true;
                return;
            }
        }

        if (_relocatingData || DeleteOverlayHost.IsVisible || PictureViewerHost.IsVisible) return;

        var primaryModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers != primaryModifier) return;

        switch (e.Key)
        {
            case Key.F when _currentKey == "Assistant" && !GlobalSearchOverlayHost.IsVisible
                && !SettingsOverlayHost.IsVisible && !NewWorkspaceOverlayHost.IsVisible
                && _chatPanel is { IsEffectivelyVisible: true } panel
                && (e.Source as Control)?.FindAncestorOfType<AvaloniaEdit.TextEditor>(includeSelf: true) is null
                && (panel.IsKeyboardFocusWithin || _chatSidebar?.IsKeyboardFocusWithin == true || e.Source == this):
                panel.OpenFind();
                e.Handled = true;
                break;
            case Key.K:
                if (!NewWorkspaceOverlayHost.IsVisible)
                {
                    ToggleGlobalSearch(GlobalSearchScope.All);
                    e.Handled = true;
                }
                break;

            case Key.P:
                if (!NewWorkspaceOverlayHost.IsVisible)
                {
                    ToggleGlobalSearch(GlobalSearchScope.Files);
                    e.Handled = true;
                }
                break;

            case Key.OemComma:
                if (!NewWorkspaceOverlayHost.IsVisible)
                {
                    if (SettingsOverlayHost.IsVisible)
                    {
                        CloseSettings();
                    }
                    else
                    {
                        OpenSettings();
                    }
                    e.Handled = true;
                }
                break;

            case Key.N:
                if (!SettingsOverlayHost.IsVisible
                    && !NewWorkspaceOverlayHost.IsVisible
                    && NavigationViews.ShowsAssistant(_preferences.NavigationView))
                {
                    CloseGlobalSearch(restoreFocus: false);
                    StartNewConversationFromGlobal();
                    e.Handled = true;
                }
                break;

            case Key.O:
                if (!SettingsOverlayHost.IsVisible
                    && !NewWorkspaceOverlayHost.IsVisible
                    && NavigationViews.ShowsAssistant(_preferences.NavigationView))
                {
                    CloseGlobalSearch(restoreFocus: false);
                    _ = OpenWorkspaceFolderAsync();
                    e.Handled = true;
                }
                break;
        }
    }
}
