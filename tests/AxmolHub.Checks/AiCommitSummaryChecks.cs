using AxmolHub.Core;

internal static class AiCommitSummaryChecks
{
    internal static async Task RunAsync(string root, string[] args)
    {
        foreach (var title in new[] { "feat: add offline commit shortcut", "ver: 0.19.0", "chore: update dependencies", "整理发布流程" })
            if (CommitSummary.Parse("Done.\n\nCommit summary: " + title) != title)
                throw new Exception("The explicit commit-summary marker did not yield its valid title: " + title);
        if (CommitSummary.Parse("Commit summary: feat: first\nCommit summary: fix: second") is not null)
            throw new Exception("Ambiguous multiple summary markers were accepted.");
        if (CommitSummary.Parse("Ordinary prose mentions feat: something") is not null)
            throw new Exception("Ordinary prose was guessed as a commit title.");
        if (CommitSummary.Parse("Commit summary:   ") is not null
            || CommitSummary.Parse("Commit summary: " + new string('x', 121)) is not null)
            throw new Exception("An empty or overlong commit summary was accepted.");
        foreach (var fenced in new[]
                 {
                     "```text\nCommit summary: fix: sample\n```",
                     "~~~\nCommit summary: fix: sample\n~~~",
                 })
            if (CommitSummary.Parse(fenced) is not null)
                throw new Exception("A commit summary inside a fenced code block was accepted: " + fenced);
        // Commit titles answer to each workspace's own convention: no prefix rule,
        // only what a commit object cannot carry.
        if (!CommitSummary.IsWellFormedTitle("整理发布流程")
            || CommitSummary.IsWellFormedTitle("")
            || CommitSummary.IsWellFormedTitle("chore: two\nlines")
            || CommitSummary.IsWellFormedTitle(" padded ")
            || CommitSummary.IsWellFormedTitle(new string('x', 121)))
            throw new Exception("A commit title was not judged by the commit-object limits alone.");
        // Legacy preferences containing the retired CommitSummaryPrefixes field still load cleanly.
        var preferencesPath = Path.Combine(root, "commit-summary-preferences.json");
        await File.WriteAllTextAsync(preferencesPath, "{\"CommitSummaryPrefixes\":[\"feat:\",\"fix:\",\"docs:\",\"misc:\"]}");
        _ = new PreferencesStore(preferencesPath).Load();

        var extracted = QuickActions.Extract(
            "All checks passed.\n\nCommit summary: feat: dynamic quick actions\nQuick actions: [{\"label\":\"Run tests\"},{\"action\":\"git:commit_push\"},{\"action\":\"git:commit_push\"},{\"action\":\"unknown\"},{\"label\":\"Third\"},{\"label\":\"Fourth\"}]\n[GOAL_COMPLETE]");
        if (extracted.Actions.Count != 3
            || extracted.Actions[0] != new QuickAction(QuickActionKinds.Reply, "Run tests")
            || extracted.Actions[1] != new QuickAction(QuickActionKinds.GitCommitPush)
            || extracted.Actions[2] != new QuickAction(QuickActionKinds.Reply, "Third")
            || extracted.Text != "All checks passed.\n\nCommit summary: feat: dynamic quick actions\n\n[GOAL_COMPLETE]")
            throw new Exception("Quick actions extraction or trailer stripping failed: " + extracted.Text);
        var goalWithQuickActions = GoalContinuation.ParseFinalMarker(
            "Done.\n[GOAL_COMPLETE]\nCommit summary: fix: sample\nQuick actions: [{\"action\":\"git:push\"}]");
        if (goalWithQuickActions.Marker != GoalContinuation.CompleteMarker)
            throw new Exception("Trailing Quick actions line hid the goal completion marker.");
        var fencedQuickActions = QuickActions.Extract("```text\nQuick actions: [{\"label\":\"Nope\"}]\n```");
        if (fencedQuickActions.Actions.Count != 0 || !fencedQuickActions.Text.Contains("Quick actions:", StringComparison.Ordinal))
            throw new Exception("Quick actions inside a fenced code block were parsed or stripped.");
        var midProseQuickActions = QuickActions.Extract("Quick actions: [{\"label\":\"Example\"}]\nFollowed by normal prose.");
        if (midProseQuickActions.Actions.Count != 0 || !midProseQuickActions.Text.Contains("Quick actions:", StringComparison.Ordinal))
            throw new Exception("Non-trailing prose mentioning Quick actions was stripped.");
        var emptyQuickActions = QuickActions.Extract("Done.\nQuick actions: []");
        if (emptyQuickActions.Actions.Count != 0 || emptyQuickActions.Text != "Done.")
            throw new Exception("Empty Quick actions trailer was not stripped cleanly.");
        var capped = QuickActions.Resolve([new(QuickActionKinds.Reply, "A"), new(QuickActionKinds.Reply, "B"), new(QuickActionKinds.Reply, "C")], true, true);
        if (capped.Count != QuickActions.MaxCount || capped[^1].Kind != QuickActionKinds.GitCommit)
            throw new Exception("Commit summary fallback exceeded QuickActions.MaxCount.");

        var git = CommandShells.Resolve("git");
        if (git is not null)
        {
            var repo = Path.Combine(Path.GetTempPath(), "axmol-hub-commit-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(repo);
            var runner = new ProcessRunner(_ => { });
            try
            {
                await RunGit("init", "-b", "main");
                await RunGit("config", "user.name", "Axmol Hub Check");
                await RunGit("config", "user.email", "hub-check@example.invalid");
                await File.WriteAllTextAsync(Path.Combine(repo, "staged.txt"), "before staged\n");
                await File.WriteAllTextAsync(Path.Combine(repo, "unstaged.txt"), "before worktree\n");
                await File.WriteAllTextAsync(Path.Combine(repo, "deleted.txt"), "delete this\n");
                await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), "ignored.txt\n");
                await RunGit("add", "staged.txt", "unstaged.txt", "deleted.txt", ".gitignore");
                await RunGit("commit", "-m", "chore: create fixture baseline");
                await File.WriteAllTextAsync(Path.Combine(repo, "staged.txt"), "staged change\n");
                var selection = await GitRepository.ReadAsync(repo, runner, includeDiffs: false);
                var file = selection.Entries.Single();
                async Task ChangeFile(bool unstage)
                {
                    var current = await GitRepository.ReadAsync(repo, runner, includeDiffs: false);
                    var changed = await GitRepository.ChangeIndexAsync(repo, current.Root!, "main",
                        current.Entries.Single(e => e.RelativePath == file.RelativePath), unstage, runner);
                    if (!changed.Success) throw new Exception("File staging failed: " + changed.Detail);
                }
                await ChangeFile(false);
                await ChangeFile(true);
                if ((await runner.RunAsync(git, ["diff", "--cached", "--name-only"], repo)).Output.Trim().Length != 0
                    || !File.ReadAllText(Path.Combine(repo, "staged.txt")).Contains("staged change"))
                    throw new Exception("Unstaging changed the working file or left it staged.");
                await ChangeFile(false);
                await File.WriteAllTextAsync(Path.Combine(repo, "unstaged.txt"), "unstaged change\n");
                await File.WriteAllTextAsync(Path.Combine(repo, "untracked.txt"), "new file\n");
                await File.WriteAllTextAsync(Path.Combine(repo, "ignored.txt"), "keep this ignored\n");
                File.Delete(Path.Combine(repo, "deleted.txt"));
                var repository = await GitRepository.ReadAsync(repo, runner);
                if (!repository.IsReadable || repository.Root is not { } repositoryRoot)
                    throw new Exception("Git fixture repository could not be read.");
                await File.AppendAllTextAsync(Path.Combine(repo, "staged.txt"), "keep this unstaged\n");
                var outcome = await GitRepository.CommitStagedAsync(repo, repositoryRoot,
                    "feat: commit non-ignored changes", runner);
                if (!outcome.Success) throw new Exception("Staged commit failed: " + outcome.FailureKey + " " + outcome.Detail);
                var committed = await runner.RunAsync(git, ["show", "--format=", "--name-only", "HEAD"], repo);
                var status = await GitRepository.ReadAsync(repo, runner);
                if (committed.Output.Trim() != "staged.txt" || status.Entries.Count != 4
                    || (await runner.RunAsync(git, ["show", "HEAD:staged.txt"], repo)).Output.Trim() != "staged change")
                    throw new Exception("Commit included unstaged content or changed unrelated files.");
                var noneStaged = await GitRepository.CommitStagedAsync(repo, repositoryRoot,
                    "", runner);
                if (noneStaged.Success || noneStaged.FailureKey != "nothing-staged")
                    throw new Exception("Commit accepted an empty index.");

                // A title outside any fixed prefix list still commits.
                await File.WriteAllTextAsync(Path.Combine(repo, "freeform.txt"), "typed title\n");
                var staged = await GitRepository.ChangeIndexAsync(repo, repositoryRoot, "main", null, false, runner);
                if (!staged.Success) throw new Exception("Explicit stage all failed: " + staged.Detail);
                var freeform = await GitRepository.CommitStagedAsync(repo, repositoryRoot, "整理发布流程", runner);
                var freeformTitle = await runner.RunAsync(git, ["log", "-1", "--format=%s"], repo);
                if (!freeform.Success || freeformTitle.Output.TrimEnd('\r', '\n') != "整理发布流程")
                    throw new Exception("A title without a conventional prefix was refused: "
                        + freeform.FailureKey + " " + freeform.Detail);
                await File.WriteAllTextAsync(Path.Combine(repo, "freeform.txt"), "second title\n");
                await RunGit("add", "freeform.txt");
                var malformed = await GitRepository.CommitStagedAsync(repo, repositoryRoot, "two\nlines", runner);
                if (malformed.Success || malformed.FailureKey != "invalid-summary")
                    throw new Exception("A malformed multi-line commit title was not rejected.");

                var remote = Path.Combine(Path.GetTempPath(), "axmol-hub-commit-remote-" + Guid.NewGuid().ToString("N") + ".git");
                try
                {
                    var remoteInit = await runner.RunAsync(git, ["init", "--bare", remote], repo);
                    if (remoteInit.ExitCode != 0) throw new Exception("Git remote fixture failed: " + remoteInit.Error);
                    var noUpstream = await GitRepository.PushAsync(repo, repositoryRoot, runner);
                    if (noUpstream.Success || noUpstream.FailureKey != "upstream-unavailable")
                        throw new Exception("Push did not stop when the branch had no configured upstream.");
                    await RunGit("remote", "add", "origin", remote);
                    async Task<GitCommitResult> Branch(string from, string to, bool create = false) =>
                        await GitRepository.ChangeBranchAsync(repo, repositoryRoot, from, to, create, runner);
                    if (!(await Branch("main", "topic", create: true)).Success
                        || (await GitRepository.ReadAsync(repo, runner, includeDiffs: false)).Branch != "topic")
                        throw new Exception("Creating a local branch did not switch to it.");
                    var first = (await GitRepository.ReadAsync(repo, runner, includeDiffs: false, includePushTarget: true)).PushTarget
                        ?? throw new Exception("Git did not resolve the first push destination.");
                    await RunGit("config", "branch.topic.pushRemote", "missing");
                    if ((await GitRepository.PushAsync(repo, repositoryRoot, runner, expectedTarget: first)).FailureKey != "push-target-changed")
                        throw new Exception("Invalidated first-push target silently fell back to origin.");
                    await RunGit("config", "--unset", "branch.topic.pushRemote");

                    // A URL rewrite can change the destination without changing the remote or branch name.
                    await RunGit("config", "remote.origin.url", "hub-check:owner/repo.git");
                    await RunGit("config", "url.https://github.com/.pushInsteadOf", "hub-check:");
                    var rewritten = (await GitRepository.ReadAsync(repo, runner, includeDiffs: false, includePushTarget: true)).PushTarget;
                    await RunGit("config", "--add", "remote.origin.pushurl", "https://github.com/owner/repo.git");
                    await RunGit("config", "--add", "remote.origin.pushurl", "ssh://example.invalid/repo.git");
                    var multiple = (await GitRepository.ReadAsync(repo, runner, includeDiffs: false, includePushTarget: true)).PushTarget;
                    if (rewritten is null || rewritten.GitHubUrl != "https://github.com/owner/repo.git"
                        || multiple is null || multiple.GitHubUrl is not null)
                        throw new Exception("Git did not resolve the rewritten push URL, or allowed browser sign-in for multiple destinations.");
                    const string workflowRefusal = "! [remote rejected] main -> main (refusing to allow an OAuth App to create or update workflow `.github/workflows/build.yml` without `workflow` scope)";
                    if (GitRepository.PushFailure(rewritten, workflowRefusal) != "push-workflow-scope"
                        || GitRepository.PushFailure(rewritten, "remote: " + workflowRefusal) == "push-workflow-scope")
                        throw new Exception("Only the rejected-ref status should trigger workflow reauthorization.");
                    if (OperatingSystem.IsLinux())
                        await CheckGitHubCredentialCacheAsync(git, repo, rewritten.GitHubUrl);
                    await RunGit("config", "--unset-all", "remote.origin.pushurl");
                    await RunGit("config", "--add", "remote.origin.pushurl", Path.Combine(remote, "other.git"));
                    if ((await GitRepository.PushAsync(repo, repositoryRoot, runner, expectedTarget: rewritten, gitHubToken: "offline_fixture_token")).FailureKey != "push-target-changed")
                        throw new Exception("Retry did not refuse a changed push URL under the same remote name.");
                    await RunGit("config", "--unset-all", "remote.origin.pushurl");
                    await RunGit("config", "remote.origin.url", remote);

                    var approvedOid = await ReadHead(repo, "HEAD");
                    await RunGit("commit", "--allow-empty", "-m", "advance during sign-in");
                    var staleRetry = await GitRepository.PushAsync(repo, repositoryRoot, runner, expectedBranch: "topic",
                        expectedTarget: first, expectedSourceOid: approvedOid);
                    if (staleRetry.FailureKey != "push-source-changed"
                        || (await runner.RunAsync(git, ["show-ref", "--verify", "--quiet", "refs/heads/topic"], remote)).ExitCode == 0)
                        throw new Exception("A changed branch tip was published by an authorization retry.");
                    if (!(await GitRepository.PushAsync(repo, repositoryRoot, runner, expectedTarget: first,
                            expectedSourceOid: await ReadHead(repo, "HEAD"))).Success
                        || await ReadHead(remote, "refs/heads/topic") != await ReadHead(repo, "HEAD")
                        || (await runner.RunAsync(git, ["rev-parse", "--abbrev-ref", "@{upstream}"], repo)).Output.Trim() != first.Display)
                        throw new Exception("First push did not publish and track exactly the displayed branch.");
                    if (!(await GitRepository.PullAsync(repo, repositoryRoot, "topic", runner)).Success)
                        throw new Exception("Pull failed on an up-to-date tracked branch.");
                    if (!(await Branch("topic", "main")).Success) throw new Exception("Could not switch back to main.");
                    await RunGit("push", "-u", "origin", "main:published");
                    await RunGit("branch", "other");
                    await RunGit("push", "origin", "other");
                    var otherHead = await ReadHead(remote, "refs/heads/other");
                    // Conflicting user configuration must not widen the operation to another branch or tag.
                    await RunGit("config", "push.default", "matching");
                    await RunGit("config", "remote.origin.push", "refs/heads/other:refs/heads/other");
                    await RunGit("config", "remote.origin.mirror", "true");
                    await RunGit("config", "push.followTags", "true");
                    await RunGit("tag", "-a", "should-stay-local", "-m", "Keep this tag local");
                    await File.WriteAllTextAsync(Path.Combine(repo, "push.txt"), "push this\n");
                    await RunGit("add", "push.txt");
                    // Push the existing commit, without following any other branch or tag.

                    await RunGit("commit", "-m", "feat: prepare pending local commit");
                    await RunGit("branch", "-f", "other", "HEAD");
                    var pending = await ReadHead(repo, "HEAD");
                    var pushed = await GitRepository.PushAsync(repo, repositoryRoot, runner);
                    if (!pushed.Success || await ReadHead(repo, "HEAD") != pending
                        || await ReadHead(remote, "refs/heads/published") != pending)
                        throw new Exception("Clean commit-and-push did not publish the existing commit without creating another.");
                    var remoteRefs = await runner.RunAsync(git, ["for-each-ref", "--format=%(refname)"], remote);
                    if (await ReadHead(remote, "refs/heads/other") != otherHead
                        || remoteRefs.Output.Contains("refs/tags/", StringComparison.Ordinal)
                        || remoteRefs.Output.Contains("refs/heads/main", StringComparison.Ordinal))
                        throw new Exception("Push changed unrelated refs due to matching, mirror, follow-tags or remote push configuration.");

                    // An invalid push URL proves no-op paths never launch a push or contact a remote.
                    await RunGit("config", "remote.origin.pushurl", Path.Combine(remote, "missing.git"));
                    var noOp = await GitRepository.PushAsync(repo, repositoryRoot, runner);
                    if (noOp.FailureKey != "nothing-to-push") throw new Exception("An up-to-date branch attempted a push.");
                    await RunGit("config", "--unset", "remote.origin.pushurl");
                    await RunGit("commit", "--allow-empty", "-m", "local divergence");
                    var partialHead = await ReadHead(repo, "HEAD");

                    // A divergent remote must reject, never force-overwrite the remote commit.
                    await RunGit("checkout", "-b", "divergent", pending);
                    await File.WriteAllTextAsync(Path.Combine(repo, "divergent.txt"), "remote-only commit\n");
                    await RunGit("add", "divergent.txt");
                    await RunGit("commit", "-m", "fix: create remote divergence");
                    var divergent = await ReadHead(repo, "HEAD");
                    await RunGit("-c", "remote.origin.mirror=false", "push", "--force", "--no-follow-tags", "origin", "divergent:published");
                    await RunGit("checkout", "main");
                    var pushLog = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    var rejected = await GitRepository.PushAsync(repo, repositoryRoot, new ProcessRunner(pushLog.Enqueue));
                    // Git's private rejection names the remote path; the public log must only describe the outcome.
                    if (!pushLog.Any(line => line.StartsWith("Git push: stage=transport result=push-non-fast-forward exit=", StringComparison.Ordinal))
                        || pushLog.Any(line => line.Contains(Path.GetFileName(remote), StringComparison.Ordinal)))
                        throw new Exception("The push log omitted the rejection category or disclosed the remote destination.");
                    if (rejected.Success || rejected.FailureKey != "push-non-fast-forward"
                        || await ReadHead(remote, "refs/heads/published") != divergent
                        || await ReadHead(repo, "HEAD") != partialHead)
                        throw new Exception("A divergent upstream was not rejected without changing either branch.");
                    await RunGit("config", "pull.rebase", "true");
                    await RunGit("config", "rebase.autoStash", "true");
                    var pull = await GitRepository.PullAsync(repo, repositoryRoot, "main", runner);
                    if (pull.FailureKey != "pull-failed" || await ReadHead(repo, "HEAD") != partialHead)
                        throw new Exception("Pull did not refuse divergent history.");
                    var collision = Path.Combine(repo, "divergent.txt");
                    await File.WriteAllTextAsync(collision, "keep untracked content");
                    if ((await Branch("main", "divergent")).Success || await ReadHead(repo, "HEAD") != partialHead
                        || await File.ReadAllTextAsync(collision) != "keep untracked content")
                        throw new Exception("Branch switch overwrote a conflicting worktree file.");
                    await RunGit("checkout", "--detach");
                    var detached = await GitRepository.PushAsync(repo, repositoryRoot, runner, expectedTarget: first);
                    if (detached.Success || detached.FailureKey != "branch-unavailable")
                        throw new Exception("Push accepted a detached HEAD.");

                    // Switch back to main for the extended Phase 1 Git operations checks.
                    await RunGit("checkout", "main");
                    File.Delete(collision);

                    // Unstage all without changing working tree files.
                    var unstageFile = Path.Combine(repo, "unstage-all.txt");
                    await File.WriteAllTextAsync(unstageFile, "keep on disk\n");
                    await RunGit("add", "unstage-all.txt");
                    var unstageAll = await GitRepository.ChangeIndexAsync(repo, repositoryRoot, "main", null, unstage: true, runner);
                    if (!unstageAll.Success || !File.Exists(unstageFile)
                        || (await runner.RunAsync(git, ["diff", "--cached", "--name-only"], repo)).Output.Trim().Length != 0)
                        throw new Exception("UnstageAll failed or modified the working tree.");
                    File.Delete(unstageFile);

                    // Commit with optional multi-line body.
                    var bodyFile = Path.Combine(repo, "body-commit.txt");
                    await File.WriteAllTextAsync(bodyFile, "with body\n");
                    await RunGit("add", "body-commit.txt");
                    var withBody = await GitRepository.CommitStagedAsync(repo, repositoryRoot, "feat: add body",
                        runner, expectedBranch: "main", body: "Line one\nLine two");
                    var fullMsg = (await runner.RunAsync(git, ["log", "-1", "--format=%B"], repo)).Output.Trim();
                    if (!withBody.Success || !fullMsg.Contains("feat: add body", StringComparison.Ordinal)
                        || !fullMsg.Contains("Line one", StringComparison.Ordinal)
                        || !fullMsg.Contains("Line two", StringComparison.Ordinal))
                        throw new Exception("CommitStagedAsync did not record the commit body: " + fullMsg);

                    // DiscardFileAsync: MM preserves staged changes while reverting unstaged worktree edits.
                    await File.WriteAllTextAsync(bodyFile, "staged line\n");
                    await RunGit("add", "body-commit.txt");
                    await File.WriteAllTextAsync(bodyFile, "staged line\nunstaged line\n");
                    var mmStatus = await GitRepository.ReadAsync(repo, runner, includeDiffs: false);
                    var mmEntry = mmStatus.Entries.Single(e => e.RelativePath == "body-commit.txt");
                    var discardMm = await GitRepository.DiscardFileAsync(repo, repositoryRoot, "main", mmEntry, useRecycleBin: true, runner);
                    if (!discardMm.Success || (await File.ReadAllTextAsync(bodyFile)).Trim() != "staged line"
                        || (await runner.RunAsync(git, ["show", ":body-commit.txt"], repo)).Output.Trim() != "staged line")
                        throw new Exception("DiscardFileAsync did not preserve staged changes on MM file.");
                    await RunGit("reset", "--quiet", "--", "body-commit.txt");
                    await RunGit("restore", "--worktree", "--", "body-commit.txt");

                    // DiscardFileAsync: restores a deleted tracked file.
                    File.Delete(bodyFile);
                    var delStatus = await GitRepository.ReadAsync(repo, runner, includeDiffs: false);
                    var delEntry = delStatus.Entries.Single(e => e.RelativePath == "body-commit.txt");
                    var discardDel = await GitRepository.DiscardFileAsync(repo, repositoryRoot, "main", delEntry, useRecycleBin: true, runner);
                    if (!discardDel.Success || !File.Exists(bodyFile))
                        throw new Exception("DiscardFileAsync did not restore a deleted tracked file.");

                    // DiscardFileAsync: untracked uses recycle bin and never falls back to permanent delete on Unsupported.
                    var untrackedDiscard = Path.Combine(repo, "untracked-discard.txt");
                    await File.WriteAllTextAsync(untrackedDiscard, "trash me\n");
                    var prevRecycle = FileOperation.RecycleHandlerForCheck;
                    try
                    {
                        var recycledPath = "";
                        FileOperation.RecycleHandlerForCheck = (_, _) => Task.FromResult(new FileOperationResult(FileOperationResultKind.Unsupported, "no trash"));
                        var uStatus = await GitRepository.ReadAsync(repo, runner, includeDiffs: false);
                        var uEntry = uStatus.Entries.Single(e => e.RelativePath == "untracked-discard.txt");
                        var refusedRecycle = await GitRepository.DiscardFileAsync(repo, repositoryRoot, "main", uEntry, useRecycleBin: true, runner);
                        if (refusedRecycle.Success || refusedRecycle.FailureKey != "discard-recycle-unsupported" || !File.Exists(untrackedDiscard))
                            throw new Exception("DiscardFileAsync fell back to permanent deletion when recycle bin was unsupported.");

                        FileOperation.RecycleHandlerForCheck = (p, _) =>
                        {
                            recycledPath = p;
                            File.Delete(p);
                            return Task.FromResult(new FileOperationResult(FileOperationResultKind.Succeeded));
                        };
                        var trashed = await GitRepository.DiscardFileAsync(repo, repositoryRoot, "main", uEntry, useRecycleBin: true, runner);
                        if (!trashed.Success || File.Exists(untrackedDiscard) || !recycledPath.EndsWith("untracked-discard.txt", StringComparison.Ordinal))
                            throw new Exception("DiscardFileAsync did not move untracked file through recycle handler.");
                    }
                    finally
                    {
                        FileOperation.RecycleHandlerForCheck = prevRecycle;
                    }

                    // UndoLastCommitAsync: succeeds when ahead > 0, keeping changes staged.
                    await File.AppendAllTextAsync(bodyFile, "undo check\n");
                    await RunGit("add", "body-commit.txt");
                    await RunGit("commit", "-m", "feat: commit to undo");
                    var headBeforeUndo = await ReadHead(repo, "HEAD");
                    var undone = await GitRepository.UndoLastCommitAsync(repo, repositoryRoot, "main", runner);
                    if (!undone.Success || await ReadHead(repo, "HEAD") == headBeforeUndo
                        || !(await runner.RunAsync(git, ["diff", "--cached", "--name-only"], repo)).Output.Contains("body-commit.txt", StringComparison.Ordinal))
                        throw new Exception("UndoLastCommitAsync did not soft-reset the last unpushed commit.");
                    await RunGit("commit", "-m", "feat: recommit after undo check");

                    // ReadRefsAsync & CheckoutRefAsync (create from base ref, detached tag checkout, annotated tag metadata).
                    var refs = await GitRepository.ReadRefsAsync(repositoryRoot, runner, includeTags: true);
                    var annotatedTag = refs.FirstOrDefault(r => r.Kind == GitRefKind.Tag && r.Name == "should-stay-local");
                    if (!refs.Any(r => r.Kind == GitRefKind.LocalBranch && r.Name == "main" && r.IsCurrent && r.ShortOid.Length > 0 && r.CommittedAt is not null && !string.IsNullOrEmpty(r.Author) && !string.IsNullOrEmpty(r.Subject))
                        || annotatedTag is null || annotatedTag.CommittedAt is null || string.IsNullOrEmpty(annotatedTag.Author)
                        || annotatedTag.Subject != "Keep this tag local")
                        throw new Exception("ReadRefsAsync did not return expected branch/annotated-tag metadata.");
                    var createdFrom = await GitRepository.ChangeBranchAsync(repo, repositoryRoot, "main", "from-tag", create: true, runner, startPoint: "should-stay-local");
                    if (!createdFrom.Success || (await GitRepository.ReadAsync(repo, runner, includeDiffs: false)).Branch != "from-tag")
                        throw new Exception("ChangeBranchAsync with startPoint failed.");
                    var detachedTag = await GitRepository.CheckoutRefAsync(repo, repositoryRoot, "from-tag", "should-stay-local", GitRefKind.Tag, detach: true, runner);
                    if (!detachedTag.Success || (await GitRepository.ReadAsync(repo, runner, includeDiffs: false)).Branch != "HEAD (no branch)")
                        throw new Exception("CheckoutRefAsync on tag did not detach HEAD.");
                    await GitRepository.CheckoutRefAsync(repo, repositoryRoot, "HEAD (no branch)", "main", GitRefKind.LocalBranch, detach: false, runner);

                    // FetchAsync against local bare remote succeeds.
                    var fetched = await GitRepository.FetchAsync(repo, repositoryRoot, "main", runner);
                    if (!fetched.Success)
                        throw new Exception("FetchAsync failed on valid local bare remote: " + fetched.Detail);

                    // SanitizeRemoteUrl, TryToWebUrl, and ReadRemotesAsync.
                    if (GitRepository.SanitizeRemoteUrl("https://user:secret@github.com/axmolengine/axmol-hub.git") != "https://github.com/axmolengine/axmol-hub.git")
                        throw new Exception("SanitizeRemoteUrl did not strip HTTP credentials.");
                    if (!GitRepository.TryToWebUrl("git@github.com:axmolengine/axmol-hub.git", out var scpWeb) || scpWeb != "https://github.com/axmolengine/axmol-hub")
                        throw new Exception("TryToWebUrl did not convert SCP remote URL: " + scpWeb);
                    if (!GitRepository.TryToWebUrl("https://user:tok@github.com/axmolengine/axmol-hub.git", out var httpsWeb) || httpsWeb != "https://github.com/axmolengine/axmol-hub")
                        throw new Exception("TryToWebUrl did not convert HTTPS remote URL: " + httpsWeb);
                    if (!GitRepository.TryToWebUrl("ssh://git@github.com/axmolengine/axmol-hub.git", out var sshWeb) || sshWeb != "https://github.com/axmolengine/axmol-hub")
                        throw new Exception("TryToWebUrl did not convert SSH remote URL: " + sshWeb);
                    if (GitRepository.TryToWebUrl("ssh://git@example.invalid:2222/org/repo.git", out _)
                        || GitRepository.TryToWebUrl("/tmp/local-repo.git", out _)
                        || GitRepository.TryToWebUrl("file:///tmp/local-repo.git", out _))
                        throw new Exception("TryToWebUrl converted an unsupported remote URL.");
                    await RunGit("remote", "add", "upstream", "git@github.com:axmolengine/axmol-hub.git");
                    var remotes = await GitRepository.ReadRemotesAsync(repositoryRoot, runner);
                    if (remotes.Count < 2 || remotes[0].Name != "origin" || remotes[0].WebUrl is not null
                        || remotes[1].Name != "upstream" || remotes[1].WebUrl != "https://github.com/axmolengine/axmol-hub")
                        throw new Exception("ReadRemotesAsync did not order origin first or compute web URLs properly.");
                }
                finally
                {
                    try { AiWorkspaceChecks.WipeRepository(remote); } catch (IOException) { }
                }
            }
            finally
            {
                try { AiWorkspaceChecks.WipeRepository(repo); } catch (IOException) { }
            }

            async Task RunGit(params string[] arguments)
            {
                var result = await runner.RunAsync(git, arguments, repo);
                if (result.ExitCode != 0) throw new Exception("Git fixture failed: " + result.Error + result.Output);
            }

            async Task<string> ReadHead(string directory, string reference)
            {
                var result = await runner.RunAsync(git, ["rev-parse", "--verify", reference], directory);
                if (result.ExitCode != 0) throw new Exception("Git fixture ref could not be read: " + result.Error);
                return result.Output.Trim();
            }
        }
        else
        {
            Console.WriteLine("SKIP: git executable unavailable; repository commit fixture not run.");
        }
        // Clone URL protocol allowlist, folder extraction, progress parsing, and prospective workspace protection.
        foreach (var (url, expected) in new[]
                 {
                     ("https://github.com/axmolengine/axmol-hub.git", "axmol-hub"),
                     ("https://github.com/axmolengine/axmol-hub/", "axmol-hub"),
                     ("ssh://git@github.com/axmolengine/axmol-hub.git", "axmol-hub"),
                     ("git@github.com:axmolengine/axmol-hub.git", "axmol-hub"),
                     ("git://example.invalid/repo.git", "repo"),
                 })
        {
            if (!GitRepository.TryParseCloneFolderName(url, out var folder) || folder != expected)
                throw new Exception("Valid clone URL was rejected or misparsed: " + url);
        }
        foreach (var bad in new[] { "", "-u=evil", "file:///tmp/repo", "ext::sh -c id", "https://github.com/a/b?x=1", "https://github.com/a/.git", "https://github.com/a/.." })
        {
            if (GitRepository.TryParseCloneFolderName(bad, out _))
                throw new Exception("Unsafe or invalid clone URL was accepted: " + bad);
        }
        var receiving = GitRepository.ParseCloneProgress("stderr: Receiving objects:  42% (10/24), 1.0 MiB");
        var updating = GitRepository.ParseCloneProgress("stderr: Updating files:  30% (257148/853623)");
        var deltas = GitRepository.ParseCloneProgress("stderr: Resolving deltas: 100% (5/5), done.");
        var checkout = GitRepository.ParseCloneProgress("Checking out files:  80%");
        var carriageUpdates = GitRepository.ParseCloneProgress(
            "stderr: Updating files: 30% (10/30)\rUpdating files: 32% (12/30)");
        var remoteProgress = GitRepository.ParseCloneProgress("stderr: remote: Receiving objects: 100% (5/5), done.");
        if (receiving is not { StageKey: "GitReceivingObjects", Percent: 42, Current: 10, Total: 24 }
            || updating is not { StageKey: "GitUpdatingFiles", Percent: 30, Current: 257148, Total: 853623 }
            || deltas is not { StageKey: "GitResolvingDeltas", Percent: 100, Current: 5, Total: 5 }
            || checkout is not { StageKey: "GitCheckingOutFiles", Percent: 80, Current: null, Total: null }
            || carriageUpdates is not { StageKey: "GitUpdatingFiles", Percent: 32, Current: 12, Total: 30 }
            || remoteProgress is not null)
            throw new Exception("Clone progress lines were not parsed accurately.");
        var dataRoot = Path.Combine(root, "clone-guard-data");
        var guards = new WorkspaceGuards(dataRoot, [Path.Combine(dataRoot, "engines", "3.0")], null);
        if (WorkspacePaths.IsProtectedNewWorkspace(Path.Combine(dataRoot, "projects", "axmol-hub"), guards)
            || !WorkspacePaths.IsProtectedNewWorkspace(Path.Combine(dataRoot, "ai", "axmol-hub"), guards)
            || !WorkspacePaths.IsProtectedNewWorkspace(Path.Combine(dataRoot, "engines", "3.0", "repo"), guards)
            || !WorkspacePaths.IsProtectedNewWorkspace(Path.Combine(dataRoot, "projects", ".git"), guards))
            throw new Exception("Prospective clone target protection boundary failed.");

