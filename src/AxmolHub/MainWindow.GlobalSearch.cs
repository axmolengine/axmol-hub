using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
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
        GlobalSearchButton.Click += (_, _) => ToggleGlobalSearch();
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

    internal void OpenGlobalSearch()
    {
        // Do not discard an active workspace-picker or clone-repository form, confirmation dialog, or lightbox.
        if (_relocatingData
            || DeleteOverlayHost.IsVisible
            || PictureViewerHost.IsVisible
            || NewWorkspaceOverlayHost.IsVisible)
        {
            return;
        }
        if (GlobalSearchOverlayHost.IsVisible)
        {
            _globalSearch?.FocusInput();
            return;
        }

        _globalSearchReturnFocus = SettingsOverlayHost.IsVisible
            ? _settingsReturnFocus
            : FocusManager?.GetFocusedElement() as Control;
        CloseSettings(restoreFocus: false);

        _globalSearch = new GlobalSearchView(
            QueryGlobalSearch,
            () => CloseGlobalSearch(restoreFocus: true),
            ExecuteGlobalSearchAction);
        GlobalSearchHost.Content = _globalSearch;
        GlobalSearchOverlayHost.IsVisible = true;
        SyncGlobalSearchSize();
        SyncWorkspaceBrowserOverlay();
        FocusManager?.Focus(null);
        _globalSearch.FocusInput();
        Dispatcher.UIThread.Post(() => _globalSearch?.FocusInput(), DispatcherPriority.Loaded);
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

    private void ToggleGlobalSearch()
    {
        if (GlobalSearchOverlayHost.IsVisible) CloseGlobalSearch();
        else OpenGlobalSearch();
    }

    private IReadOnlyList<GlobalSearchGroup> QueryGlobalSearch(string query)
    {
        var context = new GlobalSearchCatalog.Context(
            Chat: _chat,
            Workspace: _workspace,
            Preferences: _preferences,
            CurrentPageKey: _currentKey,
            IsDarkTheme: ActualThemeVariant == ThemeVariant.Dark,
            CanToggleInspector: _currentKey == "Assistant",
            OpenConversation: OpenConversationFromGlobalSearch,
            OpenArchivedConversation: OpenArchivedConversation,
            OpenWorkspaceFolder: OpenWorkspaceWithFeedback,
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

        return GlobalSearchCatalog.Query(context, query);
    }

    private void RevealAssistantChat()
    {
        // Restore an expanded full-screen inspector so switching to or starting a conversation reveals the chat.
        RestoreInspector();
        NavigateTo("Assistant");
    }

    private void OpenConversationFromGlobalSearch(string conversationId)
    {
        RevealAssistantChat();
        _chat.OpenConversation(conversationId);
    }

    private void StartNewConversationFromGlobal()
    {
        RevealAssistantChat();
        _chat.StartOrOpenEmptyConversation();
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
                CloseGlobalSearch();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Tab)
            {
                _globalSearch?.FocusInput();
                e.Handled = true;
                return;
            }
        }

        if (_relocatingData || DeleteOverlayHost.IsVisible || PictureViewerHost.IsVisible) return;

        var primaryModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers != primaryModifier) return;

        switch (e.Key)
        {
            case Key.K:
                if (!NewWorkspaceOverlayHost.IsVisible)
                {
                    ToggleGlobalSearch();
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
