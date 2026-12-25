using AxmolHub.Agent;
using AxmolHub.Core;

namespace AxmolHub;

internal static class WorkspaceGit
{
    internal sealed class Failure(GitCommitResult result, string message) : InvalidOperationException(message)
    {
        internal GitCommitResult Result { get; } = result;
    }

    internal static string ActionKey(WorkspaceGitAction action) => action switch
    {
        WorkspaceGitAction.StageAll => "GitStageAll", WorkspaceGitAction.UnstageAll => "GitUnstageAll",
        WorkspaceGitAction.Stage => "GitStageFile", WorkspaceGitAction.Unstage => "GitUnstageFile",
        WorkspaceGitAction.DiscardFile => "GitDiscardFile",
        WorkspaceGitAction.Commit => "CommitSummaryAction", WorkspaceGitAction.Push => "PushSummaryAction",
        WorkspaceGitAction.CommitPush => "CommitPushSummaryAction", WorkspaceGitAction.CreateBranch => "GitCreateBranch",
        WorkspaceGitAction.Pull => "GitPull", WorkspaceGitAction.Fetch => "GitFetch",
        WorkspaceGitAction.CheckoutRef => "GitCheckoutTo",
        WorkspaceGitAction.UndoLastCommit => "GitUndoLastCommit",
        WorkspaceGitAction.AuthorizeGitHub => "GitAuthorizeGitHub",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    internal static TaskQueue.Item? Start(WorkspaceGitRequest request, ProcessRunner runner,
        IReadOnlyList<string> secrets, Action<TaskQueue.Item, bool, UserFeedback?> finished,
        Func<TaskQueue.Item, Action>? beginStatus, GitHubPushSignIn gitHubSignIn,
        IProgress<DeviceCodeChallenge>? gitHubProgress, bool stageAllBeforeCommit)
    {
        var queue = TaskQueue.Instance;
        if (queue.ActiveMutating is not null) return null;
        var action = request.Action;
        var label = ActionKey(action);
        bool committed = false;
        bool pushed = false;
        Action? finishStatus = null;
        return queue.Enqueue("git:" + request.Root, label, request.Root + " · " + request.Branch, async (item, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (action == WorkspaceGitAction.AuthorizeGitHub)
            {
                runner.Write("Git push: stage=authorization result=started");
                try
                {
                    var authorization = await gitHubSignIn.AuthorizeAsync(request, gitHubProgress, token);
                    runner.Write($"Git push: stage=authorization result={authorization.FailureKey ?? "ok"}");
                    Check(authorization);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    runner.Write("Git push: stage=authorization result=cancelled");
                    throw;
                }
                return;
            }
            item.SealCancellation();
            void Stage(string key) => item.ApplyProgress(new(key, null, null, null, false, null));
            if (action is WorkspaceGitAction.Stage or WorkspaceGitAction.Unstage or WorkspaceGitAction.StageAll or WorkspaceGitAction.UnstageAll)
            {
                Check(await GitRepository.ChangeIndexAsync(request.Workspace, request.Root, request.Branch,
                    request.Entry, action is WorkspaceGitAction.Unstage or WorkspaceGitAction.UnstageAll, runner, secrets, token));
                return;
            }
            if (action == WorkspaceGitAction.DiscardFile)
            {
                if (request.Entry is null) Check(new(false, "workspace-changed", null));
                Check(await GitRepository.DiscardFileAsync(request.Workspace, request.Root, request.Branch,
                    request.Entry!, request.UseRecycleBin, runner, secrets, token));
                return;
            }
            if (action == WorkspaceGitAction.Fetch)
            {
                Stage("GitFetching");
                Check(await GitRepository.FetchAsync(request.Workspace, request.Root, request.Branch, runner, secrets, token));
                return;
            }
            if (action == WorkspaceGitAction.Pull)
            {
                Check(await GitRepository.PullAsync(request.Workspace, request.Root, request.Branch, runner, secrets, token));
                return;
            }
            if (action == WorkspaceGitAction.UndoLastCommit)
            {
                Check(await GitRepository.UndoLastCommitAsync(request.Workspace, request.Root, request.Branch, runner, secrets, token));
                return;
            }
            if (action == WorkspaceGitAction.CheckoutRef)
            {
                Check(await GitRepository.CheckoutRefAsync(request.Workspace, request.Root, request.Branch, request.Title,
                    request.RefKind, request.Detach, runner, secrets, token));
                return;
            }
            if (action == WorkspaceGitAction.CreateBranch)
            {
                Check(await GitRepository.ChangeBranchAsync(request.Workspace, request.Root, request.Branch, request.Title,
                    create: true, runner, secrets, token, request.BaseRef));
                return;
            }
            if (action is WorkspaceGitAction.Commit or WorkspaceGitAction.CommitPush)
            {
                Stage("GitCommitting");
                var stageAll = stageAllBeforeCommit || request.StageAll;
                var result = await GitRepository.CommitStagedAsync(request.Workspace, request.Root, request.Title,
                    null, runner, secrets, token, request.Branch, stageAll,
                    action == WorkspaceGitAction.CommitPush ? request.PushTarget : null, request.Body);
                if (!(stageAll && action == WorkspaceGitAction.CommitPush && result.FailureKey == "nothing-staged"))
                {
                    Check(result);
                    committed = true;
                }
            }
            if (action is WorkspaceGitAction.Push or WorkspaceGitAction.CommitPush)
            {
                Stage("GitPushing");
                string? credential = null;
                if (OperatingSystem.IsLinux() && request.PushTarget?.GitHubUrl is not null)
                {
                    try { credential = gitHubSignIn.Read(); }
                    catch (Exception ex)
                    {
                        runner.Write($"Git push: stage=credential-read result=git-auth-storage reason={ex.GetType().Name}");
                        Check(new(false, "git-auth-storage", null), committed);
                    }
                }
                var result = await GitRepository.PushAsync(request.Workspace, request.Root, runner, secrets, token,
                    request.Branch, request.PushTarget, credential, request.ExpectedSourceOid);
                if (result.FailureKey != "nothing-to-push") Check(result, committed);
                pushed = result.Success;
            }
        }, item =>
        {
            finishStatus?.Invoke();
            finished(item, committed, item.State == TaskQueue.Phase.Done ? CompletionFeedback() : null);
        }, kind: TaskQueue.TaskKind.Mutating, retryable: false, onQueued: item => finishStatus = beginStatus?.Invoke(item));

        UserFeedback? CompletionFeedback()
        {
            if (action == WorkspaceGitAction.CreateBranch)
                return UserFeedback.Success(string.Format(HubStrings.Get("GitBranchCreated"), request.Title), "git-succeeded");
            if (action == WorkspaceGitAction.CheckoutRef)
                return UserFeedback.Success(string.Format(HubStrings.Get(request.Detach || request.RefKind == GitRefKind.Tag ? "GitCheckedOutDetached" : "GitBranchSwitched"), request.Title), "git-succeeded");
            var key = (committed, pushed) switch
            {
                (true, true) => "CommitPushSummarySucceeded",
                (true, false) => (stageAllBeforeCommit || request.StageAll) ? "ChatGitCommitSucceeded" : "CommitSummarySucceeded",
                (false, true) => "PushSummarySucceeded",
                _ => action switch
                {
                    WorkspaceGitAction.Pull => "GitPullSucceeded",
                    WorkspaceGitAction.Fetch => "GitFetchSucceeded",
                    WorkspaceGitAction.DiscardFile => "GitDiscardedFile",
                    WorkspaceGitAction.UndoLastCommit => "GitUndoCommitSucceeded",
                    _ => null,
                },
            };
            if (key is not null) return UserFeedback.Success(HubStrings.Get(key), "git-succeeded");
            return action is WorkspaceGitAction.Push or WorkspaceGitAction.CommitPush
                ? UserFeedback.Info(HubStrings.Get("PushSummaryNothingToPush"), "git-nothing-to-push") : null;
        }
    }

    private static void Check(GitCommitResult result, bool committed = false)
    {
        if (result.Success) return;
        var key = result.FailureKey switch
        {
            "workspace-changed" => "CommitSummaryWorkspaceChanged", "invalid-summary" => "CommitSummaryInvalid",
            "git-missing" => "CommitSummaryGitMissing", "branch-unavailable" => "CommitSummaryBranchUnavailable",
            "repository-unavailable" => "CommitSummaryRepoUnavailable", "conflict" => "CommitSummaryConflict",
            "nothing-staged" => "CommitSummaryNothingStaged", "stage-failed" => "CommitSummaryStageFailed",
            "upstream-unavailable" => "PushSummaryUpstreamUnavailable", "push-failed" => "PushSummaryFailed",
            "push-auth" => "GitPushAuthFailed", "push-ssh-auth" => "GitPushSshFailed", "push-network" => "GitPushNetworkFailed",
            "push-workflow-scope" => "GitPushWorkflowScope", "push-protected" => "GitPushProtected",
            "push-access" => "GitPushAccessDenied", "push-timeout" => "GitPushTimedOut",
            "push-source-changed" => "GitPushSourceChanged", "push-tracking-failed" => "GitPushTrackingFailed",
            "push-non-fast-forward" => "GitPushNonFastForward", "push-target-changed" => "GitPushTargetChanged",
            "git-auth-unsupported" => "GitAuthUnsupported", "git-auth-not-configured" => "GitAuthNotConfigured",
            "git-auth-storage" => "GitAuthStorageFailed", "git-auth-scope" => "GitAuthScopeFailed", "git-auth-bridge" => "GitAuthBridgeFailed",
            "git-auth-failed" => "GitAuthFailed", "git-auth-timeout" => "GitAuthTimedOut",
            "pull-no-upstream" => "GitPullNoUpstream", "pull-failed" => "GitPullFailed",
            "fetch-no-remote" => "GitFetchNoRemote", "fetch-failed" => "GitFetchFailed",
            "discard-failed" => "GitDiscardFailed", "discard-recycle-unsupported" => "GitDiscardRecycleUnsupported",
            "discard-invalid-path" => "GitDiscardInvalidPath",
            "invalid-ref" => "GitInvalidRef",
            "undo-commit-not-ahead" => "GitUndoCommitNotAhead", "undo-commit-root" => "GitUndoCommitRoot",
            "undo-commit-failed" => "GitUndoCommitFailed",
            "invalid-branch" => "GitInvalidBranch", "branch-failed" => "GitBranchFailed",
            _ => "CommitSummaryFailed",
        };
        var prefix = committed && result.FailureKey != "push-tracking-failed" ? HubStrings.Get("CommitPushPartialFailure") + " " : "";
        throw new Failure(result, prefix + HubStrings.Get(key) + (string.IsNullOrWhiteSpace(result.Detail) ? "" : "\n" + result.Detail));
    }
}