        Console.WriteLine("PASS: commit-summary parsing and legacy defaults; commit preserves unstaged content; first push sets upstream, tracked push is scoped and non-forced, pull rejects divergence, switch preserves worktree content.");
        return;
    }

    // Use Git's actual credential protocol with a fake token and no network.
    private static async Task CheckGitHubCredentialCacheAsync(string git, string repo, string url)
    {
        const string token = "offline_fixture_token";
        var runner = new ProcessRunner(_ => { });
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = HostEnvironment.PathValue, ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = "/dev/null",
            ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_ASKPASS"] = "",
        };
        var cache = new GitPushCredentialCache(git);
        var options = cache.GitOptions(url);
        Task<ProcessResult> Read(string requested) => runner.RunAsync(git, [.. options, "credential", "fill"], repo,
            environment: environment, timeout: TimeSpan.FromSeconds(10), standardInput: $"url={requested}\n\n");
        await using (cache)
        {
            if (await cache.TryStoreAsync(url, token + "\npassword=invalid", default) != "invalid-input"
                || await cache.TryStoreAsync(url, token, default) is not null)
                throw new Exception("Could not seed the private Git credential cache safely.");
            var matching = await Read(url + "/");
            if (matching.ExitCode != 0 || !matching.Output.Split('\n').Contains("password=" + token))
                throw new Exception("Git did not retrieve the temporary credential for the matching repository.");
            await RequireUnavailable("https://github.com/owner/different.git");
            await RequireUnavailable("https://example.invalid/owner/repo.git");
        }
        await RequireUnavailable(url);
        Console.WriteLine("PASS: Linux Git credentials are scoped to the matching HTTPS repository and removed after the operation.");

        async Task RequireUnavailable(string requested)
        {
            var refused = await Read(requested);
            if (refused.ExitCode == 0 || refused.Output.Contains(token, StringComparison.Ordinal))
                throw new Exception("Git credential remained accessible outside its repository or after cache disposal.");
        }
    }
}
