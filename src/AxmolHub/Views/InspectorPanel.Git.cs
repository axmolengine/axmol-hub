using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AxmolHub.Core;

namespace AxmolHub;

internal enum WorkspaceGitAction
{
    Stage, Unstage, StageAll, UnstageAll, DiscardFile,
    Commit, Push, CommitPush, Pull, Fetch,
    CreateBranch, CheckoutRef, UndoLastCommit, AuthorizeGitHub,
}

internal sealed record WorkspaceGitRequest(
    string Workspace, string Root, string Branch, WorkspaceGitAction Action,
    string Title, GitStatusEntry? Entry, GitPushTarget? PushTarget = null,
    string? ExpectedSourceOid = null, string? Body = null, bool StageAll = false,
    bool UseRecycleBin = true, GitRefKind RefKind = GitRefKind.LocalBranch,
    bool Detach = false, string? BaseRef = null);

internal sealed partial class InspectorPanel
{
    internal Action<WorkspaceGitRequest>? GitRequested { get; set; }
    internal Func<string, bool, Task<IReadOnlyList<GitRefInfo>>>? ReadGitRefs { get; set; }
    internal Func<string, Task<IReadOnlyList<GitRemoteInfo>>>? ReadGitRemotes { get; set; }
    internal Action<PalettePickerOptions>? OpenPalettePicker { get; set; }
    internal Action<UserFeedback>? FeedbackRequested { get; set; }
    internal Func<string, bool> OpenUrl { get; set; } = UrlLauncher.TryOpen;
    internal Func<string?>? SuggestedTitle { get; set; }
    internal Func<Control?>? GitTitleResizeHandle { get; set; }

    private readonly Dictionary<(string, string?), string> _gitDrafts = [];
    private readonly Dictionary<(string, string?), string> _gitBodyDrafts = [];
    private readonly HashSet<(string, string?)> _pendingPush = [];
    private readonly Dictionary<(string, string?), string?> _usedSuggestion = [];

    internal void GitFinished(WorkspaceGitRequest request, TaskQueue.Item item, bool committed)
    {
        var key = (request.Root, request.Branch);
        if (committed)
        {
            if (_gitDrafts.GetValueOrDefault(key) == request.Title) _gitDrafts.Remove(key);
            if (_gitBodyDrafts.GetValueOrDefault(key) == (request.Body ?? "")) _gitBodyDrafts.Remove(key);
        }
        if (committed && item.State == TaskQueue.Phase.Failed) _pendingPush.Add(key);
        else if (item.State == TaskQueue.Phase.Done && request.Action is WorkspaceGitAction.Push or WorkspaceGitAction.CommitPush)
            _pendingPush.Remove(key);

        // A failed push can still leave a new local commit. Don't wait for the worktree scan.
        if (_workspaceRoot == request.Workspace && _historyHost.IsVisible && request.Action is
            WorkspaceGitAction.Commit or WorkspaceGitAction.CommitPush or WorkspaceGitAction.Push or
            WorkspaceGitAction.Pull or WorkspaceGitAction.Fetch or WorkspaceGitAction.CreateBranch or
            WorkspaceGitAction.CheckoutRef or WorkspaceGitAction.UndoLastCommit)
            ReloadHistory();
    }

    private bool TryCurrentState(GitRepositoryState state, out GitRepositoryState current)
    {
        if (_repository is { IsReadable: true } repo && repo.Root == state.Root && repo.Branch == state.Branch)
        {
            current = repo;
            return true;
        }
        current = state;
        return false;
    }

    private void RequestGit(GitRepositoryState state, WorkspaceGitAction action, GitStatusEntry? entry = null,
        string? title = null, string? body = null, bool stageAll = false, bool useRecycleBin = true,
        GitRefKind refKind = GitRefKind.LocalBranch, bool detach = false, string? baseRef = null)
    {
        if (!TryCurrentState(state, out var current) || _workspaceRoot is null || current.Root is null || current.Branch is null) return;
        GitRequested?.Invoke(new(_workspaceRoot, current.Root, current.Branch, action, title ?? "", entry,
            current.PushTarget, Body: body, StageAll: stageAll, UseRecycleBin: useRecycleBin,
            RefKind: refKind, Detach: detach, BaseRef: baseRef));
    }

