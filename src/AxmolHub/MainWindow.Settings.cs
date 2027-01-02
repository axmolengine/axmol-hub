using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AxmolHub;

/// <summary>
/// The settings overlay: the layer the settings surface lives on.
///
/// It used to be a page in <c>PageHost</c>. That stopped working the way a page works: eight stacked cards in
/// one scroll, where the model-provider card alone runs past a screen and pushed every group below it off the
/// bottom, so "change the download channel" meant scrolling past infrastructure nobody is looking at. As a
/// layer it gets a category rail and one group on screen at a time.
///
/// What it is **not** is a modal that owns the window. The host sits on <c>ClientRoot</c>'s second row with a
/// bottom margin the same height as the status strip, which leaves two things outside the scrim on purpose:
/// the title bar, so the window is still draggable while settings is open, and the strip's download slot,
/// which is the only surface that can act on a pending app update. A full-window layer would have frozen both
/// — and the queue ruling that made the slot the update's only action surface is exactly what that would have
/// broken.
/// </summary>
public partial class MainWindow
{
    /// <summary>The one settings page this window hosts. Kept out of <see cref="_pages"/> on purpose: that
    /// dictionary is the page cache keyed by navigation destination, and this is no destination — it has no
    /// nav item, no title-bar name, and nothing in <c>NavigateTo</c> that could find it.</summary>
    private SettingsPage? _settings;
    private Control? _settingsReturnFocus;

    /// <summary>Which category the card is on. Held by the shell rather than the page because the two have
    /// different lifetimes: the page is dropped on a data-root switch (its workspace went with the old one)
    /// while the shell's answer to "where was I" survives. Not persisted — which group you were reading is a
    /// momentary decision, and a restored 模型提供商 on a machine that just changed roots would be an answer
    /// about a directory nobody is looking at.</summary>
    private string _settingsCategory = SettingsPage.DefaultCategory;

    /// <summary>The card's size envelope. It follows the window — host minus the inset, clamped — because
    /// neither alignment expresses that on its own: a centered child measures against infinity and collapses to
    /// its minimum (measured: 720x420 in a 1280x880 window), and a stretched one ignores <c>MaxWidth</c> by
    /// pinning to the cell's left edge. The floor is what a minimum-size window gets; the ceiling is what keeps
    /// a hint line from becoming a 2,500-pixel measure on a 5K display.</summary>
    private const double CardInsetX = 28;
    private const double CardInsetY = 14;
    private const double CardMinWidth = 720;
    private const double CardMinHeight = 420;
    private const double CardMaxWidth = 1180;
    private const double CardMaxHeight = 820;

    private void SyncSettingsCardSize()
    {
        var host = SettingsOverlayHost.Bounds;
        if (host.Width <= 0 || host.Height <= 0)
        {
            // Before the first layout pass there is nothing to follow, and a card sized off an empty rect would
            // be a card that never grows back.
            return;
        }

        SettingsCardFrame.Width = Math.Clamp(host.Width - CardInsetX * 2, CardMinWidth, CardMaxWidth);
        SettingsCardFrame.Height = Math.Clamp(host.Height - CardInsetY * 2, CardMinHeight, CardMaxHeight);
    }

