using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AxmolHub;

/// <summary>
/// Shell host for the WeChat-style right-edge slide-out chat details drawer. Hosted inside
/// <c>ShellRoot</c> column 1 (the chat area) so it always emerges from and aligns to the chat
/// area's right boundary — flush with the window edge or the Inspector divider — without
/// affecting <c>ClientRoot</c> overlay stacking order.
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan ChatDetailsCloseDuration = TimeSpan.FromMilliseconds(195);

    private bool _chatDetailsOpen;
    private int _chatDetailsTransitionVersion;
    private string? _chatDetailsSessionId;

    private void InitializeChatDetails()
    {
        ChatDetailsDrawer.Bind(_chat);
        ChatDetailsToggle.Click += (_, _) => ToggleChatDetailsDrawer();
        ShellRoot.AddHandler(PointerPressedEvent, OnChatDetailsOutsidePointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnChatDetailsKeyDown, RoutingStrategies.Tunnel);

        foreach (var overlay in new Control[]
                 {
                     SettingsOverlayHost,
                     GlobalSearchOverlayHost,
                     NewWorkspaceOverlayHost,
                     PictureViewerHost,
                     DeleteOverlayHost,
                 })
        {
            overlay.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && overlay.IsVisible)
                    CloseChatDetailsDrawer(animate: false);
            };
        }
    }

    private void SyncChatDetailsForActiveConversation()
    {
        if (!_chatDetailsOpen) return;
        var activeId = _chat.ActiveConversation?.Id;
        if (string.Equals(activeId, _chatDetailsSessionId, StringComparison.Ordinal)) return;

        // Creating a group member from an empty session materializes the conversation in place; keep the drawer open.
        if (_chatDetailsSessionId is null && activeId is not null && ChatDetailsDrawer.IsSavingMember)
        {
            _chatDetailsSessionId = activeId;
            return;
        }

        CloseChatDetailsDrawer(animate: false);
    }

    private void ToggleChatDetailsDrawer()
    {
        if (_chatDetailsOpen)
        {
            CloseChatDetailsDrawer();
            return;
        }
        OpenChatDetailsDrawer();
    }

    private void OpenChatDetailsDrawer()
    {
        if (_chatDetailsOpen || _currentKey != "Assistant" || !ChatDetailsToggle.IsVisible) return;
        TaskPopup.IsOpen = false;
        ChatDetailsDrawer.RefreshAndShowOverview();
        _chatDetailsOpen = true;
        _chatDetailsSessionId = _chat.ActiveConversation?.Id;
        ChatDetailsToggle.Classes.Set("selected", true);
        ChatDetailsBackdrop.IsHitTestVisible = true;
        ChatDetailsDrawerFrame.IsHitTestVisible = true;
        var version = ++_chatDetailsTransitionVersion;

        if (!ChatDetailsDrawerHost.IsVisible)
        {
            ChatDetailsDrawerHost.Classes.Remove("drawer-open");
            ChatDetailsDrawerHost.IsVisible = true;
            // Trigger the slide-in transition on the next render tick so the off-screen start transform commits first.
            Dispatcher.UIThread.Post(() =>
            {
                if (_chatDetailsTransitionVersion == version)
                    ChatDetailsDrawerHost.Classes.Add("drawer-open");
            }, DispatcherPriority.Render);
        }
        else
        {
            // Re-open smoothly from the current slide position when clicked mid-close.
            ChatDetailsDrawerHost.Classes.Add("drawer-open");
        }
    }

    private void CloseChatDetailsDrawer(bool animate = true)
    {
        if (!_chatDetailsOpen && !ChatDetailsDrawerHost.IsVisible) return;
        if (_chatDetailsOpen) ChatDetailsDrawer.CommitPendingEdits();
        if (ChatDetailsDrawerHost.IsKeyboardFocusWithin)
            FocusManager?.Focus(null);

        _chatDetailsOpen = false;
        _chatDetailsSessionId = null;
        ChatDetailsToggle.Classes.Set("selected", false);
        ChatDetailsBackdrop.IsHitTestVisible = false;
        ChatDetailsDrawerFrame.IsHitTestVisible = false;
        var version = ++_chatDetailsTransitionVersion;
        ChatDetailsDrawerHost.Classes.Remove("drawer-open");

        if (!animate)
        {
            ChatDetailsDrawerHost.IsVisible = false;
            return;
        }

        DispatcherTimer.RunOnce(() =>
        {
            if (_chatDetailsTransitionVersion == version)
                ChatDetailsDrawerHost.IsVisible = false;
        }, ChatDetailsCloseDuration);
    }

    private static bool IsInside(Visual source, Visual container)
        => ReferenceEquals(source, container) || container.IsVisualAncestorOf(source);

    private void OnChatDetailsOutsidePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_chatDetailsOpen || e.Source is not Visual source) return;
        if (IsInside(source, ChatDetailsDrawerFrame)) return;
        // Let the toggle button's own Click handler close the drawer without double-toggling.
        if (IsInside(source, ChatDetailsToggle)) return;

        var inBackdrop = ReferenceEquals(source, ChatDetailsBackdrop);
        CloseChatDetailsDrawer();
        // Swallow clicks on the chat backdrop so dismissing never triggers underlying messages or controls,
        // while letting clicks on the sidebar, title bar, or Inspector proceed in one click.
        if (inBackdrop) e.Handled = true;
    }

    private void OnChatDetailsKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_chatDetailsOpen || e.Key != Key.Escape) return;
        if (!ChatDetailsDrawer.HandleEscape())
            CloseChatDetailsDrawer();
        e.Handled = true;
    }
}
