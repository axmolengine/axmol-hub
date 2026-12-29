using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using AxmolHub.Agent;
using AxmolHub.Core;

namespace AxmolHub;

public partial class ChatPanel
{
    private void FinishWorkspaceGit(WorkspaceGitRequest request, TaskQueue.Item item, bool committed, UserFeedback? feedback,
        bool autoAuthorize = true)
    {
        _inspector?.GitFinished(request, item, committed);
        if (feedback is { } result) StatusMessage?.Invoke(result);
        if (_chat.ActiveWorkspaceRoot != request.Workspace) return;
        var failure = (item.Fault as WorkspaceGit.Failure)?.Result;
        var next = request.Action switch
        {
            WorkspaceGitAction.AuthorizeGitHub when item.State == TaskQueue.Phase.Done && request.ExpectedSourceOid is not null => WorkspaceGitAction.Push,
            WorkspaceGitAction.Push or WorkspaceGitAction.CommitPush when autoAuthorize && OperatingSystem.IsLinux()
                && request.PushTarget?.GitHubUrl is not null
                && failure is { FailureKey: "push-auth" or "push-workflow-scope", PushSourceOid: not null }
                => WorkspaceGitAction.AuthorizeGitHub,
            _ => (WorkspaceGitAction?)null,
        };
        if (next is null)
        {
            if (item.Error is { } error) ShowGitError(error);
            return;
        }
        // Preserve the original target for revalidation; neither follow-up can commit or start another login.
        var followUp = request with { Action = next.Value, Title = "", Entry = null,
            ExpectedSourceOid = failure?.PushSourceOid ?? request.ExpectedSourceOid };
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_chat.ActiveWorkspaceRoot == request.Workspace && !StartGitFollowUp(followUp))
                ShowGitError(item.Error ?? HubStrings.Get("CommitSummaryBusy"));
        });
    }

    private void ShowGitError(string error) => StatusMessage?.Invoke(UserFeedback.Error(error, "git-failed"));

    private bool StartGitFollowUp(WorkspaceGitRequest request)
    {
        TaskQueue.Item? task = null;
        DeviceAuthWindow? device = null;
        var progress = request.Action == WorkspaceGitAction.AuthorizeGitHub
            ? new Progress<DeviceCodeChallenge>(challenge =>
            {
                if (task is not { CanCancel: true }) return;
                device = new DeviceAuthWindow(challenge, titleKey: "GitAuthorizeGitHub");
                device.Closed += (_, _) =>
                {
                    device = null;
                    if (task.CanCancel) TaskQueue.Instance.Cancel(task.Identity);
                };
                if (TopLevel.GetTopLevel(this) is Window owner) device.Show(owner);
                else device.Show();
            }) : null;
        task = _chat.StartWorkspaceGit(request, (item, committed, feedback) =>
        {
            device?.Close();
            FinishWorkspaceGit(request, item, committed, feedback, autoAuthorize: false);
            if (_chat.ActiveWorkspaceRoot == request.Workspace && _inspector is not null) RequestRepositoryRead();
        }, gitHubProgress: progress);
        return task is not null;
    }

    private WrapPanel? BuildQuickActionsRow(int index)
    {
        if (_chat.ViewedConversationId is not { } session) return null;
        var actionKey = _projection!.KeyAt(index);
        ChatTurn? Source() => session == _chat.ViewedConversationId && _projection is not null
            && _chat.ActiveConversation is { Archived: false } active && active.Id == session
            && _projection.TryResolve(actionKey, out var current) && current == active.Messages.Count - 1
            && active.Messages[^1] is { Role: ChatRoles.Assistant, Text.Length: > 0, ToolCallId: null, PlanApprovalState: null } turn
                ? turn : null;

        if (Source() is not { } source || _chat.RunFor(session) is not null || _chat.HasPendingPlanApproval(session))
            return null;

        var workspace = _chat.ActiveWorkspaceRoot;
        var gitEligible = workspace is { Length: > 0 }
            && (source.GitWorkspaceRoot is null || source.GitWorkspaceRoot == workspace);
        var summaryTitle = ShortcutSummary(source);
        var actions = QuickActions.Resolve(source.QuickActions, gitEligible, summaryTitle is not null);
        if (actions.Count == 0) return null;

        var panel = new WrapPanel { Classes = { "quick-actions" }, IsVisible = false };
        var gitButtons = new Dictionary<WorkspaceGitAction, Button>();
        var hasReplyChip = false;
        GitRepositoryState? shown = null;

        bool Current() => Equals(Source(), source) && _chat.ActiveWorkspaceRoot == workspace;
        bool CanAct() => Current() && _chat.RunFor(session) is null && !_chat.HasPendingPlanApproval(session);
        void Feedback(string key, UserFeedbackKind kind = UserFeedbackKind.Warning)
            => StatusMessage?.Invoke(new(HubStrings.Get(key), kind, key));

        void Apply(GitRepositoryState state)
        {
            shown = state;
            ApplyGitShortcutState(gitButtons, summaryTitle, state);
            panel.IsVisible = hasReplyChip || gitButtons.Values.Any(b => b.IsVisible);
        }

        bool checking = false;
        async Task RunGitAsync(WorkspaceGitAction action)
        {
            if (checking || workspace is not { Length: > 0 }) return;
            if (!CanAct()) { Feedback("GitActionExpired"); return; }
            checking = true;
            try
            {
                var displayed = shown;
                var state = await _chat.ReadGitShortcutStateAsync(workspace);
                if (!CanAct()) { Feedback("GitActionExpired"); return; }
                Apply(state);
                if (!state.IsReadable || state.Root is not { } root) { Feedback("CommitSummaryRepoUnavailable"); return; }
                if (displayed?.Root != root || displayed.Branch != state.Branch
                    || (action != WorkspaceGitAction.Commit && displayed.PushTarget != state.PushTarget))
                { Feedback("CommitSummaryWorkspaceChanged"); return; }
                if (action != WorkspaceGitAction.Commit && state.PushTarget is null) { Feedback("PushSummaryUpstreamUnavailable"); return; }
                if (action == WorkspaceGitAction.CommitPush && state.Entries.Count == 0 && state.CanPush) action = WorkspaceGitAction.Push;
                if (action != WorkspaceGitAction.Push && state.Entries.Count == 0) { Feedback("CommitSummaryNothingStaged", UserFeedbackKind.Info); return; }
                if (action != WorkspaceGitAction.Push && summaryTitle is null)
                {
                    if (TaskQueue.Instance.FindActive("git:" + root) is not null) { Feedback("CommitSummaryBusy"); return; }
                    var prompt = HubStrings.Get(WorkspaceGit.ActionKey(action));
                    if (action == WorkspaceGitAction.CommitPush) prompt += " → " + state.PushTarget!.Display;
                    TrySendQuickPrompt(session, prompt);
                    return;
                }
                if (state.Branch is null or "HEAD (no branch)") { Feedback("CommitSummaryBranchUnavailable"); return; }
                if (action == WorkspaceGitAction.Push && !state.CanPush) { Feedback("PushSummaryNothingToPush", UserFeedbackKind.Info); return; }
                var request = new WorkspaceGitRequest(workspace, root, state.Branch, action, summaryTitle ?? "", null, state.PushTarget);
                if (_chat.StartWorkspaceGit(request, async (item, committed, feedback) =>
                    {
                        FinishWorkspaceGit(request, item, committed, feedback);
                        if (_chat.ActiveWorkspaceRoot != workspace) return;
                        if (_inspector is not null) RequestRepositoryRead();
                        try { await RefreshAsync(); }
                        catch (Exception) { /* A failed status read does not change the operation's outcome. */ }
                    }, stageAllBeforeCommit: true) is null) Feedback("CommitSummaryBusy");
            }
            catch (Exception) { if (Current()) Feedback("CommitSummaryRepoUnavailable"); }
            finally { checking = false; }
        }

        async Task RefreshAsync()
        {
            if (!Current() || workspace is not { Length: > 0 }) return;
            var state = await _chat.ReadGitShortcutStateAsync(workspace);
            if (Current()) Apply(state);
        }

        foreach (var item in actions)
        {
            if (ToGitAction(item.Kind) is { } gitAction)
            {
                var key = WorkspaceGit.ActionKey(gitAction);
                var button = CreateQuickActionChip(HubStrings.Get(key), key, visible: false);
                gitButtons.Add(gitAction, button);
                button.Click += async (_, _) => await RunGitAsync(gitAction);
                panel.Children.Add(button);
            }
            else if (item.Kind == QuickActionKinds.Reply)
            {
                var label = item.Label;
                var button = CreateQuickActionChip(label, QuickActionKinds.Reply, visible: true);
                ToolTip.SetTip(button, HubStrings.Get("ChatQuickReplySendTip"));
                button.Click += (_, _) => { if (!CanAct()) Feedback("GitActionExpired"); else TrySendQuickPrompt(session, label); };
                hasReplyChip = true;
                panel.Children.Add(button);
            }
        }

        panel.IsVisible = hasReplyChip;
        if (gitButtons.Count > 0)
            panel.AttachedToVisualTree += async (_, _) => { try { await RefreshAsync(); } catch (Exception) { } };

        return panel;
    }

    private void TrySendQuickPrompt(string session, string prompt)
    {
        if (!_chat.TryEnqueueSend(session, prompt, null, out var refusal))
            StatusMessage?.Invoke(new(NoticeFor(refusal, session), UserFeedbackKind.Warning, refusal ?? "ChatFailed"));
        else
            ConversationStateChanged?.Invoke();
    }

    private static Button CreateQuickActionChip(string text, object tag, bool visible) => new()
    {
        Content = new TextBlock { Text = text, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis },
        Tag = tag,
        IsVisible = visible,
        Classes = { "quick-action-chip" },
    };

    private static void ApplyGitShortcutState(
        Dictionary<WorkspaceGitAction, Button> gitButtons, string? summary, GitRepositoryState state)
    {
        var changes = state.IsReadable && state.Entries.Count > 0;
        var commitTip = HubStrings.Get(summary is null ? "ChatGitUseAgentTip" : "ChatGitStageAllTip");
        foreach (var (action, button) in gitButtons)
        {
            button.IsVisible = action == WorkspaceGitAction.Push ? state.IsReadable && state.CanPush : changes;
            button.IsEnabled = action != WorkspaceGitAction.CommitPush || state.PushTarget is not null;
            var tip = action == WorkspaceGitAction.Commit
                ? (summary is null ? commitTip : $"{summary}\n{commitTip}")
                : state.PushTarget is { } target
                    ? string.Join('\n', new[]
                    {
                        $"{HubStrings.Get(WorkspaceGit.ActionKey(action))} → {target.Display}",
                        action == WorkspaceGitAction.CommitPush ? summary : null,
                        action == WorkspaceGitAction.Push ? HubStrings.Get("GitPushAuthorizationTip") : commitTip,
                    }.Where(s => s is not null))
                    : HubStrings.Get("PushSummaryUpstreamUnavailable");
            ToolTip.SetTip(button, tip);
        }
    }

    private static WorkspaceGitAction? ToGitAction(string kind) => kind switch
    {
        QuickActionKinds.GitCommit => WorkspaceGitAction.Commit,
        QuickActionKinds.GitPush => WorkspaceGitAction.Push,
        QuickActionKinds.GitCommitPush => WorkspaceGitAction.CommitPush,
        _ => null,
    };

    private static string? ShortcutSummary(ChatTurn source)
        => CommitSummary.IsWellFormedTitle(source.CommitSummary) ? source.CommitSummary : CommitSummary.Parse(source.Text);
}