    /// <summary>Wires the overlay's own input. Called after <c>InitializePictureViewer</c> because the three
    /// Escape handlers on this window are ordered by the guards in each of them, not by registration luck:
    /// <see cref="OnViewerKeyDown"/> and <see cref="OnInspectorExpandKeyDown"/> both yield while this layer is
    /// up, so the surface on top is the one Escape closes.</summary>
    private void InitializeSettings()
    {
        // Clicking the scrim closes. Nothing here waits to be saved — every picker commits as it changes —
        // so there is no half-finished state a click outside could destroy.
        SettingsScrim.PointerPressed += (_, e) =>
        {
            CloseSettings();
            e.Handled = true;
        };
        SettingsCloseButton.Click += (_, _) => CloseSettings();
        // The card follows the window, so a resize while it is up has to be followed rather than sampled once.
        SettingsOverlayHost.SizeChanged += (_, _) => SyncSettingsCardSize();
        AddHandler(KeyDownEvent, OnSettingsKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>Builds the page on first use. The shell's arguments are the same eight the page has always
    /// taken: it asks the shell to open folders, switch the data root and apply a theme rather than reaching
    /// around it, and <see cref="UseTheme"/> stays the only writer of the theme.</summary>
    private SettingsPage EnsureSettings()
    {
        if (_settings is not null) return _settings;
        _settings = new SettingsPage(
            _workspace, _preferencesStore, _preferences, _chat,
            OpenPath, ApplyLanguage, SwitchDataRootAsync, UseTheme,
            OpenArchivedConversation)
        {
            CategorySelected = key => _settingsCategory = key,
            PowerPolicyChanged = SyncSleep,
            FeedbackRequested = ShowFeedback,
        };
        return _settings;
    }

    private void OpenArchivedConversation(string conversationId)
    {
        CloseSettings(restoreFocus: false);
        using var batch = BeginNavigationHistoryBatch(allowArchived: true);
        if (!TryOpenConversationWithFeedback(conversationId)) return;
        RevealAssistantChat();
        batch.Commit();
    }

    /// <summary>Opens the card. <paramref name="category"/> lands it somewhere specific — what a caller that
    /// already knows which group answers its question should say so instead of dropping the reader on the
    /// first row; <c>null</c> reopens on the row they left.</summary>
    internal void OpenSettings(string? category = null, string? targetControlName = null)
    {
        if (_relocatingData) return;
        if (!SettingsOverlayHost.IsVisible)
        {
            // When launched from the command palette (either via a search result handoff or shortcut),
            // inherit the palette's original return target so closing settings restores focus to the
            // underlying shell control rather than the detached search box.
            _settingsReturnFocus = _globalSearchFocusHandoff
                ?? (GlobalSearchOverlayHost.IsVisible
                    ? _globalSearchReturnFocus
                    : FocusManager?.GetFocusedElement() as Control);
        }
        CloseGlobalSearch(restoreFocus: false);
        CloseNewWorkspace(restoreFocus: false);
        var page = EnsureSettings();
        if (SettingsPage.IsCategory(category))
        {
            _settingsCategory = category!;
        }

        page.SelectCategory(_settingsCategory);
        // The content goes on when the layer opens and comes off when it closes (see CloseSettings): the page
        // hooks UpdateService while it is attached and unhooks when it is not, so a copy left on a hidden
        // host is an invisible card that keeps repainting itself.
        SettingsHost.Content = page;
        SettingsOverlayHost.IsVisible = true;
        // Sized before the first arrange so the card never shows up at last time's rect for a frame; the
        // SizeChanged hook covers every resize that happens while it is already up.
        SyncSettingsCardSize();
        SyncWorkspaceBrowserOverlay();
        // Clear focus from any underlying composer immediately so Enter cannot send a hidden draft
        // before the settings content finishes layout, then move focus into the card once loaded.
        FocusManager?.Focus(null);
        page.FocusSettingTarget(targetControlName, SettingsCloseButton);
        // Not disabled while an operation runs: the card stays clickable and the press that cannot go through
        // answers with a sentence (HubWorkspace.RefuseIfBusy). A greyed 卸载 used to be the only way this
        // surface said "not now"; the strip says it now.
    }

    internal void CloseSettings(bool restoreFocus = true)
    {
        if (!SettingsOverlayHost.IsVisible) return;
        SettingsOverlayHost.IsVisible = false;
        SettingsHost.Content = null;
        SyncWorkspaceBrowserOverlay();

        var target = _settingsReturnFocus;
        _settingsReturnFocus = null;
        if (restoreFocus && target is not null && target.IsEffectivelyVisible)
        {
            Dispatcher.UIThread.Post(() => target.Focus(), DispatcherPriority.Input);
        }
    }

    /// <summary>The gear's whole action: lift the card, or drop the one it lifted. Toggling is what keeps the
    /// button honest for the keyboard and for anything that drives it directly — a button that only ever opens
    /// cannot undo itself. It is **not** how a person gets rid of the card: the scrim covers the rail while the
    /// card is up, and the three ways out that are reachable are Escape, the ×, and a press anywhere outside
    /// the card.</summary>
    private void ToggleSettings()
    {
        if (SettingsOverlayHost.IsVisible) CloseSettings();
        else OpenSettings();
    }

    private void OnSettingsKeyDown(object? sender, KeyEventArgs e)
    {
        if (!SettingsOverlayHost.IsVisible || GlobalSearchOverlayHost.IsVisible) return;
        if (e.Key != Key.Escape) return;

        // A ComboBox dropdown is its own top-level, so its Escape never reaches this window's route: the page
        // reports the open dropdown and this handler stays out of the way. Closing the card with a dropdown
        // open would take the card away from under a choice the reader was in the middle of making.
        if (_settings?.HasOpenDropDown == true) return;

        CloseSettings();
        e.Handled = true;
    }
}
