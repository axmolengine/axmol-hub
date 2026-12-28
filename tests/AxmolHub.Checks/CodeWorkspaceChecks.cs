using System.Text;
using AxmolHub.Core;

internal static class CodeWorkspaceChecks
{
    internal static async Task RunAsync(string root, string[] args)
    {
        var folder = Path.Combine(root, "code-workspace", Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(folder, "ws");
        Directory.CreateDirectory(workspace);
        var guards = new WorkspaceGuards(Path.Combine(folder, "data"), []);
        var sandbox = WorkspaceSandbox.For(workspace);
        var passed = 0;
        var total = 0;
        // Each claim has its own result: a format failure must not conceal a later authorization failure.
        async Task Claim(string name, Func<Task> body)
        {
            total++;
            try { await body(); passed++; Console.WriteLine("PASS: " + name); }
            catch (Exception ex) { Console.WriteLine("FAIL: " + name + " — " + ex); }
        }
        void Require(bool condition, string observation)
        {
            if (!condition) throw new InvalidOperationException(observation);
        }
        TextReplaceResult Save(string path, TextFileSnapshot baseline, string text, Func<WorkspacePath>? resolve = null)
        {
            using var lease = TextFile.AcquireWrite(path);
            return lease.Save(resolve ?? (() => WorkspacePaths.ResolveWrite(sandbox, path, guards)), baseline, text);
        }

        // Byte identity and formatting are not covered by file_write's UTF-8-only output contract.
        await Claim("supported BOM/encoding survives changed saves; LF and EOF intent are explicit", () =>
        {
            foreach (var encoding in new Encoding[] { new UTF8Encoding(false, true), new UTF8Encoding(true, true),
                         new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
                         new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true) })
            {
                var path = Path.Combine(workspace, "format.txt");
                var bytes = encoding.GetPreamble().Concat(encoding.GetBytes("中😀\r\nlast")).ToArray();
                File.WriteAllBytes(path, bytes);
                var baseline = TextFile.Read(path);
                Require(baseline.State == TextFileState.Text && baseline.LineEndings == TextLineEndings.CrLf
                    && !baseline.EndsInNewline, $"{encoding.WebName}: {baseline.State}/{baseline.LineEndings}");
                var result = Save(path, baseline, baseline.Text + "!\r\n");
                var expected = encoding.GetPreamble().Concat(encoding.GetBytes("中😀\nlast!\n")).ToArray();
                Require(result.Verdict == TextReplaceVerdict.Written && File.ReadAllBytes(path).SequenceEqual(expected),
                    $"{encoding.WebName} BOM={baseline.HasBom}: {result}");
            }
            return Task.CompletedTask;
        });
        await Claim("unchanged save preserves original bytes, BOM and timestamp", () =>
        {
            var path = Path.Combine(workspace, "noop.txt");
            File.WriteAllBytes(path, new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes("a\r\nb\r")).ToArray());
            File.SetLastWriteTimeUtc(path, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
            var bytes = File.ReadAllBytes(path);
            var stamp = File.GetLastWriteTimeUtc(path);
            var baseline = TextFile.Read(path);
            var result = Save(path, baseline, baseline.Text);
            Require(result.Verdict == TextReplaceVerdict.Unchanged && File.GetLastWriteTimeUtc(path) == stamp
                && File.ReadAllBytes(path).SequenceEqual(bytes), result.ToString());
            return Task.CompletedTask;
        });
        await Claim("unsupported bytes, binary, empty, missing and input cap remain distinct", () =>
        {
            var path = Path.Combine(workspace, "bounds.txt");
            Require(TextFile.Read(path).State == TextFileState.Missing, "missing became empty");
            File.WriteAllBytes(path, []);
            Require(TextFile.Read(path).State == TextFileState.Text, "empty became missing");
            File.WriteAllBytes(path, [0xff, 0x80]);
            Require(TextFile.Read(path).State == TextFileState.UnsupportedEncoding, "invalid UTF-8 guessed a code page");
            File.WriteAllBytes(path, [0, 1, 2]);
            Require(TextFile.Read(path).State == TextFileState.Binary, "binary became editable");
            File.WriteAllBytes(path, new byte[17]);
            Require(TextFile.Read(path, 16).State == TextFileState.TooLarge, "cap read the whole file");
            return Task.CompletedTask;
        });
        await Claim("changed/deleted/created-on-disk conflict never overwrites the source", () =>
        {
            var path = Path.Combine(workspace, "conflict.txt");
            foreach (var disk in new string?[] { "same\n", "external", null })
            {
                File.WriteAllText(path, "same\r\n");
                var baseline = TextFile.Read(path);
                if (disk is null) File.Delete(path); else File.WriteAllText(path, disk);
                var result = Save(path, baseline, "buffer");
                Require(result.Verdict == TextReplaceVerdict.ChangedSince &&
                    (disk is null ? !File.Exists(path) : File.ReadAllText(path) == disk), $"{disk ?? "deleted"}: {result}");
            }
            var absent = TextFile.Read(path);
            File.WriteAllText(path, "appeared");
            Require(Save(path, absent, "buffer").Verdict == TextReplaceVerdict.ChangedSince
                && File.ReadAllText(path) == "appeared", "new file overwrite");
            return Task.CompletedTask;
        });
        await Claim("authorization and raw identity are rechecked after staging, with temp cleanup", () =>
        {
            var path = Path.Combine(workspace, "staging.txt");
            foreach (var revoke in new[] { true, false })
            {
                File.WriteAllText(path, "original");
                var baseline = TextFile.Read(path);
                var calls = 0;
                var result = Save(path, baseline, "buffer", () =>
                {
                    if (++calls == 2)
                    {
                        if (revoke) return WorkspacePath.Refuse(WorkspacePathVerdict.ReadOnlyRoot);
                        File.WriteAllText(path, "racing external");
                    }
                    return WorkspacePaths.ResolveWrite(sandbox, path, guards);
                });
                Require(result.Verdict == (revoke ? TextReplaceVerdict.RefusedPath : TextReplaceVerdict.ChangedSince)
                    && File.ReadAllText(path) == (revoke ? "original" : "racing external")
                    && !Directory.EnumerateFiles(workspace, "staging.txt.*.tmp").Any(), $"revoke={revoke}: {result}; calls={calls}");
            }
            return Task.CompletedTask;
        });
        await Claim("readonly/exact-file/protected/link boundaries apply to manual saves", () =>
        {
            var path = Path.Combine(workspace, "permission.txt");
            File.WriteAllText(path, "original");
            var baseline = TextFile.Read(path);
            var outside = WorkspaceSandbox.Empty with { Files = [new(path, FileGrantAccess.TextEdit)] };
            var readonlySandbox = new WorkspaceSandbox(null, [], [workspace]);
            Require(Save(path, baseline, "denied", () => WorkspacePaths.ResolveWrite(readonlySandbox, path, guards)).Verdict
                == TextReplaceVerdict.RefusedPath, "readonly grant wrote");
            Require(Save(path, baseline, "allowed", () => WorkspacePaths.ResolveWrite(outside, path, guards)).Verdict
                == TextReplaceVerdict.Written, "exact writable file refused");
            var neighbor = Path.Combine(workspace, "neighbor.txt");
            Require(Save(neighbor, TextFile.Read(neighbor), "denied", () => WorkspacePaths.ResolveWrite(outside, neighbor, guards)).Verdict
                == TextReplaceVerdict.RefusedPath, "file grant opened its neighbor");
            var protectedGuards = new WorkspaceGuards(workspace, []);
            Require(Save(path, TextFile.Read(path), "denied", () => WorkspacePaths.ResolveWrite(sandbox, path, protectedGuards)).Verdict
                == TextReplaceVerdict.RefusedPath, "protected root wrote");
            if (!OperatingSystem.IsWindows())
            {
                // A file link is not a writable text target, even when the link itself is inside the workspace.
                var outsideFolder = Path.Combine(folder, "outside");
                Directory.CreateDirectory(outsideFolder);
                var target = Path.Combine(outsideFolder, "target.txt");
                File.WriteAllText(target, "outside-content");
                var link = Path.Combine(workspace, "link.txt");
                File.CreateSymbolicLink(link, target);
                var linked = Save(link, TextFile.Read(link), "hub-text");
                Require(linked.Verdict == TextReplaceVerdict.RefusedPath && File.ReadAllText(target) == "outside-content",
                    $"a save through a file link was not refused: {linked}");
            }
            else Console.WriteLine("SKIP: symlink creation requires a Windows host privilege not assumed by this fixture.");
            return Task.CompletedTask;
        });
        await Claim("Hub writers serialize; stale editor baseline loses to completed AI write without a new revision", async () =>
        {
            var path = Path.Combine(workspace, "concurrent.txt");
            File.WriteAllText(path, "original");
            var baseline = TextFile.Read(path);
            var tools = new WorkspaceTools(new WorkspaceToolScope(workspace, guards, guards.DataRoot, "code-check", [], null, null));
            var holding = TextFile.AcquireWrite(path);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = Task.Run(() => { started.SetResult(); return tools.FileWrite("concurrent.txt", "original", "AI"); });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Require(!task.IsCompleted && File.ReadAllText(path) == "original", "writer passed the held gate");
            }
            finally { holding.Dispose(); }
            var result = await task.WaitAsync(TimeSpan.FromSeconds(10));
            var id = ChatChangeStore.IdFromResult(result);
            Require(id is not null, result);
            Require(Save(path, baseline, "manual").Verdict == TextReplaceVerdict.ChangedSince
                && File.ReadAllText(path) == "AI", "stale editor overwrote AI");
            var fresh = TextFile.Read(path);
            Require(Save(path, fresh, "manual").Verdict == TextReplaceVerdict.Written, "fresh manual save failed");
            Require(ChatChangeStore.ForConversation(guards.DataRoot, "code-check").Count == 1, "manual save entered AI ledger");
            var undo = ChatChangeStore.Restore(guards.DataRoot, "code-check", id!, sandbox, guards, out _, out _);
            Require(undo == UndoVerdict.ChangedSince && File.ReadAllText(path) == "manual", "AI undo overwrote manual text: " + undo);
        });
        await Claim("Unix mode survives replacement; failed replacement leaves original and no temporary file", () =>
        {
            var path = Path.Combine(workspace, "mode.txt");
            File.WriteAllText(path, "original");
            if (!OperatingSystem.IsWindows())
            {
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead;
                File.SetUnixFileMode(path, mode);
                Require(Save(path, TextFile.Read(path), "saved").Verdict == TextReplaceVerdict.Written
                    && File.GetUnixFileMode(path) == mode, "Unix executable/read bits lost");
            }
            else Console.WriteLine("SKIP: Unix mode is not a Windows filesystem contract.");
            var baseline = TextFile.Read(path);
            var failingEncoding = new UTF8Encoding(false, true);
            using var lease = TextFile.AcquireWrite(path);
            var result = lease.Replace(() => WorkspacePaths.ResolveWrite(sandbox, path, guards), File.ReadAllBytes(path), "\ud800", failingEncoding);
            Require(result.Verdict == TextReplaceVerdict.Failed && File.ReadAllText(path) == baseline.Text
                && !Directory.EnumerateFiles(workspace, "mode.txt.*.tmp").Any(), result.ToString());
            return Task.CompletedTask;
        });
        if (CommandShells.Resolve("git") is not { } git)
        {
            total++;
            Console.WriteLine("FAIL: Git two-side reads — git is not installed on this host");
        }
        else
        {
            var log = new StringBuilder();
            var runner = new ProcessRunner(line => log.Append('\n').Append(line));
            var repo = Path.Combine(folder, "repo");
            Directory.CreateDirectory(repo);
            async Task<ProcessResult> RunGit(params string[] arguments) =>
                await runner.RunAsync(git, arguments, repo);
            async Task AssertGit(params string[] arguments)
            {
                var result = await RunGit(arguments);
                Require(result.ExitCode == 0, $"git {string.Join(' ', arguments)}: {result.Error}");
            }
            await AssertGit("init", "-b", "main");
            await AssertGit("config", "user.name", "Axmol Hub Check");
            await AssertGit("config", "user.email", "hub-check@example.invalid");
            const string Head = "HEAD-MARKER\n";
            const string Index = "INDEX-MARKER\n";
            const string Worktree = "WORKTREE-MARKER\n";
            File.WriteAllText(Path.Combine(repo, "three-way.txt"), Head);
            File.WriteAllText(Path.Combine(repo, "crlf.txt"), "one\r\ntwo");
            File.WriteAllText(Path.Combine(repo, "gone.txt"), "gone soon\n");
            File.WriteAllText(Path.Combine(repo, "with space:100%*x.txt"), "special\n");
            File.WriteAllBytes(Path.Combine(repo, "binary.bin"), [0, 1, 2, 3]);
            File.WriteAllText(Path.Combine(repo, "big.txt"), new string('x', 4096));
            File.WriteAllText(Path.Combine(repo, "from.txt"), "rename body\n");
            const string HunkHead = "one\ntwo\nthree\nfour\nfive\nsix\nseven\n";
            File.WriteAllText(Path.Combine(repo, "hunks.txt"), HunkHead);
            File.WriteAllText(Path.Combine(repo, "hunks.txt"), "one\ntwo\nthree\nfour\nfive\n");
            await AssertGit("add", ".");
            await AssertGit("commit", "-m", "chore: create fixture baseline");
            File.WriteAllText(Path.Combine(repo, "three-way.txt"), Index);
            await AssertGit("add", "three-way.txt");
            File.WriteAllText(Path.Combine(repo, "three-way.txt"), Worktree);
            File.WriteAllText(Path.Combine(repo, "hunks.txt"), "ONE\ntwo\nthree\nfour\nFIVE\n");
            File.WriteAllText(Path.Combine(repo, "untracked.txt"), "new\n");
            File.Delete(Path.Combine(repo, "gone.txt"));
            await AssertGit("mv", "from.txt", "to.txt");
            var repoRoot = repo;

            await Claim("file counts follow each status range, including renames and untracked text", async () =>
            {
                var entries = new[] { new GitStatusEntry("untracked.txt", "?", "?", true) };
                var staged = await GitRepository.ReadStatusStatsAsync(repoRoot, GitReviewScope.Staged, runner, entries);
                var unstaged = await GitRepository.ReadStatusStatsAsync(repoRoot, GitReviewScope.Unstaged, runner, entries);
                var uncommitted = await GitRepository.ReadStatusStatsAsync(repoRoot, GitReviewScope.Uncommitted, runner, entries);
                Require(staged.Files.GetValueOrDefault("three-way.txt") == new ChangeLineCounts(1, 1)
                    && staged.Files.GetValueOrDefault("to.txt") == new ChangeLineCounts(0, 0)
                    && !staged.Files.ContainsKey("untracked.txt")
                    && unstaged.Files.GetValueOrDefault("hunks.txt") == new ChangeLineCounts(2, 2)
                    && unstaged.Files.GetValueOrDefault("untracked.txt") == new ChangeLineCounts(1, 0)
                    && uncommitted.Files.GetValueOrDefault("three-way.txt") == new ChangeLineCounts(1, 1)
                    && uncommitted.Files.GetValueOrDefault("untracked.txt") == new ChangeLineCounts(1, 0),
                    "status range counts differ from the versions or omit a renamed/untracked file");
            });

            await Claim("commit and branch rows carry counts from their own comparisons", async () =>
            {
                var commit = await GitRepository.ReadCommitPathsAsync(repoRoot, "HEAD", runner);
                var branch = await GitRepository.ReadBranchRangePathsAsync(repoRoot, "HEAD", runner);
                Require(commit.IsReadable && commit.Paths.Any(path => path.RelativePath == "three-way.txt"
                            && path.Lines == new ChangeLineCounts(1, 0))
                    && branch.IsReadable && branch.Paths.Any(path => path.RelativePath == "hunks.txt"
                            && path.Lines == new ChangeLineCounts(2, 2)),
                    "commit or branch file counts do not match the selected comparison");
            });

            // HEAD=A, index=B, worktree=C: each range has to read its own pair, or staging semantics leak.
            await Claim("Work Tree reads index→disk and Index reads HEAD→index for one path", async () =>
            {
                var worktree = await GitRepository.ReadFileAsync(repoRoot, "three-way.txt", GitFileRange.WorkingTree, runner);
                Require(worktree.IsReadable && worktree.Old.Snapshot.Text == Index
                    && worktree.New.Snapshot.Text == Worktree && worktree.Old.Oid is { Length: 40 },
                    $"working tree: {worktree.Detail ?? $"{worktree.Old.Snapshot.Text}|{worktree.New.Snapshot.Text}"}");
                var index = await GitRepository.ReadFileAsync(repoRoot, "three-way.txt", GitFileRange.Index, runner);
                Require(index.IsReadable && index.Old.Snapshot.Text == Head && index.New.Snapshot.Text == Index,
                    $"index: {index.Detail ?? $"{index.Old.Snapshot.Text}|{index.New.Snapshot.Text}"}");
            });
            await Claim("Git hunk operations stage, unstage and revert one fixed hunk without touching its sibling", async () =>
            {
                var entry = new GitStatusEntry("hunks.txt", " ", "M", false);
                var working = await GitRepository.ReadFileAsync(repoRoot, entry.RelativePath, GitFileRange.WorkingTree, runner);
                var staged = await GitHunkOperations.ApplyAsync(repoRoot, entry, working, 0, DiffHunkAction.Stage, runner);
                Require(staged.Applied, "stage first hunk: " + staged.Detail);
                var stale = await GitHunkOperations.ApplyAsync(repoRoot, entry, working, 1, DiffHunkAction.Stage, runner);
                Require(!stale.Applied && stale.Detail.Contains("changed since", StringComparison.Ordinal),
                    "stale hunk comparison was not refused: " + stale.Detail);
                var afterStage = await GitRepository.ReadFileAsync(repoRoot, entry.RelativePath, GitFileRange.WorkingTree, runner);
                Require(afterStage.Old.Snapshot.Text == "ONE\ntwo\nthree\nfour\nfive\n"
                    && afterStage.New.Snapshot.Text == "ONE\ntwo\nthree\nfour\nFIVE\n",
                    "stage changed more than the selected hunk");
                var index = await GitRepository.ReadFileAsync(repoRoot, entry.RelativePath, GitFileRange.Index, runner);
                var unstaged = await GitHunkOperations.ApplyAsync(repoRoot, entry, index, 0, DiffHunkAction.Unstage, runner);
                Require(unstaged.Applied, "unstage first hunk: " + unstaged.Detail);
                var worktree = await GitRepository.ReadFileAsync(repoRoot, entry.RelativePath, GitFileRange.WorkingTree, runner);
                var reverted = await GitHunkOperations.ApplyAsync(repoRoot, entry, worktree, 1, DiffHunkAction.Revert, runner);
                Require(reverted.Applied, "revert second hunk: " + reverted.Detail);
                Require(File.ReadAllText(Path.Combine(repoRoot, "hunks.txt")) == "ONE\ntwo\nthree\nfour\nfive\n",
                    "revert changed a neighboring hunk or the index");
                Require(!Directory.EnumerateFiles(Path.GetTempPath(), "axmol-hub-hunk-*.patch").Any(),
                    "temporary native patch was not removed");
            });
            await Claim("Git hunk actions refuse untracked and binary inputs before mutation", async () =>
            {
                var untrackedEntry = new GitStatusEntry("untracked.txt", "?", "?", true);
                var untracked = await GitRepository.ReadFileAsync(repoRoot, untrackedEntry.RelativePath, GitFileRange.WorkingTree, runner);
                var untrackedBefore = File.ReadAllText(Path.Combine(repoRoot, "untracked.txt"));
                var refusedUntracked = await GitHunkOperations.ApplyAsync(repoRoot, untrackedEntry, untracked, 0,
                    DiffHunkAction.Stage, runner);
                Require(!refusedUntracked.Applied && File.ReadAllText(Path.Combine(repoRoot, "untracked.txt")) == untrackedBefore,
                    "untracked hunk was staged or changed: " + refusedUntracked.Detail);
                var binaryEntry = new GitStatusEntry("binary.bin", " ", "M", false);
                var binary = await GitRepository.ReadFileAsync(repoRoot, binaryEntry.RelativePath, GitFileRange.WorkingTree, runner);
                var refusedBinary = await GitHunkOperations.ApplyAsync(repoRoot, binaryEntry, binary, 0,
                    DiffHunkAction.Stage, runner);
                Require(!refusedBinary.Applied, "binary hunk was exposed to git apply");
            });
            await Claim("raw blob bytes keep EOL and a missing final newline", async () =>
            {
                var comparison = await GitRepository.ReadFileAsync(repoRoot, "crlf.txt", GitFileRange.Index, runner);
                var side = comparison.New.Snapshot;
                Require(comparison.IsReadable && side.Text == "one\r\ntwo" && side.LineEndings == TextLineEndings.CrLf
                    && !side.EndsInNewline && comparison.Old.Snapshot.Text == "one\r\ntwo",
                    $"crlf: {comparison.Detail ?? side.Text.Replace("\r", "\\r").Replace("\n", "\\n")}");
            });
            await Claim("existence is separate: untracked, deleted and empty are not the same answer", async () =>
            {
                var untracked = await GitRepository.ReadFileAsync(repoRoot, "untracked.txt", GitFileRange.WorkingTree, runner);
                Require(untracked.IsReadable && !untracked.Old.Exists && untracked.New.Exists
                    && untracked.New.Snapshot.Text == "new\n", $"untracked: {untracked.Detail}");
                var gone = await GitRepository.ReadFileAsync(repoRoot, "gone.txt", GitFileRange.WorkingTree, runner);
                Require(gone.IsReadable && gone.Old.Exists && gone.Old.Snapshot.Text == "gone soon\n"
                    && !gone.New.Exists && gone.New.Snapshot.State == TextFileState.Missing, $"deleted: {gone.Detail}");
            });
            await Claim("a literal pathspec reaches a name with spaces, a colon and a glob character", async () =>
            {
                var comparison = await GitRepository.ReadFileAsync(repoRoot, "with space:100%*x.txt", GitFileRange.Index, runner);
                Require(comparison.IsReadable && comparison.New.Snapshot.Text == "special\n",
                    $"special name: {comparison.Detail}");
            });
            await Claim("a rename reads both names instead of claiming a new file", async () =>
            {
                var comparison = await GitRepository.ReadFileAsync(repoRoot, "to.txt", GitFileRange.Index, runner, "from.txt");
                Require(comparison.IsReadable && comparison.OldPath == "from.txt"
                    && comparison.Old.Snapshot.Text == "rename body\n" && comparison.New.Snapshot.Text == "rename body\n",
                    $"rename: {comparison.Detail ?? $"{comparison.Old.Exists}/{comparison.New.Exists}"}");
            });
            await Claim("binary and oversized versions are states, not replacement-character text", async () =>
            {
                var binary = await GitRepository.ReadFileAsync(repoRoot, "binary.bin", GitFileRange.WorkingTree, runner);
                Require(binary.IsReadable && binary.New.Snapshot.State == TextFileState.Binary,
                    $"binary: {binary.Detail ?? binary.New.Snapshot.State.ToString()}");
                var big = await GitRepository.ReadFileAsync(repoRoot, "big.txt", GitFileRange.Index, runner, maxBytes: 64);
                Require(big.IsReadable && big.New.Snapshot.State == TextFileState.TooLarge
                    && big.New.Snapshot.Detail!.Contains("4096", StringComparison.Ordinal),
                    $"oversized: {big.Detail ?? big.New.Snapshot.Detail}");
            });
            var headCommit = (await runner.RunAsync(git, ["rev-parse", "HEAD"], repoRoot)).Output.Trim();
            await Claim("a selected commit compares against its first parent using bounded raw blobs", async () =>
            {
                var commitComparison = await GitRepository.ReadCommitFileAsync(repoRoot, "three-way.txt", headCommit, runner);
                Require(commitComparison.IsReadable && commitComparison.Range == GitFileRange.Commit
                    && !commitComparison.Old.Exists && commitComparison.New.Snapshot.Text == Head,
                    $"initial commit comparison: {commitComparison.Detail ?? $"{commitComparison.Old.Exists}|{commitComparison.New.Snapshot.Text}"}");
                var ordinary = await GitRepository.ReadCommitFileAsync(repoRoot, "crlf.txt", headCommit, runner);
                Require(ordinary.IsReadable && !ordinary.Old.Exists && ordinary.New.Exists,
                    $"initial commit parent should be empty: {ordinary.Detail}");
            });

            // The one thing the raw channel exists for: source text must not arrive in the command log.
            await Claim("blob text never reaches the command log, which still records the argv and exit code", () =>
            {
                var text = log.ToString();
                Require(!text.Contains("MARKER", StringComparison.Ordinal)
                    && text.Contains("cat-file", StringComparison.Ordinal)
                    && text.Contains("Exit code: 0", StringComparison.Ordinal),
                    "the command log carried file content or lost its own diagnostics");
                return Task.CompletedTask;
            });

            await Claim("a committed rename keeps the destination count and compares against its old path", async () =>
            {
                await AssertGit("commit", "-m", "chore: commit fixture rename");
                var changed = await GitRepository.ReadCommitPathsAsync(repoRoot, "HEAD", runner);
                var rename = changed.Paths.FirstOrDefault(path => path.RelativePath == "to.txt");
                var comparison = await GitRepository.ReadCommitFileAsync(repoRoot, "to.txt", "HEAD", runner,
                    oldPath: rename?.OriginalPath);
                Require(changed.IsReadable && rename is { Status: "R", OriginalPath: "from.txt" }
                    && rename.Lines == new ChangeLineCounts(0, 0)
                    && comparison.IsReadable && comparison.Old.Snapshot.Text == "rename body\n"
                    && comparison.New.Snapshot.Text == "rename body\n", "the renamed file lost its old side or count");
            });

            // A repository with no commit: the left side is genuinely empty, which is not a failure.
            var fresh = Path.Combine(folder, "fresh");
            Directory.CreateDirectory(fresh);
            var freshRunner = new ProcessRunner(_ => { });
            await freshRunner.RunAsync(git, ["init", "-b", "main"], fresh);
            File.WriteAllText(Path.Combine(fresh, "first.txt"), "first\n");
            await freshRunner.RunAsync(git, ["add", "first.txt"], fresh);
            await Claim("an unborn HEAD gives an absent left side, not a failed repository", async () =>
            {
                var comparison = await GitRepository.ReadFileAsync(fresh, "first.txt", GitFileRange.Index, freshRunner);
                Require(comparison.IsReadable && !comparison.Old.Exists && comparison.New.Exists
                    && comparison.New.Snapshot.Text == "first\n", $"unborn HEAD: {comparison.Detail}");
            });

            // An unmerged index must not offer stage 1/2/3 as if one of them were stage 0.
            var conflicted = Path.Combine(folder, "conflict");
            Directory.CreateDirectory(conflicted);
            var conflictRunner = new ProcessRunner(_ => { });
            async Task InConflict(params string[] arguments) =>
                await conflictRunner.RunAsync(git, arguments, conflicted);
            await InConflict("init", "-b", "main");
            await InConflict("config", "user.name", "Axmol Hub Check");
            await InConflict("config", "user.email", "hub-check@example.invalid");
            File.WriteAllText(Path.Combine(conflicted, "clash.txt"), "base\n");
            await InConflict("add", "clash.txt");
            await InConflict("commit", "-m", "chore: baseline");
            await InConflict("checkout", "-b", "side");
            File.WriteAllText(Path.Combine(conflicted, "clash.txt"), "side\n");
            await InConflict("commit", "-am", "chore: side");
            await InConflict("checkout", "main");
            File.WriteAllText(Path.Combine(conflicted, "clash.txt"), "main\n");
            await InConflict("commit", "-am", "chore: main");
            await InConflict("merge", "side");
            await Claim("an unmerged index is reported as a conflict, not as whichever stage sorted first", async () =>
            {
                var comparison = await GitRepository.ReadFileAsync(conflicted, "clash.txt", GitFileRange.Index, conflictRunner);
                Require(!comparison.IsReadable && comparison.Detail!.Contains("unmerged", StringComparison.Ordinal),
                    $"conflict: {comparison.Detail ?? comparison.New.Snapshot.Text}");
            });
        }
        await Claim("AI hunk actions append a durable inverse revision without rewriting the source revision", () =>
        {
            var aiRoot = Path.Combine(folder, "ai-revisions");
            var file = Path.Combine(folder, "ai-source.txt");
            const string before = "one\ntwo\nthree\nfour\nfive\n";
            const string after = "ONE\ntwo\nthree\nfour\nFIVE\n";
            var original = ChatChangeStore.Prepare(aiRoot, "ai-conversation", file, folder, before, after, out var originalLease);
            using (originalLease) ChatChangeStore.CompleteRevision(aiRoot, original);
            var snapshot = ChatChangeStore.ReadSnapshot(aiRoot, original.Id, out var state);
            Require(state == UndoCopyState.Read && snapshot is { Before: before, After: after }, "original revision did not persist");
            Require(AiHunkOperations.TryApply(snapshot!.Before, snapshot.After, after, 1, AiHunkAction.Reject,
                    out var rejected, out var detail), "AI reject hunk: " + detail);
            var inverse = ChatChangeStore.Prepare(aiRoot, "ai-conversation", file, folder, after, rejected, out var inverseLease);
            using (inverseLease) ChatChangeStore.CompleteRevision(aiRoot, inverse);
            var history = ChatChangeStore.ForConversation(aiRoot, "ai-conversation");
            var originalAgain = ChatChangeStore.ReadSnapshot(aiRoot, original.Id, out var originalState);
            Require(history.Count == 2 && history[0].Id == original.Id && history[1].Id == inverse.Id
                && originalState == UndoCopyState.Read && originalAgain is { Before: before, After: after },
                "hunk action overwrote the source revision or did not append its inverse");
            return Task.CompletedTask;
        });
        await Claim("AI accept/reject acts on one exact revision hunk and refuses later edits", () =>
        {
            const string before = "one\ntwo\nthree\nfour\nfive\n";
            const string after = "ONE\ntwo\nthree\nfour\nFIVE\n";
            Require(AiHunkOperations.TryApply(before, after, before, 0, AiHunkAction.Accept,
                    out var accepted, out var acceptDetail)
                && accepted == "ONE\ntwo\nthree\nfour\nfive\n", "accept hunk zero: " + acceptDetail);
            Require(AiHunkOperations.TryApply(before, after, after, 1, AiHunkAction.Reject,
                    out var rejected, out var rejectDetail)
                && rejected == "ONE\ntwo\nthree\nfour\nfive\n", "reject hunk one: " + rejectDetail);
            Require(!AiHunkOperations.TryApply(before, after, "one\nuser edit\nthree\nfour\nFIVE\n", 0,
                    AiHunkAction.Accept, out _, out var stale)
                && stale.Contains("context no longer matches", StringComparison.Ordinal), "stale AI revision was not refused");
            const string splitBefore = "a\nold one\nb\nold two\nc\n";
            const string splitAfter = "a\nnew one\nb\nnew two\nc\n";
            var afterFirst = "";
            var afterBoth = "";
            var firstDetail = "";
            var secondDetail = "";
            Require(AiHunkOperations.TryApply(splitBefore, splitAfter, splitAfter, 0, AiHunkAction.Reject,
                    out afterFirst, out firstDetail)
                && AiHunkOperations.TryApply(splitBefore, splitAfter, afterFirst, 1, AiHunkAction.Reject,
                    out afterBoth, out secondDetail)
                && afterBoth == splitBefore, "sequential AI hunk rejection: " + firstDetail + " / " + secondDetail);
            Require(!AiHunkOperations.TryApply("before", "after\n", "after\n", 0, AiHunkAction.Reject,
                    out _, out var eofDetail)
                && eofDetail.Contains("end-of-file newline", StringComparison.Ordinal), "EOF-only revision was not refused explicitly");
            return Task.CompletedTask;
        });
        await Claim("aligned rows carry each side's own line numbers and reconstruct both sides", () =>
        {
            const string before = "a\nb\nc\n";
            const string after = "a\nc\nd\n";
            var script = FileDiff.Rows(before, after);
            Require(script.Exact && script.Rows.Count == 4, $"shape: exact={script.Exact} rows={script.Rows.Count}");
            var expected = new (DiffRowKind Kind, int? Original, int? Updated)[]
            {
                (DiffRowKind.Equal, 1, 1), (DiffRowKind.Delete, 2, null), (DiffRowKind.Equal, 3, 2), (DiffRowKind.Insert, null, 3)
            };
            for (var i = 0; i < expected.Length; i++)
            {
                var row = script.Rows[i];
                Require((row.Kind, row.OriginalLine, row.UpdatedLine) == expected[i],
                    $"row {i}: {row.Kind} {row.OriginalLine}/{row.UpdatedLine}");
            }
            var left = string.Join('\n', script.Rows.Where(row => row.OriginalLine is not null).Select(row => row.Text));
            var right = string.Join('\n', script.Rows.Where(row => row.UpdatedLine is not null).Select(row => row.Text));
            Require(left == "a\nb\nc" && right == "a\nc\nd", $"reconstruction: {left.Replace("\n", "|")} / {right.Replace("\n", "|")}");
            // CRLF against LF is a formatting difference, not a whole-file change: the rows say so.
            Require(FileDiff.Rows("a\r\nb\r\n", "a\nb\n").Rows.All(row => row.Kind == DiffRowKind.Equal),
                "line-ending style became a change");
            return Task.CompletedTask;
        });
        await Claim("identical and insertion-only diffs remain fully aligned", () =>
        {
            var identical = FileDiff.Rows("same\n", "same\n");
            Require(identical.Exact && identical.Rows.Count == 1
                && identical.Rows[0] is { Kind: DiffRowKind.Equal, OriginalLine: 1, UpdatedLine: 1 }, "identical diff lost its line");
            var inserted = FileDiff.Rows("base\n", "base\nnew\n");
            Require(inserted.Exact && inserted.Rows.Any(r => r.Kind == DiffRowKind.Insert
                && r.OriginalLine is null && r.UpdatedLine == 2), "inserted line numbering was not independent");
            return Task.CompletedTask;
        });
        await Claim("the budget degrades to a marked-changed script and says the alignment is not exact", () =>
        {
            var large = string.Join('\n', Enumerable.Range(0, 5000).Select(i => "old " + i));
            var other = string.Join('\n', Enumerable.Range(0, 5000).Select(i => "new " + i));
            var script = FileDiff.Rows(large, other);
            Require(!script.Exact && script.Rows.Count == 10000
                && script.Rows.All(row => row.Kind != DiffRowKind.Equal),
                $"past the size bound: exact={script.Exact} rows={script.Rows.Count}");
            // The tally and the view share the bound, so neither can call a file too large to align "unchanged".
            Require(FileDiff.CountChangedLines(large, other) == new ChangeLineCounts(5000, 5000, false),
                "tally lost the degraded script's uncertainty");
            // A failed comparison must stay visibly unknown, not become a confident count in a header.
            foreach (var limits in new[]
            {
                new DiffLimits(MaxTotalCharacters: 1), new DiffLimits(MaxLinesPerSide: 1),
                new DiffLimits(MaxEditScript: 1), new DiffLimits(MaxTraceCells: 1),
                new DiffLimits(MaxComparisonSteps: 1),
            })
            {
                const string left = "a\nb\nc\n";
                const string right = "x\nb\ny\n";
                var budgeted = FileDiff.Rows(left, right, limits);
                var counts = FileDiff.CountChangedLines(left, right, limits);
                var preview = FileDiff.Unified(left, right, "budget.txt", limits);
                Require(!budgeted.Exact && !counts.Exact
                    && counts.Added == budgeted.Rows.Count(row => row.Kind == DiffRowKind.Insert)
                    && counts.Removed == budgeted.Rows.Count(row => row.Kind == DiffRowKind.Delete)
                    && preview.Contains("counts unavailable", StringComparison.Ordinal),
                    $"budget {limits}: rows exact={budgeted.Exact}, counts={counts}, preview={preview}");
            }
            return Task.CompletedTask;
        });
        // The old single edit always trimmed to a one-line middle. It could not catch the false rewrite of
        // thousands of untouched lines between two edits, which silently inflated the turn's summary.
        await Claim("sparse changes in large files count edits, not the distance between them", () =>
        {
            foreach (var (size, positions) in new[]
            {
                (20000, new[] { 19999 }), (5000, new[] { 99, 3099 }),
                (20000, new[] { 99, 19099 }),
            })
            {
                var lines = Enumerable.Range(0, size).Select(i => "line " + i).ToArray();
                var before = string.Join('\n', lines);
                foreach (var position in positions) lines[position] += " changed";
                var after = string.Join('\n', lines);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var script = FileDiff.Rows(before, after);
                var counts = FileDiff.CountChangedLines(before, after);
                var depthBounded = FileDiff.CountChangedLines(before, after,
                    new DiffLimits(MaxEditScript: 2 * positions.Length));
                var tooShallow = FileDiff.CountChangedLines(before, after,
                    new DiffLimits(MaxEditScript: 2 * positions.Length - 1));
                var previewCounts = ChatChanges.CountChanges(FileDiff.Unified(before, after, "sparse.txt"));
                watch.Stop();
                Console.WriteLine($"  sparse: {size} lines, {positions.Length} replacements, "
                    + $"{watch.Elapsed.TotalMilliseconds:F1} ms, {counts}");
                Require(script.Exact && counts == new ChangeLineCounts(positions.Length, positions.Length)
                    && depthBounded == counts && !tooShallow.Exact
                    && previewCounts == (counts.Added, counts.Removed)
                    && script.Rows.Count(row => row.Kind != DiffRowKind.Equal) == 2 * positions.Length,
                    $"sparse edit: exact={script.Exact}, counts={counts}, depthBounded={depthBounded}, "
                    + $"tooShallow={tooShallow}, preview={previewCounts}");
            }
            return Task.CompletedTask;
        });
        // Per-call tests cannot detect charging a turn for a transient edit it subsequently reverted, or
        // losing uncertainty when snapshot metadata is persisted and re-read by the review cache.
        await Claim("turn snapshot chains measure net changes and retain budget uncertainty after reload", () =>
        {
            var original = string.Join('\n', Enumerable.Range(0, 5000).Select(i => "line " + i));
            var first = original.Replace("line 99\n", "first change\n");
            var second = first.Replace("line 3099\n", "second change\n");
            var transient = second.Replace("line 199\n", "temporary change\n");
            var rewritten = string.Join('\n', Enumerable.Range(0, 5000).Select(i => "new " + i));
            foreach (var (versions, expected) in new[]
            {
                (new[] { original, first, second, transient, second }, new ChangeLineCounts(2, 2)),
                (new[] { original, first, original }, new ChangeLineCounts(0, 0)),
                (new[] { original, first, rewritten }, new ChangeLineCounts(5000, 5000, false)),
            })
            {
                var data = Path.Combine(folder, "chain-data");
                var conversation = new Conversation { Id = Guid.NewGuid().ToString("N"), WorkspaceRoot = workspace };
                conversation.Append(ChatTurn.User("edit the file"));
                for (var i = 1; i < versions.Length; i++)
                {
                    var revision = ChatChangeStore.Prepare(data, conversation.Id, Path.Combine(workspace, "chain.txt"),
                        workspace, versions[i - 1], versions[i], out var journal);
                    using (journal) ChatChangeStore.CompleteRevision(data, revision);
                    var loaded = ChatChangeStore.Read(data, revision.Id)!;
                    Require(loaded.Lines == revision.Lines, $"persisted counts: {revision.Lines} -> {loaded.Lines}");
                    conversation.Append(ChatTurn.FunctionCall("chain-" + i, ToolNames.FsReplace, "{}") with
                    {
                        ChangeId = loaded.Id,
                        ChangeRefs = [new ChatChangeReference("chain.txt", loaded.Id, loaded.Lines)],
                        ChangeLines = ChangeLineCounts.Sum([loaded.Lines]),
                    });
                    conversation.Append(ChatTurn.FunctionResult("chain-" + i, "Edited 1 file(s)."));
                }
                conversation.Append(ChatTurn.Assistant("done"));
                for (var read = 0; read < 2; read++)
                {
                    var review = TurnReview.Of(conversation, conversation.Messages.Count - 1, data);
                    Console.WriteLine($"  chain read {read}: {review.Files.Count} file(s), {review.Lines}");
                    Require(review.Files.Count == 1 && review.Lines == expected
                        && review.CountsExact == expected.Exact && review.Rows[0].Lines == expected,
                        $"net review: expected={expected}, actual={review.Lines}");
                }
            }
            return Task.CompletedTask;
        });
        await Claim("browser history refuses credentials, persists visits, and ranks tab switches before history", () =>
        {
            var data = Path.Combine(folder, "browser-history-data");
            var store = new BrowserHistoryStore(data);
            var t0 = new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero);
            Require(!store.RecordVisit(new Uri("https://user:secret@axmol.dev/"), "Secret"), "credentialed URL refused");
            Require(!store.RecordVisit(new Uri("about:blank"), "Blank"), "about:blank refused");
            Require(store.RecordVisit(new Uri("https://axmol.dev/"), "Axmol 3", "https://axmol.dev/favicon.ico", t0), "axmol recorded");
            Require(store.RecordVisit(new Uri("http://127.0.0.1:8786/lua-tests.html?navmesh-smoke"), null, null, t0.AddMinutes(1)), "loopback recorded");
            Require(store.RecordVisit(new Uri("https://github.com/axmolengine/axmol"), "GitHub - axmolengine/axmol", null, t0.AddMinutes(2)), "github recorded");
            Require(store.UpdateMetadata(new Uri("https://github.com/axmolengine/axmol"), "GitHub - axmolengine/axmol", "https://github.com/favicon.ico"), "metadata updated");

            var reloaded = new BrowserHistoryStore(data);
            Require(reloaded.Entries.Count == 3 && reloaded.Entries[0].Url == "https://github.com/axmolengine/axmol"
                && reloaded.Entries[0].FaviconUrl == "https://github.com/favicon.ico", "history reloaded in recency order");

            var empty = BrowserAddressSuggestions.Build("", [], reloaded.Entries);
            Require(empty.Count == 3 && empty[1].DisplayTitle == "127.0.0.1"
                && empty[1].DisplayUrl == "127.0.0.1:8786/lua-tests.html?navmesh-smoke"
                && empty[2].DisplayUrl == "axmol.dev", "display title and compact URL formatted");

            var tabs = new[] { new BrowserOpenTabInfo("tab-1", "https://axmol.dev/", "Axmol Hub") };
            var filtered = BrowserAddressSuggestions.Build("axmol", tabs, reloaded.Entries);
            Require(filtered.Count == 2 && filtered[0].Kind == BrowserSuggestionKind.SwitchToTab && filtered[0].TabId == "tab-1"
                && filtered[1].Kind == BrowserSuggestionKind.History && filtered[1].Url == "https://github.com/axmolengine/axmol",
                "matching open tab ranked first and deduplicated from history");

            var spans = BrowserAddressSuggestions.HighlightSpans("GitHub - axmolengine/axmol", ["axmol", "mol"]);
            Require(spans.Count == 2 && spans[0] == new BrowserHighlightSpan(9, 5) && spans[1] == new BrowserHighlightSpan(21, 5),
                "overlapping highlight spans merged");
            Require(BrowserAddressSuggestions.LooksLikeDirectAddress("axmol.dev")
                && BrowserAddressSuggestions.LooksLikeDirectAddress("127.0.0.1:8786")
                && !BrowserAddressSuggestions.LooksLikeDirectAddress("axmol"), "direct address heuristic");

            Require(reloaded.Remove("http://127.0.0.1:8786/lua-tests.html?navmesh-smoke"), "entry removed");
            Require(new BrowserHistoryStore(data).Entries.Count == 2, "removal persisted");
            return Task.CompletedTask;
        });
        await Claim("shallow directory listing dims ignored entries while search catalog keeps excluding them", async () =>
        {
            var treeRoot = Path.Combine(folder, "file-tree-repo");
            Directory.CreateDirectory(Path.Combine(treeRoot, "src"));
            Directory.CreateDirectory(Path.Combine(treeRoot, "tmp"));
            File.WriteAllText(Path.Combine(treeRoot, ".gitignore"), "tmp/\n.env\n.env.*\n!.env.example\n");
            File.WriteAllText(Path.Combine(treeRoot, "README.md"), "# readme\n");
            File.WriteAllText(Path.Combine(treeRoot, "src", "main.cpp"), "int main() { return 0; }\n");
            File.WriteAllText(Path.Combine(treeRoot, "tmp", "scratch.txt"), "ignored\n");
            File.WriteAllText(Path.Combine(treeRoot, ".env"), "SECRET=1\n");
            File.WriteAllText(Path.Combine(treeRoot, ".env.local"), "SECRET=2\n");
            File.WriteAllText(Path.Combine(treeRoot, ".env.example"), "SECRET=\n");
            File.WriteAllText(Path.Combine(treeRoot, "local-excluded.txt"), "excluded\n");

            var treeScope = new WorkspaceToolScope(treeRoot, guards, guards.DataRoot, "tree-check", [], null, null);
            var treeGit = CommandShells.Resolve("git");
            var hasGit = treeGit is not null;
            if (treeGit is not null)
            {
                var treeRunner = new ProcessRunner(_ => { });
                var subOrigin = Path.Combine(folder, "file-tree-sub");
                Directory.CreateDirectory(subOrigin);
                File.WriteAllText(Path.Combine(subOrigin, "sub.h"), "#pragma once\n");
                File.WriteAllText(Path.Combine(subOrigin, ".gitignore"), "ignored-in-sub.txt\n");
                File.WriteAllText(Path.Combine(subOrigin, "ignored-in-sub.txt"), "skip\n");
                await treeRunner.RunAsync(treeGit, ["init", "-b", "main"], subOrigin);
                await treeRunner.RunAsync(treeGit, ["config", "user.name", "Axmol Hub Check"], subOrigin);
                await treeRunner.RunAsync(treeGit, ["config", "user.email", "hub-check@example.invalid"], subOrigin);
                await treeRunner.RunAsync(treeGit, ["add", "sub.h", ".gitignore"], subOrigin);
                await treeRunner.RunAsync(treeGit, ["commit", "-m", "chore: sub baseline"], subOrigin);

                await treeRunner.RunAsync(treeGit, ["init", "-b", "main"], treeRoot);
                await treeRunner.RunAsync(treeGit, ["config", "user.name", "Axmol Hub Check"], treeRoot);
                await treeRunner.RunAsync(treeGit, ["config", "user.email", "hub-check@example.invalid"], treeRoot);
                File.WriteAllText(Path.Combine(treeRoot, ".git", "info", "exclude"), "local-excluded.txt\n");
                await treeRunner.RunAsync(treeGit, ["add", ".gitignore", "README.md", ".env.example"], treeRoot);
                await treeRunner.RunAsync(treeGit, ["commit", "-m", "chore: tree baseline"], treeRoot);
                await treeRunner.RunAsync(treeGit, ["-c", "protocol.file.allow=always", "submodule", "add", subOrigin, "ext/sub"], treeRoot);
                File.WriteAllText(Path.Combine(treeRoot, "ext", "sub", "ignored-in-sub.txt"), "skip\n");
            }

            if (!OperatingSystem.IsWindows())
            {
                var outsideFile = Path.Combine(folder, "outside-tree.txt");
                File.WriteAllText(outsideFile, "outside\n");
                File.CreateSymbolicLink(Path.Combine(treeRoot, "link.txt"), outsideFile);
            }

            var rules = new WorkspaceIgnoreRules(treeScope, treeRoot);
            var rootListing = WorkspaceDirectoryReader.Read(treeScope, treeRoot, isIgnored: rules.ForDirectory(treeRoot));
            Require(rootListing.Error is null, "root listing failed: " + rootListing.Error);
            var byName = rootListing.Entries.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
            Require(!byName.ContainsKey(".git") && !byName.ContainsKey("link.txt"), "protected .git or symlink leaked into directory listing");
            Require(byName["tmp"] is { IsDirectory: true, IsIgnored: true }, "ignored tmp directory missing or not dimmed");
            Require(byName[".env"] is { IsDirectory: false, IsIgnored: true }
                && byName[".env.local"] is { IsDirectory: false, IsIgnored: true }
                && byName[".env.example"] is { IsDirectory: false, IsIgnored: false }
                && byName["src"] is { IsDirectory: true, IsIgnored: false }
                && byName["README.md"] is { IsDirectory: false, IsIgnored: false },
                "shallow ignore dimming mismatched .gitignore rules");
            if (hasGit)
                Require(byName["local-excluded.txt"] is { IsDirectory: false, IsIgnored: true }, ".git/info/exclude rule not dimmed");

            var tmpListing = WorkspaceDirectoryReader.Read(treeScope, Path.Combine(treeRoot, "tmp"),
                isIgnored: rules.ForDirectory(Path.Combine(treeRoot, "tmp")));
            Require(tmpListing.Entries.SingleOrDefault(e => e.Name == "scratch.txt") is { IsIgnored: true },
                "entries inside an ignored folder were not dimmed");

            var catalog = await WorkspaceFileCatalog.CreateAsync(treeScope, treeRoot);
            Require(catalog.Error is null, "catalog failed: " + catalog.Error);
            var indexed = (await catalog.FilesAsync(CancellationToken.None))
                .Select(entry => Path.GetRelativePath(treeRoot, entry.Path).Replace('\\', '/'))
                .ToHashSet(StringComparer.Ordinal);
            Require(indexed.Contains("README.md") && indexed.Contains("src/main.cpp") && indexed.Contains(".env.example")
                && !indexed.Contains("tmp/scratch.txt") && !indexed.Contains(".env") && !indexed.Contains(".env.local")
                && !indexed.Contains("link.txt"),
                "search catalog leaked ignored/linked files or missed visible files: " + string.Join(", ", indexed));
            if (hasGit)
            {
                Require(!indexed.Contains("local-excluded.txt"), "search catalog leaked .git/info/exclude file");
                Require(indexed.Contains("ext/sub/sub.h") && !indexed.Contains("ext/sub/ignored-in-sub.txt"),
                    "search catalog did not index submodule with its own ignore rules: " + string.Join(", ", indexed));
            }

            // Verify non-Git fallback search pruning outside the host repository's own .git tree.
            var plainRoot = Path.Combine(Path.GetTempPath(), $"hub-plain-tree-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(Path.Combine(plainRoot, "build"));
                Directory.CreateDirectory(Path.Combine(plainRoot, "src"));
                File.WriteAllText(Path.Combine(plainRoot, ".gitignore"), "build/\n*.log\n");
                File.WriteAllText(Path.Combine(plainRoot, "build", "app.bin"), "bin\n");
                File.WriteAllText(Path.Combine(plainRoot, "debug.log"), "log\n");
                File.WriteAllText(Path.Combine(plainRoot, "src", "app.cs"), "// app\n");
                var plainScope = new WorkspaceToolScope(plainRoot, guards, guards.DataRoot, "plain-tree-check", [], null, null);
                var plainCatalog = await WorkspaceFileCatalog.CreateAsync(plainScope, plainRoot);
                var plainIndexed = (await plainCatalog.FilesAsync(CancellationToken.None))
                    .Select(entry => Path.GetRelativePath(plainRoot, entry.Path).Replace('\\', '/'))
                    .ToHashSet(StringComparer.Ordinal);
                Require(plainIndexed.Contains("src/app.cs") && !plainIndexed.Contains("build/app.bin")
                    && !plainIndexed.Contains("debug.log"),
                    "non-Git search fallback leaked ignored files: " + string.Join(", ", plainIndexed));
            }
            finally
            {
                if (Directory.Exists(plainRoot)) Directory.Delete(plainRoot, recursive: true);
            }
        });
        await Claim("workspace file actions create, rename (including case-only), delete, and enforce sandbox boundaries", async () =>
        {
            var actionRoot = Path.Combine(folder, "file-actions");
            Directory.CreateDirectory(actionRoot);
            var actionScope = new WorkspaceToolScope(actionRoot, guards, guards.DataRoot, "actions-check", [], null, null);

            var createdFile = WorkspaceFileActions.CreateFile(actionScope, actionRoot, "nested/hello.cpp");
            Require(createdFile.Succeeded && createdFile.Path is { Length: > 0 } && File.Exists(createdFile.Path),
                "nested file creation failed: " + createdFile);
            var filePath = createdFile.Path!;
            var createdDir = WorkspaceFileActions.CreateDirectory(actionScope, actionRoot, "assets/ui");
            Require(createdDir.Succeeded && createdDir.Path is { Length: > 0 } && Directory.Exists(createdDir.Path),
                "nested directory creation failed: " + createdDir);

            // Reject collisions, path traversal, rooted paths, and invalid segments.
            Require(WorkspaceFileActions.CreateFile(actionScope, actionRoot, "nested/hello.cpp") is { Succeeded: false, ErrorKey: "WorkspaceNameExists" },
                "duplicate file creation was not refused");
            Require(WorkspaceFileActions.CreateFile(actionScope, actionRoot, "../escape.txt") is { Succeeded: false, ErrorKey: "WorkspaceNameInvalid" },
                "parent traversal was not refused");
            Require(WorkspaceFileActions.CreateDirectory(actionScope, actionRoot, "/abs/path") is { Succeeded: false, ErrorKey: "WorkspaceNameInvalid" },
                "absolute path was not refused");
            Require(WorkspaceFileActions.Rename(actionScope, filePath, "../escape.cpp") is { Succeeded: false, ErrorKey: "WorkspaceNameInvalid" },
                "rename with path separator was not refused");

            // Rename file, including case-only rename on Windows/macOS, and rename folder.
            var renamed = WorkspaceFileActions.Rename(actionScope, filePath, "world.cpp");
            Require(renamed.Succeeded && renamed.Path is { Length: > 0 } && File.Exists(renamed.Path) && !File.Exists(filePath),
                "file rename failed: " + renamed);
            var worldPath = renamed.Path!;
            var caseRenamed = WorkspaceFileActions.Rename(actionScope, worldPath, "World.cpp");
            Require(caseRenamed.Succeeded && caseRenamed.Path is { Length: > 0 } && FileOperation.ExistsExact(caseRenamed.Path),
                "case-only rename failed: " + caseRenamed);
            var upperPath = caseRenamed.Path!;

            var renamedDir = WorkspaceFileActions.Rename(actionScope, Path.Combine(actionRoot, "assets"), "res");
            Require(renamedDir.Succeeded && renamedDir.Path is { Length: > 0 } && Directory.Exists(Path.Combine(renamedDir.Path, "ui")),
                "directory rename failed: " + renamedDir);
            var resPath = renamedDir.Path!;

            // Read-only and protected scopes must refuse mutations.
            var readonlyScope = new WorkspaceToolScope(null, guards, guards.DataRoot, "ro", [], null, null)
            {
                Sandbox = new WorkspaceSandbox(null, [], [actionRoot]),
            };
            Require(!WorkspaceFileActions.CanCreateIn(readonlyScope, actionRoot)
                && !WorkspaceFileActions.CanManage(readonlyScope, upperPath)
                && !WorkspaceFileActions.CreateFile(readonlyScope, actionRoot, "denied.txt").Succeeded
                && !WorkspaceFileActions.Rename(readonlyScope, upperPath, "denied.cpp").Succeeded,
                "readonly scope allowed workspace file mutations");
            var protectedScope = new WorkspaceToolScope(actionRoot, new WorkspaceGuards(actionRoot, []), guards.DataRoot, "prot", [], null, null);
            Require(!WorkspaceFileActions.CanCreateIn(protectedScope, actionRoot)
                && !WorkspaceFileActions.CanManage(protectedScope, upperPath),
                "protected scope allowed workspace file mutations");
            Require(!WorkspaceFileActions.CanManage(actionScope, actionRoot), "workspace root itself was manageable");

            if (!OperatingSystem.IsWindows())
            {
                var outsideFile = Path.Combine(folder, "outside-target.txt");
                File.WriteAllText(outsideFile, "keep");
                var linkPath = Path.Combine(actionRoot, "link.txt");
                File.CreateSymbolicLink(linkPath, outsideFile);
                Require(!WorkspaceFileActions.Rename(actionScope, linkPath, "moved-link.txt").Succeeded
                    && (await WorkspaceFileActions.DeleteAsync(actionScope, linkPath, useRecycleBin: false)).Kind == FileOperationResultKind.Failed
                    && File.ReadAllText(outsideFile) == "keep",
                    "symlink was not refused by file actions");
            }

            var deletedFile = await WorkspaceFileActions.DeleteAsync(actionScope, upperPath, useRecycleBin: false);
            var deletedDir = await WorkspaceFileActions.DeleteAsync(actionScope, resPath, useRecycleBin: false);
            Require(deletedFile.Kind == FileOperationResultKind.Succeeded && !File.Exists(upperPath)
                && deletedDir.Kind == FileOperationResultKind.Succeeded && !Directory.Exists(resPath),
                $"delete failed: file={deletedFile}, dir={deletedDir}");
        });

        await Claim("Git history pagination, ref decorations, safe search, incremental graph layout, and compressed file tree", async () =>
        {
            if (CommandShells.Resolve("git") is not { } gitExe)
                return;
            var runner = new ProcessRunner(_ => { });
            async Task RunGit(string cwd, params string[] gitArgs)
            {
                var r = await runner.RunAsync(gitExe, gitArgs, cwd);
                Require(r.ExitCode == 0, $"git {string.Join(' ', gitArgs)} failed: {r.Error}");
            }

            var emptyRepo = Path.Combine(folder, "history-empty");
            Directory.CreateDirectory(emptyRepo);
            await RunGit(emptyRepo, "init", "-b", "main");
            var emptyPage = await GitRepository.ReadCommitHistoryAsync(emptyRepo, new GitCommitHistoryQuery(), runner);
            Require(emptyPage.Outcome == GitCommitListOutcome.NoCommits && emptyPage.Commits.Count == 0 && !emptyPage.HasMore,
                "unborn repository should report NoCommits");

            var repo = Path.Combine(folder, "history-repo");
            Directory.CreateDirectory(repo);
            await RunGit(repo, "init", "-b", "main");
            await RunGit(repo, "config", "user.name", "Alice");
            await RunGit(repo, "config", "user.email", "alice@example.invalid");
            await RunGit(repo, "config", "commit.gpgsign", "false");

            for (var i = 1; i <= 10; i++)
            {
                File.WriteAllText(Path.Combine(repo, "file.txt"), $"line {i}\n");
                await RunGit(repo, "add", "file.txt");
                await RunGit(repo, "commit", "-m", $"commit {i}");
            }

            await RunGit(repo, "checkout", "-b", "feature");
            await RunGit(repo, "config", "user.name", "Bob");
            await RunGit(repo, "config", "user.email", "bob@example.invalid");
            for (var i = 11; i <= 12; i++)
            {
                File.WriteAllText(Path.Combine(repo, "feature.txt"), $"feat {i}\n");
                await RunGit(repo, "add", "feature.txt");
                await RunGit(repo, "commit", "-m", $"feature {i}");
            }

            await RunGit(repo, "checkout", "main");
            await RunGit(repo, "config", "user.name", "Alice");
            await RunGit(repo, "config", "user.email", "alice@example.invalid");
            File.WriteAllText(Path.Combine(repo, "main.txt"), "main 13\n");
            await RunGit(repo, "add", "main.txt");
            await RunGit(repo, "commit", "-m", "main 13");
            await RunGit(repo, "merge", "--no-ff", "feature", "-m", "merge feature 14");
            await RunGit(repo, "tag", "v1.0");
            File.WriteAllText(Path.Combine(repo, "final.txt"), "final 15\n");
            await RunGit(repo, "add", "final.txt");
            await RunGit(repo, "commit", "-m", "final 15");

            // Pagination across 15 commits in pages of 5.
            var p1 = await GitRepository.ReadCommitHistoryAsync(repo, new GitCommitHistoryQuery(0, 5), runner);
            var p2 = await GitRepository.ReadCommitHistoryAsync(repo, new GitCommitHistoryQuery(5, 5), runner);
            var p3 = await GitRepository.ReadCommitHistoryAsync(repo, new GitCommitHistoryQuery(10, 5), runner);
            Require(p1.IsReadable && p1.Commits.Count == 5 && p1.HasMore
                && p2.IsReadable && p2.Commits.Count == 5 && p2.HasMore
                && p3.IsReadable && p3.Commits.Count == 5 && !p3.HasMore,
                $"unexpected pagination: ({p1.Commits.Count},{p1.HasMore}) ({p2.Commits.Count},{p2.HasMore}) ({p3.Commits.Count},{p3.HasMore})");

            var allPaged = p1.Commits.Concat(p2.Commits).Concat(p3.Commits).ToList();
            Require(allPaged.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() == 15,
                "paginated commits should be disjoint and complete");
            Require(p1.Commits[0].Refs.Any(r => r.Kind == GitRefBadgeKind.HeadBranch && r.Name == "main"),
                "HEAD branch decoration missing");
            Require(p1.Commits.Any(c => c.Refs.Any(r => r.Kind == GitRefBadgeKind.Tag && r.Name == "v1.0")),
                "tag decoration missing");
            Require(p1.Commits.Any(c => c.Refs.Any(r => r.Kind == GitRefBadgeKind.LocalBranch && r.Name == "feature")),
                "local branch decoration missing");

            // Search: message, short SHA, author, and flag-like literal text.
            var byMsg = await GitRepository.ReadCommitHistoryAsync(repo, new GitCommitHistoryQuery(Search: "merge feature"), runner);
            Require(byMsg.IsReadable && byMsg.Commits.Count == 1 && byMsg.Commits[0].IsMerge,
                "message search did not locate the merge commit");
            var targetShort = p2.Commits[0].ShortId;
            var bySha = await GitRepository.ReadCommitHistoryAsync(repo, new GitCommitHistoryQuery(Search: targetShort), runner);
            Require(bySha.IsReadable && bySha.Commits.Any(c => c.Id == p2.Commits[0].Id),
                "short SHA search did not find the commit");
            var byAuthor = await GitRepository.ReadCommitHistoryAsync(repo, new GitCommitHistoryQuery(Search: "author:Bob"), runner);
            Require(byAuthor.IsReadable && byAuthor.Commits.Count == 2 && byAuthor.Commits.All(c => c.AuthorName == "Bob"),
                $"author search returned {byAuthor.Commits.Count} commits");
            var flagSearch = await GitRepository.ReadCommitHistoryAsync(repo, new GitCommitHistoryQuery(Search: "--exec=echo"), runner);
            Require(flagSearch.IsReadable && flagSearch.Commits.Count == 0,
                "flag-like search text should be treated safely as a literal string");

            // Graph layout: incremental paging matches single-pass layout and respects max visible lanes.
            var singleLayout = new GitGraphLayout();
            var singleRows = allPaged.Select(singleLayout.Append).ToList();
            var pagedLayout = new GitGraphLayout();
            var pagedRows = p1.Commits.Select(pagedLayout.Append)
                .Concat(p2.Commits.Select(pagedLayout.Append))
                .Concat(p3.Commits.Select(pagedLayout.Append))
                .ToList();
            Require(singleRows.Count == pagedRows.Count, "graph row counts differ");
            for (var i = 0; i < singleRows.Count; i++)
            {
                Require(singleRows[i].CommitLane == pagedRows[i].CommitLane
                    && singleRows[i].CommitColorIndex == pagedRows[i].CommitColorIndex
                    && singleRows[i].LaneCount == pagedRows[i].LaneCount
                    && singleRows[i].LaneCount <= GitGraphLayout.MaxVisibleLanes
                    && singleRows[i].Outgoing.Count == pagedRows[i].Outgoing.Count,
                    $"graph row {i} differed between single-pass and paged layout");
            }
            var mergeIndex = allPaged.FindIndex(c => c.IsMerge);
            Require(mergeIndex >= 0 && singleRows[mergeIndex].Outgoing.Count == 2,
                "merge commit should emit two outgoing graph edges");

            // Tree compression: single-child directory chain collapses cleanly; branching folders remain separate.
            var tree = GitChangedPathTree.Build([
                new GitChangedPath("extensions/Effekseer/EffekseerAxmol/Renderer.cpp", "M"),
                new GitChangedPath("axmol/rhi/Sampler.cpp", "M"),
                new GitChangedPath("axmol/base/Director.cpp", "M"),
                new GitChangedPath("README.md", "M"),
            ]);
            Require(tree.Count == 3
                && tree[0].IsDirectory && tree[0].Name == "axmol" && tree[0].Children.Count == 2
                && tree[1].IsDirectory && tree[1].Name == "extensions / Effekseer / EffekseerAxmol"
                && !tree[2].IsDirectory && tree[2].Name == "README.md",
                "changed-path tree did not compress or sort as expected");
        });
        await Claim("SystemFileLauncher builds cross-platform commands, falls through on failure, and flags executables", async () =>
        {
            var posixPath = "/tmp/dir with 空格,comma #1/manual.pdf";
            var macCommands = SystemFileLauncher.CommandsFor("macOS", posixPath);
            Require(macCommands.Count == 1
                && macCommands[0].SequenceEqual(["/usr/bin/open", posixPath]),
                "macOS command did not preserve path as a single argument");

            var linuxCommands = SystemFileLauncher.CommandsFor("Linux", posixPath);
            Require(linuxCommands.Count == 2
                && linuxCommands[0].SequenceEqual(["xdg-open", posixPath])
                && linuxCommands[1].SequenceEqual(["gio", "open", posixPath]),
                "Linux command order should try xdg-open then gio open");

            Require(SystemFileLauncher.CommandsFor("Windows", @"C:\work\manual.pdf").Count == 0,
                "Windows uses ShellExecuteEx directly rather than a command wrapper");

            var tried = new List<string>();
            var fallbackResult = await SystemFileLauncher.TryOpenWithCommandsAsync(
                linuxCommands,
                (cmd, _) =>
                {
                    tried.Add(cmd[0]);
                    if (tried.Count == 1) throw new InvalidOperationException("ENOENT");
                    return Task.FromResult(new SystemOpenResult(true));
                });
            Require(fallbackResult.Opened && tried.SequenceEqual(["xdg-open", "gio"]),
                "first throwing candidate should fall through to gio open");

            var failedResult = await SystemFileLauncher.TryOpenWithCommandsAsync(
                linuxCommands,
                (cmd, _) => Task.FromResult(new SystemOpenResult(false,
                    cmd[0] == "xdg-open" ? "exit 3" : "no handler")));
            Require(!failedResult.Opened && !failedResult.Cancelled && failedResult.Error == "no handler",
                $"expected last error to surface without throwing, got: {failedResult}");

            var cancelCalls = 0;
            var cancelledResult = await SystemFileLauncher.TryOpenWithCommandsAsync(
                linuxCommands,
                (_, _) =>
                {
                    cancelCalls++;
                    return Task.FromResult(new SystemOpenResult(false, Cancelled: true));
                });
            Require(!cancelledResult.Opened && cancelledResult.Cancelled && cancelCalls == 1,
                "cancelled result must stop immediately without trying subsequent candidates");

            Require(SystemFileLauncher.IsExecutableTarget("Windows", @"C:\a\app.exe")
                && SystemFileLauncher.IsExecutableTarget("Windows", @"C:\a\build.BAT")
                && SystemFileLauncher.IsExecutableTarget("Windows", @"C:\a\script.ps1")
                && SystemFileLauncher.IsExecutableTarget("macOS", "/a/run.command")
                && SystemFileLauncher.IsExecutableTarget("macOS", "/a/setup.pkg")
                && SystemFileLauncher.IsExecutableTarget("Linux", "/a/app.desktop")
                && SystemFileLauncher.IsExecutableTarget("Linux", "/a/Tool.AppImage")
                && SystemFileLauncher.IsExecutableTarget("Linux", "/a/tool", UnixFileMode.UserRead | UnixFileMode.UserExecute),
                "executable or script targets were not flagged");

            Require(!SystemFileLauncher.IsExecutableTarget("Windows", @"C:\a\doc.pdf")
                && !SystemFileLauncher.IsExecutableTarget("Windows", @"C:\a\art.png")
                && !SystemFileLauncher.IsExecutableTarget("Windows", @"C:\a\model.fbx")
                && !SystemFileLauncher.IsExecutableTarget("Linux", "/a/video.mp4")
                && !SystemFileLauncher.IsExecutableTarget("Linux", "/a/archive.zip")
                && !SystemFileLauncher.IsExecutableTarget("Linux", "/a/data.bin", UnixFileMode.UserRead | UnixFileMode.UserWrite)
                && !SystemFileLauncher.IsExecutableTarget("Linux", "/a/doc.pdf", UnixFileMode.UserRead | UnixFileMode.UserExecute),
                "regular documents or non-executable binaries were falsely flagged as executable");

            var invalidResult = await SystemFileLauncher.TryOpenAsync("\0invalid");
            var missingResult = await SystemFileLauncher.TryOpenAsync(Path.Combine(folder, "missing-file.pdf"));
            Require(!invalidResult.Opened && !invalidResult.Cancelled && !missingResult.Opened && !missingResult.Cancelled,
                $"malformed or missing paths must fail without throwing: {invalidResult} / {missingResult}");
        });
        Console.WriteLine($"RESULT: {passed}/{total} code workspace checks passed");
        if (passed != total) Environment.ExitCode = 1;
    }
}