    private readonly Grid _gitHeader = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(8, 0, 8, 4), ColumnSpacing = 6 };
    private readonly TextBlock _gitBranch = Themed(new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Classes = { "inspector-note" } }, "Hub.TextSecondary");
    private readonly Button _gitBranchButton = new() { Name = "GitBranchButton", Classes = { "git-branch-trigger" }, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    private readonly Avalonia.Controls.Shapes.Path _gitBranchCaret = Caret();
    private readonly Button _gitButton = new() { Classes = { "inspector-jump" }, Name = "GitMenuButton", MinHeight = 22, MinWidth = 32, VerticalAlignment = VerticalAlignment.Center };
    private readonly Flyout _gitTitleFlyout = new() { Placement = PlacementMode.BottomEdgeAlignedRight, VerticalOffset = 6, FlyoutPresenterClasses = { "git-title" } };

    private void SyncGitHeaderInteractive(GitRepositoryState? state)
    {
        var enabled = GitRequested is not null && state is { IsReadable: true, Root.Length: > 0 };
        _gitBranchButton.IsEnabled = enabled;
        _gitBranchCaret.IsVisible = enabled;
        _gitButton.IsVisible = GitRequested is not null;
    }

    private Control BuildGitHeader()
    {
        _gitTitleFlyout.Opening += (_, _) => SyncGitTitleWidth();
        _gitTitleFlyout.Opened += (_, _) => _gitHeader.SizeChanged += OnGitHeaderSizeChanged;
        _gitTitleFlyout.Closed += (_, _) => _gitHeader.SizeChanged -= OnGitHeaderSizeChanged;

        var branchInner = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var branchIcon = HubActionIcon.Create("Hub.Icon.Branch");
        branchIcon.Width = branchIcon.Height = 10;
        branchIcon.VerticalAlignment = VerticalAlignment.Center;
        branchInner.Children.Add(branchIcon);
        Grid.SetColumn(_gitBranch, 1);
        branchInner.Children.Add(_gitBranch);
        _gitBranchCaret.Width = 7;
        _gitBranchCaret.Height = 3.5;
        Grid.SetColumn(_gitBranchCaret, 2);
        branchInner.Children.Add(_gitBranchCaret);
        _gitBranchButton.Content = branchInner;
        ToolTip.SetTip(_gitBranchButton, HubStrings.Get("GitBranchSwitchTip"));
        _gitBranchButton.Click += (_, _) =>
        {
            if (_repository is not { IsReadable: true, Root.Length: > 0 } state) return;
            if (NotifyIfGitBusy()) return;
            OpenCheckoutPalette(state);
        };
        _gitHeader.Children.Add(_gitBranchButton);

        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        label.Children.Add(new TextBlock { Text = "Git", Classes = { "inspector-jump" } });
        var caret = Caret();
        caret.Width = 7;
        caret.Height = 3.5;
        label.Children.Add(caret);
        _gitButton.Content = label;
        Grid.SetColumn(_gitButton, 1);
        _gitHeader.Children.Add(_gitButton);

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        FlyoutBase.SetAttachedFlyout(_gitButton, menu);
        _gitButton.Click += async (_, _) =>
        {
            if (menu.IsOpen) { menu.Hide(); return; }
            if (_repository is not { Root: { } root } state) return;
            await OpenGitMenuAsync(menu, state, root);
        };
        return _gitHeader;
    }

    private bool NotifyIfGitBusy()
    {
        if (TaskQueue.Instance.ActiveMutating is not { } busy) return false;
        FeedbackRequested?.Invoke(UserFeedback.Warning(string.Format(HubStrings.Get("GitWriteBusy"), busy.TitleWithPhase), "git-busy"));
        return true;
    }

    private async Task OpenGitMenuAsync(MenuFlyout menu, GitRepositoryState state, string root)
    {
        menu.Items.Clear();
        var busy = TaskQueue.Instance.ActiveMutating;
        var detached = state.Branch is null or "HEAD (no branch)";
        var busyTip = busy is not null ? string.Format(HubStrings.Get("GitWriteBusy"), busy.Title) : null;
        var blocked = busyTip ?? (detached ? HubStrings.Get("CommitSummaryBranchUnavailable") : null);
        var hasStaged = state.Entries.Any(e => e.IndexState is not (" " or "?"));
        var hasUnstaged = state.Entries.Any(e => e.WorktreeState != " ");
        var hasAnyChanges = state.Entries.Count > 0;
        var retry = _pendingPush.Contains((root, state.Branch)) && state.CanPush;

        void Add(string key, string header, bool enabled, string? reason, bool requireBranch, Action click)
        {
            var choice = new MenuItem { Header = header, Tag = key, IsEnabled = enabled && (requireBranch ? blocked is null : busy is null) };
            if (!choice.IsEnabled) ToolTip.SetTip(choice, (requireBranch ? blocked : busyTip) ?? reason);
            choice.Click += (_, _) => { menu.Hide(); click(); };
            menu.Items.Add(choice);
        }

        // Index changes
        Add("GitStageAll", HubStrings.Get("GitStageAll"), hasUnstaged, null, true, () => RequestGit(state, WorkspaceGitAction.StageAll));
        Add("GitUnstageAll", HubStrings.Get("GitUnstageAll"), hasStaged, null, true, () => RequestGit(state, WorkspaceGitAction.UnstageAll));
        menu.Items.Add(new Separator());

        // Commit and sync
        var noChanges = !hasAnyChanges ? HubStrings.Get("GitCommitNothingToCommit") : null;
        var noUpstream = state.PushTarget is null ? HubStrings.Get("PushSummaryUpstreamUnavailable") : null;
        Add("GitPull", HubStrings.Get("GitPull"), state.HasUpstream, HubStrings.Get("GitPullNoUpstream"), true,
            () => RequestGit(state, WorkspaceGitAction.Pull));
        Add("CommitSummaryAction", HubStrings.Get("CommitSummaryAction") + "…", hasAnyChanges, noChanges, true,
            () => Dispatcher.UIThread.Post(() => OpenCommitFlyout(state)));
        var pushKey = retry ? "GitRetryPush" : "PushSummaryAction";
        var pushLabel = HubStrings.Get(pushKey) + (state.PushTarget is { } pt ? " → " + pt.Display : "");
        Add(pushKey, pushLabel, state.CanPush, noUpstream ?? HubStrings.Get("PushSummaryNothingToPush"), true,
            () => RequestGit(state, WorkspaceGitAction.Push));
        Add("GitUndoLastCommit", HubStrings.Get("GitUndoLastCommit") + "…", state.Ahead > 0 && !detached,
            HubStrings.Get("GitUndoCommitNotAhead"), true, () => _ = ConfirmUndoLastCommitAsync(state));
        menu.Items.Add(new Separator());

        // Remote & checkout
        var remoteMenu = new MenuItem { Header = HubStrings.Get("GitRemoteMenu"), Tag = "GitRemoteMenu", IsEnabled = false };
        menu.Items.Add(remoteMenu);
        Add("GitCheckoutTo", HubStrings.Get("GitCheckoutTo") + "…", true, null, false, () => OpenCheckoutPalette(state));
        var historyItem = new MenuItem { Header = HubStrings.Get("GitViewHistory"), Tag = "GitHistory", IsEnabled = state.IsReadable };
        historyItem.Click += (_, _) => { menu.Hide(); SetScope(GitReviewScope.History); };
        menu.Items.Add(historyItem);
        menu.ShowAt(_gitButton);

        if (ReadGitRemotes is not { } readRemotes) return;
        var remotes = await readRemotes(root);
        // Items.Contains guards against a later click rebuilding the menu without aborting on transient popup dismissal.
        if (!menu.Items.Contains(remoteMenu)) return;
        if (remotes.Count == 0) { ToolTip.SetTip(remoteMenu, HubStrings.Get("GitRemoteNone")); return; }
        var fetchItem = new MenuItem { Header = HubStrings.Get("GitFetch"), Tag = "GitFetch", IsEnabled = busy is null };
        if (!fetchItem.IsEnabled) ToolTip.SetTip(fetchItem, busyTip);
        fetchItem.Click += (_, _) => { menu.Hide(); RequestGit(state, WorkspaceGitAction.Fetch); };
        remoteMenu.Items.Add(fetchItem);
        remoteMenu.Items.Add(new Separator());
        for (var i = 0; i < remotes.Count; i++)
        {
            if (i > 0) remoteMenu.Items.Add(new Separator());
            var remote = remotes[i];
            var copyItem = new MenuItem { Header = string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitRemoteCopyUrlFormat"), remote.Name), Tag = $"GitRemoteCopy:{remote.Name}" };
            ToolTip.SetTip(copyItem, remote.FetchUrl);
            copyItem.Click += async (_, _) =>
            {
                menu.Hide();
                await CopyToClipboardAsync(remote.FetchUrl, string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitRemoteUrlCopiedFormat"), remote.Name), "git-remote-copied");
            };
            remoteMenu.Items.Add(copyItem);

            var openItem = new MenuItem { Header = string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitRemoteOpenUrlFormat"), remote.Name), Tag = $"GitRemoteOpen:{remote.Name}", IsEnabled = remote.WebUrl is not null };
            ToolTip.SetTip(openItem, remote.WebUrl ?? HubStrings.Get("GitRemoteOpenUnsupported"));
            openItem.Click += (_, _) =>
            {
                menu.Hide();
                if (remote.WebUrl is { } url && !OpenUrl(url))
                    FeedbackRequested?.Invoke(UserFeedback.Warning(HubStrings.Get("GitRemoteOpenFailed"), "git-remote-open-failed"));
            };
            remoteMenu.Items.Add(openItem);
        }
        ToolTip.SetTip(remoteMenu, null);
        remoteMenu.IsEnabled = true;
    }

    private async Task CopyToClipboardAsync(string text, string successMessage, string feedbackKey)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await ChatMessageClipboard.SetTextAsync(clipboard, text);
            FeedbackRequested?.Invoke(UserFeedback.Success(successMessage, feedbackKey));
        }
        catch (Exception) { /* Clipboard errors leave state unchanged. */ }
    }

    private void OnGitHeaderSizeChanged(object? sender, SizeChangedEventArgs e) { if (e.WidthChanged) SyncGitTitleWidth(); }
    private void SyncGitTitleWidth() { if (_gitTitleFlyout.Popup.Child is { } presenter) presenter.Width = Math.Clamp(_gitHeader.Bounds.Width, 300, 480); }

    private void ShowGitFlyout(Control content, TextBox focusTarget, Action? afterFocus = null)
    {
        _gitTitleFlyout.Content = content;
        _gitTitleFlyout.OverlayInputPassThroughElement = GitTitleResizeHandle?.Invoke();
        _gitTitleFlyout.ShowAt(_gitButton);
        Dispatcher.UIThread.Post(() =>
        {
            if (_gitTitleFlyout.IsOpen && ReferenceEquals(_gitTitleFlyout.Content, content))
            {
                focusTarget.Focus();
                afterFocus?.Invoke();
            }
        }, DispatcherPriority.Input);
    }

    private void AttachFlyoutKeys(TextBox box, bool allowPlainEnter, Action submit)
    {
        var submitMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (!string.IsNullOrEmpty(box.FindDescendantOfType<TextPresenter>()?.PreeditText)) return;
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; _gitTitleFlyout.Hide(); }
            else if (e.Key == Key.Enter && (e.KeyModifiers == submitMod || (allowPlainEnter && e.KeyModifiers == KeyModifiers.None)))
            {
                e.Handled = true;
                submit();
            }
        }, RoutingStrategies.Tunnel);
    }

    private void OpenCommitFlyout(GitRepositoryState state)
    {
        if (!TryCurrentState(state, out var snapshot) || snapshot.Entries.Count == 0 || !_gitHeader.IsEffectivelyVisible) return;
        state = snapshot;
        var key = (state.Root!, state.Branch);
        var stagedCount = state.Entries.Count(e => e.IndexState is not (" " or "?"));
        var suggestion = SuggestedTitle?.Invoke();
        var hasDraft = _gitDrafts.ContainsKey(key);
        var draftTitle = _gitDrafts.GetValueOrDefault(key) ?? (suggestion == _usedSuggestion.GetValueOrDefault(key) ? "" : suggestion ?? "");
        var isSuggestion = !hasDraft && !string.IsNullOrEmpty(draftTitle);

        var title = new TextBox { Name = "GitCommitTitleBox", Classes = { "git-title" }, PlaceholderText = HubStrings.Get("GitCommitMessage"), MaxLength = 120, Text = draftTitle };
        var titleCounter = new TextBlock { FontSize = 11, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        titleRow.Children.Add(title);
        Grid.SetColumn(titleCounter, 1);
        titleRow.Children.Add(titleCounter);

        var divider = new Border { Height = 1, Margin = new Thickness(8, 0) };
        divider.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
        var body = new TextBox
        {
            Name = "GitCommitBodyBox", Classes = { "git-body" }, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            PlaceholderText = string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitCommitBodyPlaceholder"), OperatingSystem.IsMacOS() ? "⌘" : "Ctrl"),
            Text = _gitBodyDrafts.GetValueOrDefault(key) ?? "",
        };

        var editorStack = new StackPanel { Spacing = 0 };
        editorStack.Children.Add(titleRow);
        editorStack.Children.Add(divider);
        editorStack.Children.Add(body);
        var editorCard = new Border { Classes = { "git-commit-editor" }, Child = editorStack };

        var footerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10, Margin = new Thickness(0, 2, 0, 0) };
        CheckBox? stageAllBox = null;
        if (stagedCount > 0)
        {
            var summaryText = string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitCommitStagedSummaryFormat"), stagedCount);
            var summary = Themed(new TextBlock { Text = summaryText, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }, "Hub.TextSecondary");
            ToolTip.SetTip(summary, summaryText);
            footerRow.Children.Add(summary);
        }
        else
        {
            stageAllBox = new CheckBox
            {
                Classes = { "git-stage-all" },
                IsChecked = true,
                Content = new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitCommitStageAllOptionFormat"), state.Entries.Count), TextWrapping = TextWrapping.Wrap },
            };
            footerRow.Children.Add(stageAllBox);
        }

        var commitButton = new Button { Tag = "GitCommitSubmit", Classes = { "git-submit", "primary" }, Content = HubStrings.Get("CommitSummaryAction") };
        Button? commitPushButton = state.PushTarget is not null
            ? new Button { Tag = "GitCommitPushSubmit", Classes = { "git-submit" }, Content = HubStrings.Get("CommitPushSummaryAction") }
            : null;
        if (commitPushButton is not null) ToolTip.SetTip(commitPushButton, HubStrings.Get("CommitPushSummaryAction") + " → " + state.PushTarget!.Display);

        var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        actionsRow.Children.Add(commitButton);
        if (commitPushButton is not null) actionsRow.Children.Add(commitPushButton);
        Grid.SetColumn(actionsRow, 1);
        footerRow.Children.Add(actionsRow);

        var container = new StackPanel { Spacing = 8 };
        container.Children.Add(editorCard);
        container.Children.Add(footerRow);

        string? counterBrush = null;
        void SyncTitleCounter()
        {
            var len = title.Text?.Length ?? 0;
            if (len <= 72) { titleCounter.IsVisible = false; return; }
            titleCounter.Text = $"{len}/120";
            var brush = len >= 110 ? "Hub.WarningText" : "Hub.TextTertiary";
            if (counterBrush != brush)
            {
                counterBrush = brush;
                titleCounter.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brush));
            }
            titleCounter.IsVisible = true;
        }
        bool CanSubmit() => CommitSummary.IsWellFormedTitle(title.Text) && (stagedCount > 0 || stageAllBox?.IsChecked == true);
        void SyncEnabled()
        {
            var valid = CanSubmit();
            commitButton.IsEnabled = valid;
            if (commitPushButton is not null) commitPushButton.IsEnabled = valid;
            if (stageAllBox is not null) ToolTip.SetTip(stageAllBox, stageAllBox.IsChecked == true ? null : HubStrings.Get("GitCommitStageAllRequiredTip"));
        }
        title.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { _gitDrafts[key] = title.Text ?? ""; SyncTitleCounter(); SyncEnabled(); } };
        body.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) _gitBodyDrafts[key] = body.Text ?? ""; };
        if (stageAllBox is not null) stageAllBox.IsCheckedChanged += (_, _) => SyncEnabled();
        SyncTitleCounter();
        SyncEnabled();

        void Confirm(WorkspaceGitAction chosen)
        {
            if (!_gitTitleFlyout.IsOpen || !CanSubmit()) return;
            var stageAll = stagedCount == 0 && stageAllBox?.IsChecked == true;
            _gitTitleFlyout.Hide();
            if (!TryCurrentState(state, out var current)) return;
            _usedSuggestion[key] = suggestion;
            if (chosen == WorkspaceGitAction.CommitPush && current.PushTarget != state.PushTarget) return;
            RequestGit(current, chosen, title: title.Text, body: string.IsNullOrWhiteSpace(body.Text) ? null : body.Text, stageAll: stageAll);
        }

        commitButton.Click += (_, _) => Confirm(WorkspaceGitAction.Commit);
        if (commitPushButton is not null) commitPushButton.Click += (_, _) => Confirm(WorkspaceGitAction.CommitPush);
        AttachFlyoutKeys(title, allowPlainEnter: true, () => Confirm(WorkspaceGitAction.Commit));
        AttachFlyoutKeys(body, allowPlainEnter: false, () => Confirm(WorkspaceGitAction.Commit));
        ShowGitFlyout(container, title, () =>
        {
            if (isSuggestion) title.SelectAll();
            else title.CaretIndex = title.Text?.Length ?? 0;
        });
    }

    private void ShowPalette(PalettePickerOptions options)
    {
        if (OpenPalettePicker is { } open) open(options);
        else if (TopLevel.GetTopLevel(this) is MainWindow window) window.OpenPalettePicker(options);
    }

    private static GlobalSearchItem PaletteAction(string id, string icon, string title, Action execute, bool keepOpen = false)
        => new(id, GlobalSearchGroupKind.GitActions, GlobalSearchVisualKind.Icon, icon, title, null, null, [],
            ShowWhenEmpty: true, BasePriority: 0, Execute: execute, KeepOpenOnExecute: keepOpen);

    private static IReadOnlyList<GlobalSearchGroup> BuildRefGroups(
        IReadOnlyList<GitRefInfo> refs, string query, string idPrefix, Func<GitRefInfo, bool> isMarked,
        Action<GitRefInfo> onPick, bool keepOpenOnPick = false, bool excludeCurrentLocal = false,
        string? pinnedRef = null, IReadOnlyList<GlobalSearchItem>? leadingActions = null)
    {
        var trimmed = query.Trim();
        bool Matches(GitRefInfo r) => trimmed.Length == 0
            || r.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || r.ShortOid.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || r.Author?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) == true
            || r.Subject?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) == true;

        GlobalSearchItem ToItem(GitRefInfo r, GlobalSearchGroupKind groupKind)
        {
            var time = r.CommittedAt is { } at ? FormatGitRelativeTime(at) : null;
            var secondary = isMarked(r)
                ? (time is null ? HubStrings.Get("GitCurrentBranchBadge") : time + " · " + HubStrings.Get("GitCurrentBranchBadge"))
                : time;
            var parts = new[] { r.Author, r.ShortOid, r.Subject }.Where(s => !string.IsNullOrEmpty(s)).ToArray();
            return new(idPrefix + r.FullName, groupKind, GlobalSearchVisualKind.Icon,
                r.Kind == GitRefKind.Tag ? "Hub.Icon.Tag" : "Hub.Icon.Branch",
                r.Name, secondary, null, [], ShowWhenEmpty: true, BasePriority: 0,
                Execute: () => onPick(r), Snippet: parts.Length > 0 ? string.Join(" · ", parts) : null,
                KeepOpenOnExecute: keepOpenOnPick);
        }

        var groups = new List<GlobalSearchGroup>();
        var topItems = new List<GlobalSearchItem>();
        if (leadingActions is { Count: > 0 }) topItems.AddRange(leadingActions);

        var filtered = refs.Where(r => !(excludeCurrentLocal && r.Kind == GitRefKind.LocalBranch && r.IsCurrent) && Matches(r)).ToList();
        GitRefInfo? pinned = null;
        if (pinnedRef is { Length: > 0 })
        {
            pinned = filtered.FirstOrDefault(r => string.Equals(r.Name, pinnedRef, StringComparison.Ordinal));
            if (pinned is not null)
            {
                topItems.Add(ToItem(pinned, GlobalSearchGroupKind.GitActions));
                filtered.Remove(pinned);
            }
        }
        if (topItems.Count > 0) groups.Add(new(GlobalSearchGroupKind.GitActions, "", topItems));

        void AddKind(GitRefKind kind, GlobalSearchGroupKind groupKind, string labelKey, bool currentFirst = false)
        {
            var items = filtered.Where(r => r.Kind == kind);
            if (currentFirst) items = items.OrderByDescending(r => r.IsCurrent);
            var list = items.Select(r => ToItem(r, groupKind)).ToList();
            if (list.Count > 0) groups.Add(new(groupKind, HubStrings.Get(labelKey), list));
        }

        AddKind(GitRefKind.LocalBranch, GlobalSearchGroupKind.GitLocalBranches, "GitGroupLocalBranches", currentFirst: true);
        AddKind(GitRefKind.RemoteBranch, GlobalSearchGroupKind.GitRemoteBranches, "GitGroupRemoteBranches");
        AddKind(GitRefKind.Tag, GlobalSearchGroupKind.GitTags, "GitGroupTags");
        return groups;
    }

    private PalettePickerOptions CreateRefPicker(
        string root, string placeholder, string readingKey, Func<string, bool, IReadOnlyList<GitRefInfo>, IReadOnlyList<GlobalSearchGroup>> build,
        Func<string, bool>? onBack = null)
    {
        IReadOnlyList<GitRefInfo>? cached = null;
        Task<IReadOnlyList<GitRefInfo>>? loadTask = null;
        return new(
            placeholder,
            query => cached is not null
                ? new(build(query, true, cached), new HashSet<string>(), false, false, null, null)
                : new(build(query, false, []), new HashSet<string>(), ReadGitRefs is not null, false, null, HubStrings.Get(readingKey)),
            QueryAsync: async (query, _) =>
            {
                if (cached is null && ReadGitRefs is { } read) cached = await (loadTask ??= read(root, true));
                return new(null, build(query, true, cached ?? []));
            },
            HandleBackspaceWhenEmpty: onBack);
    }

    private void OpenCreateBranchFromRef(GitRepositoryState state, string? baseRef, string? displayRef = null, Action? onBack = null)
    {
        if (!TryCurrentState(state, out var current)) return;
        var label = displayRef ?? baseRef;
        ShowPalette(new(
            HubStrings.Get("GitNewBranchNamePlaceholder"),
            query =>
            {
                var trimmed = query.Trim();
                if (trimmed.Length == 0)
                {
                    return onBack is null
                        ? new([], new HashSet<string>(), false, false, null, null)
                        : new([new(GlobalSearchGroupKind.GitActions, "", [PaletteAction("git:back-to-refs", "Hub.Icon.Back", HubStrings.Get("GitBackToRefs"), onBack, keepOpen: true)])], new HashSet<string>(), false, false, null, null);
                }
                var caption = label is { Length: > 0 }
                    ? string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitCreateBranchFromConfirmFormat"), trimmed, label)
                    : string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitCreateBranchConfirmFormat"), trimmed);
                var item = PaletteAction("git:create-confirm", "Hub.Icon.Plus", caption,
                    () => RequestGit(current, WorkspaceGitAction.CreateBranch, title: trimmed, baseRef: baseRef));
                return new([new(GlobalSearchGroupKind.GitActions, "", [item])], new HashSet<string>(), false, false, null, null);
            },
            HandleBackspaceWhenEmpty: onBack is null ? null : _ => { onBack(); return true; }));
    }

    private void OpenCheckoutPalette(GitRepositoryState state)
    {
        if (!TryCurrentState(state, out var initial) || initial.Root is not { Length: > 0 } root) return;
        state = initial;

        void ShowStep1() => ShowPalette(BuildCheckoutRefStep(HubStrings.Get("GitCheckoutPlaceholder"), includeActions: true,
            info => { if (!(info.IsCurrent && info.Kind == GitRefKind.LocalBranch)) RequestGit(state, WorkspaceGitAction.CheckoutRef, title: info.Name, refKind: info.Kind, detach: info.Kind == GitRefKind.Tag); },
            onCustomQuery: null, backAction: null));

        void ShowBranchNameStep(string? baseRef) => OpenCreateBranchFromRef(state, baseRef, onBack: ShowStep1);

        void ShowPickBaseStep() => ShowPalette(BuildCheckoutRefStep(HubStrings.Get("GitNewBranchFromBasePlaceholder"), includeActions: false,
            info => ShowBranchNameStep(info.Name), onCustomQuery: null, backAction: ShowStep1, keepOpenOnPick: true));

        void ShowDetachedStep() => ShowPalette(BuildCheckoutRefStep(HubStrings.Get("GitDetachedRefPlaceholder"), includeActions: false,
            info => RequestGit(state, WorkspaceGitAction.CheckoutRef, title: info.Name, refKind: info.Kind, detach: true),
            trimmed => PaletteAction("git:detach-custom", "Hub.Icon.Commit",
                string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitDetachedConfirmFormat"), trimmed),
                () => RequestGit(state, WorkspaceGitAction.CheckoutRef, title: trimmed, refKind: GitRefKind.Tag, detach: true)),
            backAction: ShowStep1));

        PalettePickerOptions BuildCheckoutRefStep(string placeholder, bool includeActions, Action<GitRefInfo> onPick,
            Func<string, GlobalSearchItem>? onCustomQuery, Action? backAction, bool keepOpenOnPick = false)
            => CreateRefPicker(root, placeholder, "InspectorRepoReading", (query, loaded, refs) =>
            {
                var trimmed = query.Trim();
                var actions = new List<GlobalSearchItem>();
                if (includeActions && trimmed.Length == 0)
                {
                    actions.Add(PaletteAction("git:new-branch", "Hub.Icon.Plus", HubStrings.Get("GitCreateNewBranch"), () => ShowBranchNameStep(null), keepOpen: true));
                    actions.Add(PaletteAction("git:new-branch-from", "Hub.Icon.Plus", HubStrings.Get("GitCreateNewBranchFrom"), ShowPickBaseStep, keepOpen: true));
                    actions.Add(PaletteAction("git:checkout-detached", "Hub.Icon.Commit", HubStrings.Get("GitCheckoutDetached"), ShowDetachedStep, keepOpen: true));
                }
                else if (includeActions && loaded && trimmed.Length > 0 && !trimmed.Any(char.IsWhiteSpace)
                    && !refs.Any(r => r.Kind == GitRefKind.LocalBranch && string.Equals(r.Name, trimmed, StringComparison.Ordinal)))
                    actions.Add(PaletteAction("git:quick-create-branch", "Hub.Icon.Plus",
                        string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitCreateBranchConfirmFormat"), trimmed),
                        () => RequestGit(state, WorkspaceGitAction.CreateBranch, title: trimmed)));
                else if (onCustomQuery is not null && trimmed.Length > 0 && !trimmed.Any(char.IsWhiteSpace))
                    actions.Add(onCustomQuery(trimmed));
                else if (backAction is not null && trimmed.Length == 0)
                    actions.Add(PaletteAction("git:back-to-refs", "Hub.Icon.Back", HubStrings.Get("GitBackToRefs"), backAction, keepOpen: true));

                return BuildRefGroups(refs, query, "git:ref:", r => r.IsCurrent && r.Kind == GitRefKind.LocalBranch,
                    onPick, keepOpenOnPick, leadingActions: actions);
            }, backAction is null ? null : _ => { backAction(); return true; });

        ShowStep1();
    }

    private void OpenCompareBranchPalette()
    {
        if (string.IsNullOrEmpty(_root)) return;
        var upstream = _branches.FirstOrDefault(b => b.IsCurrent)?.Upstream;
        ShowPalette(CreateRefPicker(_root, HubStrings.Get("GitCompareBranchPlaceholder"), "InspectorBranchesReading",
            (query, _, refs) => BuildRefGroups(refs, query, "git:compare:", r => string.Equals(r.Name, _base, StringComparison.Ordinal),
                r => { _base = r.Name; _branchPaths = GitChangedPaths.Stopped(GitCommitListOutcome.Ok); _pathsFor = null; SetScope(GitReviewScope.Branch); },
                excludeCurrentLocal: true, pinnedRef: upstream)));
    }

    private async Task ConfirmDiscardFileAsync(GitRepositoryState state, GitStatusEntry entry)
    {
        if (!TryCurrentState(state, out var current) || NotifyIfGitBusy()) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        var fileName = System.IO.Path.GetFileName(entry.RelativePath);
        if (string.IsNullOrEmpty(fileName)) fileName = entry.RelativePath;

        if (entry.Untracked)
        {
            var answer = await DeleteConfirmation.ShowAsync(owner, HubStrings.Get("GitDiscardUntrackedFile"), fileName,
                entry.RelativePath, HubStrings.Get("GitDiscardUntrackedMessage"), HubStrings.Get("Delete"));
            if (answer is not bool useRecycleBin) return;
            ClearEditBufferFor(current.Root, entry.RelativePath);
            RequestGit(current, WorkspaceGitAction.DiscardFile, entry, useRecycleBin: useRecycleBin);
            return;
        }

        var message = string.Format(CultureInfo.CurrentCulture,
            HubStrings.Get(entry.IndexState is not (" " or "?") ? "GitDiscardFilePartialConfirm" : "GitDiscardFileConfirm"),
            fileName, entry.RelativePath);
        var result = await HubDialog.ShowAsync(owner, HubStrings.Get("GitDiscardFileTitle"), message,
            HubDialogButtons.OkCancel, danger: true, primaryCaption: HubStrings.Get("GitDiscardFileAction"));
        if (result != HubDialogResult.Ok) return;
        ClearEditBufferFor(current.Root, entry.RelativePath);
        RequestGit(current, WorkspaceGitAction.DiscardFile, entry);
    }

    private async Task ConfirmUndoLastCommitAsync(GitRepositoryState state)
    {
        if (!TryCurrentState(state, out var current)) return;
        var result = await HubDialog.ShowAsync(TopLevel.GetTopLevel(this) as Window, HubStrings.Get("GitUndoLastCommitTitle"),
            HubStrings.Get("GitUndoLastCommitConfirm"), HubDialogButtons.OkCancel, danger: true, primaryCaption: HubStrings.Get("GitUndoLastCommitAction"));
        if (result == HubDialogResult.Ok) RequestGit(current, WorkspaceGitAction.UndoLastCommit);
    }

    private void ClearEditBufferFor(string? root, string relativePath)
    {
        if (root is null) return;
        if (EditSession.Buffers.Remove(System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relativePath))))
            UpdateEditActions();
    }

    private static string FormatGitRelativeTime(DateTimeOffset at)
    {
        var elapsed = DateTimeOffset.Now - at;
        if (elapsed.TotalSeconds < 60) return HubStrings.Get("MessageTimeJustNow");
        if (elapsed.TotalMinutes < 60) return string.Format(CultureInfo.CurrentCulture, HubStrings.Get("MessageTimeMinutesAgo"), (int)elapsed.TotalMinutes);
        if (elapsed.TotalHours < 24) return string.Format(CultureInfo.CurrentCulture, HubStrings.Get("MessageTimeHoursAgo"), (int)elapsed.TotalHours);
        if (elapsed.TotalDays < 7) return string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitTimeDaysAgoFormat"), (int)elapsed.TotalDays);
        if (elapsed.TotalDays < 30) return string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitTimeWeeksAgoFormat"), Math.Max(1, (int)(elapsed.TotalDays / 7)));
        if (elapsed.TotalDays < 365) return string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitTimeMonthsAgoFormat"), Math.Max(1, (int)(elapsed.TotalDays / 30)));
        return string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GitTimeYearsAgoFormat"), Math.Max(1, (int)(elapsed.TotalDays / 365)));
    }
}
