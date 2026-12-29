using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using AxmolHub.Core;
using static AxmolHub.ShellCheckSupport;

namespace AxmolHub;

internal sealed class ShellGitWorkflowChecks(CheckReport report, Action<bool, string> check)
{
    internal async Task VerifyAsync()
    {
        if (CommandShells.Resolve("git") is not { } git) { report.Skip("Git 不可用，跳过工作区 Git 检查"); return; }
        var root = ScratchDirectory.Resolve("workspace-git", Guid.NewGuid().ToString("N"));
        var repo = Path.Combine(root, "repository");
        Directory.CreateDirectory(repo);
        var runner = new ProcessRunner(_ => { });
        async Task<string> Git(params string[] args)
        {
            var result = await runner.RunAsync(git, args, repo);
            if (result.ExitCode != 0) throw new Exception(result.Error);
            return result.Output.Trim();
        }
        var host = new Window { Title = "Git Changes verification", Width = 300, Height = 440 };
        using var fixture = new ShellCheckFixture(host);
        try
        {
            await Git("init", "-b", "main");
            await Git("config", "user.name", "Hub check");
            await Git("config", "user.email", "hub@example.invalid");
            await Git("config", "commit.gpgsign", "false");
            var hooks = Path.Combine(root, "hooks");
            Directory.CreateDirectory(hooks);
            await Git("config", "core.hooksPath", hooks);
            await Git("commit", "--allow-empty", "-m", "baseline");
            var bare = Path.Combine(root, "remote.git");
            await Git("init", "--bare", bare);
            await Git("remote", "add", "origin", bare);
            await Git("push", "-u", "origin", "main");
            await Git("remote", "add", "web", "git@github.com:axmolengine/axmol-hub.git");
            await Git("config", "remote.origin.pushurl", Path.Combine(root, "missing.git"));
            var path = Path.Combine(repo, "sample.txt");
            var shell = fixture.OpenShell(Path.Combine(root, "hub"));
            shell.Show();
            var chat = shell.Chat;
            bool Dot(string key) => ThemeProbe.IsToken(shell.StatusDot.Fill, key);
            chat.SelectWorkspaceRoot(repo);
            shell.NavigateTo("Assistant");
            shell.OpenInspector("changes");
            var inspector = shell.InspectorPaneForCheck!;
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Entries.Count == 0);
            shell.ClickInspectorToggleForCheck();
            await File.WriteAllTextAsync(path, "selected\n");
            shell.ClickInspectorToggleForCheck();
            await WaitForConditionAsync(() => inspector.RepoRowCountForCheck == 1);
            var anchor = inspector.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "GitMenuButton");
            void Click(string key)
            {
                anchor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var menu = (MenuFlyout)Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(anchor)!;
                if (!menu.IsOpen) throw new Exception("Git button did not open its menu.");
                var choice = menu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, key));
                if (TopLevel.GetTopLevel(choice) is null || !choice.IsEffectivelyVisible || choice.Bounds.Width <= 0)
                    throw new Exception("Git command was not displayed: " + key);
                if (!choice.IsEnabled) throw new Exception("Unexpected disabled command: " + key);
                choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }

            // Verify Remote submenu exposes Copy/Open with correct web-URL gating and old branch entries are gone.
            anchor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var inspectMenu = (MenuFlyout)Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(anchor)!;
            var hasRemovedItems = inspectMenu.Items.OfType<MenuItem>()
                .Any(m => Equals(m.Tag, "GitCreateBranch") || Equals(m.Tag, "GitSwitchBranch") || Equals(m.Tag, "GitDiscardAll"));
            var remoteMenu = inspectMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, "GitRemoteMenu"));
            await WaitForConditionAsync(() => remoteMenu.IsEnabled);
            var fetchItem = remoteMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, "GitFetch"));
            var originCopy = remoteMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, "GitRemoteCopy:origin"));
            var originOpen = remoteMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, "GitRemoteOpen:origin"));
            var webOpen = remoteMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, "GitRemoteOpen:web"));
            check(!hasRemovedItems && fetchItem.IsEnabled && originCopy.IsEnabled && !originOpen.IsEnabled && webOpen.IsEnabled,
                "Git 菜单已收口为检出到入口且移除全部放弃，Remote 子菜单正确区分可打开的网页远端与本地远端");
            inspectMenu.Hide();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Click("GitStageAll");
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Entries.Single().IndexState == "A");
            Click("GitUnstageAll");
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Entries.Single().IndexState == "?");
            Click("GitStageAll");
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Entries.Single().IndexState == "A");
            await File.AppendAllTextAsync(path, "not selected\n");
            inspector.ClickRepoRefreshForCheck();
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Entries.Single().WorktreeState == "M");

            // Verify file-level discard button exists on unstaged/dirty row.
            await WaitForConditionAsync(() => inspector.FirstRepoRowForCheck?.GetLogicalDescendants()
                .OfType<Button>().Any(b => Equals(b.Tag, "GitDiscardFile")) == true);
            var discardButton = inspector.FirstRepoRowForCheck!.GetLogicalDescendants()
                .OfType<Button>().Single(b => Equals(b.Tag, "GitDiscardFile"));
            discardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForConditionAsync(() => shell.OwnedWindows.OfType<HubDialog>().Any());
            var discardDialog = shell.OwnedWindows.OfType<HubDialog>().Single();
            var confirmDiscard = discardDialog.GetLogicalDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("primary"));
            confirmDiscard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForConditionAsync(() => TaskQueue.Instance.ActiveMutating is not null || File.ReadAllText(path).Trim() == "selected");
            if (TaskQueue.Instance.ActiveMutating is { } discardTask) await discardTask.Completion;
            await WaitForConditionAsync(() => File.ReadAllText(path).Trim() == "selected");
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Entries.Single().WorktreeState == " ");
            check((await File.ReadAllTextAsync(path)).Trim() == "selected"
                && (await Git("show", ":sample.txt")).Trim() == "selected",
                "文件行撤销修改经确认弹窗还原工作区且保留已暂存内容");

            await File.AppendAllTextAsync(path, "not selected\n");
            var hook = Path.Combine(hooks, "pre-commit");
            await File.WriteAllTextAsync(hook, "#!/bin/sh\nsleep 1\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var flyout = inspector.GitTitleFlyoutForCheck;
            TextBox Title() => ((Control)flyout.Content!).GetLogicalDescendants().OfType<TextBox>()
                .Single(t => t.Name == "GitCommitTitleBox");
            void Key(Avalonia.Input.Key key) => Title().RaiseEvent(new Avalonia.Input.KeyEventArgs
                { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = key });
            Click("CommitSummaryAction");
            await WaitForConditionAsync(() => flyout.IsOpen && flyout.Content is Control);
            Title().Text = "Commit selection";
            Key(Avalonia.Input.Key.Escape);
            if (flyout.IsOpen) throw new Exception("Escape did not dismiss the commit editor.");

            // Open VS Code-style Checkout palette reusing GlobalSearchOverlayHost and create "topic".
            Click("GitCheckoutTo");
            await WaitForConditionAsync(() => shell.GlobalSearchOverlayVisibleForCheck && shell.GlobalSearchViewForCheck is { IsPickerMode: true });
            var palette = shell.GlobalSearchViewForCheck!;
            await palette.PendingAsyncSearchForCheck;
            if (palette.VisibleItems.Count(i => i.Id == "git:new-branch") != 1)
                throw new Exception("Checkout palette duplicated GitActions rows after async load.");
            if (!palette.ExecuteById("git:new-branch")) throw new Exception("Create new branch action missing in checkout palette.");
            palette.SetQuery("topic");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (!palette.ExecuteById("git:create-confirm")) throw new Exception("Create branch confirmation missing.");
            await (TaskQueue.Instance.ActiveMutating ?? throw new Exception("No branch creation task")).Completion;
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Branch == "topic");

            // Reopen via clickable header branch button, filter "main", verify snippet metadata, and switch back.
            var branchButton = inspector.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "GitBranchButton");
            branchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForConditionAsync(() => shell.GlobalSearchOverlayVisibleForCheck && shell.GlobalSearchViewForCheck is { IsPickerMode: true });
            var switchPalette = shell.GlobalSearchViewForCheck!;
            await switchPalette.PendingAsyncSearchForCheck;
            switchPalette.SetQuery("main");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var mainItem = switchPalette.VisibleItems.Single(i => i.Id == "git:ref:refs/heads/main");
            check(mainItem.Snippet?.Contains("baseline", StringComparison.Ordinal) == true && switchPalette.IsPickerMode,
                "检出浮窗复用全局搜索覆盖层，支持搜索过滤并显示分支最近提交摘要");
            if (!switchPalette.ExecuteById(mainItem.Id)) throw new Exception("Could not execute switch to main.");
            await (TaskQueue.Instance.ActiveMutating ?? throw new Exception("No branch switch task")).Completion;
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Branch == "main");

            Click("CommitSummaryAction");
            await WaitForConditionAsync(() => flyout.IsOpen && flyout.Content is Control);
            if (Title().Text != "Commit selection") throw new Exception("Draft lost between commit commands.");
            Key(Avalonia.Input.Key.ImeProcessed);
            if (!flyout.IsOpen || TaskQueue.Instance.ActiveMutating is not null) throw new Exception("Candidate confirmation submitted the draft.");
            ((Control)flyout.Content!).GetLogicalDescendants().OfType<Button>()
                .Single(b => b.Tag as string == "GitCommitPushSubmit")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var task = TaskQueue.Instance.ActiveMutating ?? throw new Exception("No Git task");
            shell.CloseInspector();
            check(task.StageKey == "GitCommitting" && task.Fill is null && !task.CanCancel && TaskQueue.Instance.Items.Contains(task) && Dot("Hub.StatusWorking"),
                "收起更改后提交仍占用底部同一不定进度任务，不可重复或中断");
            await task.Completion;
            var head = await Git("rev-parse", "HEAD");
            check(chat.ActiveConversation is null && task.StageKey == "GitPushing" && task.State == TaskQueue.Phase.Failed
                && Dot("Hub.DangerText") && !task.Retryable && task.Error!.Contains(HubStrings.Get("CommitPushPartialFailure"))
                && await Git("show", "HEAD:sample.txt") == "selected" && (await Git("diff")).Contains("not selected"),
                "无会话组合操作只提交暂存内容，推送失败不丢失提交");
            await Git("config", "--unset", "remote.origin.pushurl");
            shell.OpenInspector("repo");
            await WaitForConditionAsync(() => chat.RepositoryFor(repo)?.State.Ahead == 1);
            Click("GitRetryPush");
            await (TaskQueue.Instance.ActiveMutating ?? throw new Exception("No push retry")).Completion;
            var pushed = Dot("Hub.Success");
            Click("GitPull");
            var pull = TaskQueue.Instance.ActiveMutating ?? throw new Exception("No pull task");
            var pulling = Dot("Hub.StatusWorking");
            await pull.Completion;
            check(pushed && pulling && pull.State == TaskQueue.Phase.Done && Dot("Hub.Success")
                && await Git("rev-parse", "HEAD") == head && await Git("--git-dir=" + bare, "rev-parse", "main") == head,
                "重试仅推送当前分支，随后拉取时状态点转为琥珀黄，完成后恢复绿色");

            var provider = chat.AddProvider("Git shortcut check", "http://localhost:1234/v1", "offline-check-model", null, out _)
                ?? throw new Exception("Could not add the offline check model.");
            var session = chat.StartConversation(provider.Id);
            chat.SetWorkspaceRoot(session.Id, repo);
            chat.OpenConversation(session.Id);
            chat.SelectMode(ChatModes.Agent);
            var panel = new ChatPanel(chat);
            host.Content = panel;
            host.Width = 920;
            host.Show();
            int modelRequests = 0;
            chat.ClientOverride = (_, _) => new ScriptedChatClient([++modelRequests switch
            {
                1 => "Completed.\n\nCommit summary: fix: commit via shortcut",
                2 => "Ready for review.\nQuick actions: [{\"label\":\"Run verification\"},{\"action\":\"git:commit\"}]",
                _ => "Done for this check.",
            }]);
            if (!chat.TryEnqueueSend(session.Id, "Review the change", null, out var refusal)) throw new Exception(refusal);
            await WaitForIdleAsync(chat);
            panel.Reload();
            host.UpdateLayout();
            Button? Shortcut(string key) => panel.GetLogicalDescendants().OfType<Button>()
                .FirstOrDefault(button => Equals(button.Tag, key) && button.IsEffectivelyVisible);
            await WaitForConditionAsync(() => Shortcut("CommitPushSummaryAction") is not null);
            (Shortcut("CommitPushSummaryAction") ?? throw new Exception("Commit-and-push shortcut not shown: "
                + chat.ActiveConversation?.Messages.LastOrDefault()?.Text + " / " + chat.ActiveConversation?.LastNotice)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForConditionAsync(() => TaskQueue.Instance.ActiveMutating?.StageKey == "GitCommitting");
            var shortcutTask = TaskQueue.Instance.ActiveMutating ?? throw new Exception("No local shortcut task");
            await shortcutTask.Completion;
            var shortcutHead = await Git("rev-parse", "HEAD");
            check(modelRequests == 1 && shortcutTask.State == TaskQueue.Phase.Done && shortcutTask.StageKey == "GitPushing"
                && shortcutHead != head && await Git("--git-dir=" + bare, "rev-parse", "main") == shortcutHead
                && await Git("log", "-1", "--format=%s") == "fix: commit via shortcut" && await Git("diff") == "",
                "有摘要的会话快捷操作在同一底部任务中完成本地暂存、提交与推送");
            await File.AppendAllTextAsync(path, "agent path\n");
            if (!chat.TryEnqueueSend(session.Id, "Review again", null, out refusal)) throw new Exception(refusal);
            await WaitForIdleAsync(chat);
            panel.Reload();
            host.UpdateLayout();
            await WaitForConditionAsync(() => Shortcut("CommitSummaryAction") is not null);
            var strippedReply = chat.ActiveConversation?.Messages.LastOrDefault()?.Text == "Ready for review."
                && Shortcut(QuickActionKinds.Reply) is not null;
            (Shortcut("CommitSummaryAction") ?? throw new Exception("Commit shortcut not shown.")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForConditionAsync(() => modelRequests == 3);
            await WaitForIdleAsync(chat);
            panel.Reload();
            host.UpdateLayout();
            check(strippedReply && modelRequests == 3 && TaskQueue.Instance.ActiveMutating is null
                && await Git("rev-parse", "HEAD") == shortcutHead
                && Shortcut("CommitSummaryAction") is null && Shortcut(QuickActionKinds.Reply) is null,
                "没有摘要的动态快捷操作只走普通 AI 会话，不创建本地 Git 任务，无标记回复不再强挂 Git 按钮");
        }
        catch (Exception ex) { check(false, "工作区 Git 检查失败：" + ex); }
        finally { host.Close(); TaskQueue.Instance.ClearFinished(); }
    }
}
