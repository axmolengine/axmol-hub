using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// Shell-wide back/forward history across top-level pages and AI assistant conversations.
/// </summary>
public partial class MainWindow
{
    private readonly NavigationHistory _navigationHistory = new();
    private int _navigationHistoryBatchDepth;
    private bool _navigationHistoryBatchAllowArchived;
    private bool _replayingNavigationHistory;

    private readonly struct NavigationHistoryBatchScope(MainWindow owner) : IDisposable
    {
        public void Dispose() => owner.EndNavigationHistoryBatch();
    }

    private void InitializeNavigationHistory()
    {
        NavigateBackButton.Click += (_, _) => TryNavigateBack();
        NavigateForwardButton.Click += (_, _) => TryNavigateForward();
        AddHandler(KeyDownEvent, OnNavigationHistoryKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnNavigationHistoryPointerPressed, RoutingStrategies.Tunnel);
        SyncNavigationHistoryChrome();
    }

    private NavigationHistoryBatchScope BeginNavigationHistoryBatch(bool allowArchived = false)
    {
        _navigationHistoryBatchDepth++;
        _navigationHistoryBatchAllowArchived |= allowArchived;
        return new NavigationHistoryBatchScope(this);
    }

    private void EndNavigationHistoryBatch()
    {
        if (_navigationHistoryBatchDepth == 0) return;
        _navigationHistoryBatchDepth--;
        if (_navigationHistoryBatchDepth > 0) return;

        var allowArchived = _navigationHistoryBatchAllowArchived;
        _navigationHistoryBatchAllowArchived = false;
        if (!_replayingNavigationHistory)
            RecordCurrentNavigationLocation(allowArchived);
    }

    private void RecordCurrentNavigationLocation(bool allowArchived = false)
    {
        if (_replayingNavigationHistory
            || _navigationHistoryBatchDepth > 0
            || string.IsNullOrEmpty(_currentKey))
        {
            return;
        }

        var active = _currentKey == "Assistant" ? _chat.ActiveConversation : null;
        var allowArchivedEntry = allowArchived || active?.Archived == true;
        _navigationHistory.Record(NavigationLocation.ForPage(_currentKey, active?.Id, allowArchivedEntry));
        SyncNavigationHistoryChrome();
    }

    private void OnChatNavigationStateChanged()
    {
        if (_currentKey == "Assistant")
            RecordCurrentNavigationLocation();
        SyncNavigationHistoryChrome();
    }

    private void ResetNavigationHistory()
    {
        _navigationHistory.Clear();
        SyncNavigationHistoryChrome();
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

    private bool IsNavigationLocationValid(NavigationLocation location)
    {
        if (location.IsAssistant)
        {
            if (!NavigationViews.ShowsAssistant(_preferences.NavigationView))
                return false;
            if (location.ConversationId is null)
                return _chat.ActiveConversation is null;
            return _chat.CanNavigateToConversation(location.ConversationId, location.AllowArchived);
        }

        return NavigationViews.ShowsWorkbench(_preferences.NavigationView);
    }

    internal bool TryNavigateBack() => StepNavigationHistory(forward: false);

    internal bool TryNavigateForward() => StepNavigationHistory(forward: true);

    private bool StepNavigationHistory(bool forward)
    {
        if (!CanRunNavigationHistoryFromButton) return false;

        bool moved;
        _replayingNavigationHistory = true;
        try
        {
            moved = forward
                ? _navigationHistory.TryGoForward(IsNavigationLocationValid, ApplyNavigationLocation)
                : _navigationHistory.TryGoBack(IsNavigationLocationValid, ApplyNavigationLocation);
        }
        finally
        {
            _replayingNavigationHistory = false;
        }

        SyncNavigationHistoryChrome();
        return moved;
    }

    private bool ApplyNavigationLocation(NavigationLocation target)
    {
        if (target.IsAssistant)
        {
            RestoreInspector();
            if (target.ConversationId is { Length: > 0 } id
                && !string.Equals(_chat.ActiveConversation?.Id, id, StringComparison.Ordinal))
            {
                if (_chat.OpenConversation(id) is null)
                    return false;
            }
            NavigateTo("Assistant");
            return true;
        }

        NavigateTo(target.PageKey);
        return true;
    }

    private void SyncNavigationHistoryChrome()
    {
        if (NavigateBackButton is null || NavigateForwardButton is null) return;

        var canStep = !_relocatingData;
        NavigateBackButton.IsEnabled = canStep && _navigationHistory.CanGoBack(IsNavigationLocationValid);
        NavigateForwardButton.IsEnabled = canStep && _navigationHistory.CanGoForward(IsNavigationLocationValid);

        var backShortcut = OperatingSystem.IsMacOS() ? "⌘[" : "Alt+←";
        var forwardShortcut = OperatingSystem.IsMacOS() ? "⌘]" : "Alt+→";
        ToolTip.SetTip(NavigateBackButton, string.Format(
            CultureInfo.CurrentCulture, HubStrings.Get("NavigateBackTip"), backShortcut));
        ToolTip.SetTip(NavigateForwardButton, string.Format(
            CultureInfo.CurrentCulture, HubStrings.Get("NavigateForwardTip"), forwardShortcut));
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
