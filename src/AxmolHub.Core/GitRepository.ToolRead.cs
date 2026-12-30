using System.Text;

namespace AxmolHub.Core;

public static partial class GitRepository
{
    /// <summary>Maximum character budget returned by one <c>git_read</c> tool call.</summary>
    public const int ToolReadMaxChars = 24_000;

    /// <summary>Bounded byte capture budget (4x char limit for multi-byte UTF-8) enforced while draining stdout.</summary>
    private const int ToolReadMaxBytes = ToolReadMaxChars * 4;

    /// <summary>Maximum revision/base-ref argument length accepted by <c>git_read</c>.</summary>
    private const int MaxRefLength = 200;

    /// <summary>
    /// Executes a strictly allowlisted, lock-free, shell-free read-only Git query for the assistant tool loop.
    /// Always passes <c>--no-optional-locks</c> and <c>--no-pager</c> so concurrent reads never contend on
    /// <c>.git/index.lock</c>, and caps stdout while draining to prevent large-diff memory spikes and log flooding.
    /// </summary>
    public static async Task<string> ReadToolAsync(
        string workspaceRoot,
        string action,
        string? path,
        string? rev,
        string? baseRef,
        bool staged,
        bool statOnly,
        int limit,
        ProcessRunner runner,
        IReadOnlyList<string>? sensitiveValues = null,
        CancellationToken cancellation = default,
        WorkspaceGuards? guards = null)
    {
        var op = (action ?? "").Trim().ToLowerInvariant();
        if (op is not ("status" or "diff" or "log" or "show"))
            return $"Refused: unsupported git_read action '{action}'. Use status, diff, log, or show.";

        if (!TryValidateRef(rev, "rev", out var cleanRev, out var revError))
            return revError!;
        if (!TryValidateRef(baseRef, "base_ref", out var cleanBaseRef, out var baseError))
            return baseError!;
        if (!TryValidateRelativePath(path, out var cleanPath, out var pathError))
            return pathError!;

        if (op == "show" && cleanRev is null)
            return "Refused: git_read action 'show' requires a 'rev' argument (commit hash, branch, tag, or HEAD).";

        var root = Path.GetFullPath(workspaceRoot);
        if (cleanPath is not null && guards is not null)
        {
            if (FullPathInside(root, cleanPath) is not { } fullTarget)
                return "Refused: 'path' must stay inside the workspace directory.";
            if (WorkspacePaths.IsProtected(fullTarget, guards))
                return "Refused: 'path' points inside a protected location.";
        }

        if (op == "status")
        {
            var state = await ReadAsync(root, runner, sensitiveValues, cancellation, includeDiffs: false,
                pathspec: cleanPath ?? ".").ConfigureAwait(false);
            return FormatToolStatus(state, root, guards);
        }

        if (CommandShells.Resolve("git") is not { } git)
            return "Refused: git was not found on this machine.";

        if (!Directory.Exists(root))
            return $"Refused: directory does not exist: {root}";

        var args = BuildReadToolArgs(op, cleanRev, cleanBaseRef, cleanPath, staged, statOnly, limit);
        var capture = new RawStdoutCapture(ToolReadMaxBytes);

        ProcessResult result;
        try
        {
            result = await runner.RunAsync(git, args, root,
                timeout: ReadIdleTimeout, sensitiveValues: sensitiveValues, cancellation: cancellation,
                rawStdout: capture)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IdleTimeoutException stalled)
        {
            return $"Refused: git {op} timed out: {Stalled(stalled)}";
        }
        catch (Exception ex)
        {
            return $"Refused: could not run git {op}: {ex.Message}";
        }

        if (result.ExitCode != 0 && !string.IsNullOrWhiteSpace(result.Error))
        {
            var why = FirstText(result.Error, "") ?? $"exit {result.ExitCode}";
            return $"Refused: git {op} failed: {why}";
        }

        var decoded = DecodeUtf8Safe(capture.Bytes(), capture.Truncated);
        var text = SecretRedaction.Redact(TextEol.ToLf(decoded), sensitiveValues).TrimEnd('\n');

        if (result.ExitCode != 0)
        {
            var why = FirstText(result.Error, text) ?? $"exit {result.ExitCode}";
            return $"Refused: git {op} failed: {why}";
        }

        if (text.Length == 0)
        {
            return op switch
            {
                "diff" => "No differences found.",
                "log" => "No commits found.",
                _ => "No output.",
            };
        }

        if (text.Length > ToolReadMaxChars)
        {
            var cut = char.IsHighSurrogate(text[ToolReadMaxChars - 1]) ? ToolReadMaxChars - 1 : ToolReadMaxChars;
            var kept = text[..cut].TrimEnd('\n');
            var countLabel = capture.Truncated ? $"{cut}+" : $"{cut} of {text.Length}";
            return kept + $"\n\n[Truncated at {countLabel} characters. "
                   + "Narrow with path=... or pass stat_only=true for a summary.]";
        }

        if (capture.Truncated)
        {
            return text + $"\n\n[Truncated after {ToolReadMaxBytes} bytes of output. "
                   + "Narrow with path=... or pass stat_only=true for a summary.]";
        }

        return text;
    }

    private static List<string> BuildReadToolArgs(
        string op, string? cleanRev, string? cleanBaseRef, string? cleanPath,
        bool staged, bool statOnly, int limit)
    {
        var args = new List<string>(BaseArguments)
        {
            "-c", "core.fsmonitor=false",
            "-c", "log.showSignature=false",
            "-c", "diff.external=",
            "--literal-pathspecs",
        };
        switch (op)
        {
            case "diff":
                args.Add("diff");
                args.Add("--no-ext-diff");
                args.Add("--no-textconv");
                if (staged) args.Add("--cached");
                if (statOnly) args.Add("--stat");
                if (cleanBaseRef is not null) args.Add(cleanBaseRef);
                break;
            case "log":
                var count = Math.Clamp(limit <= 0 ? 10 : limit, 1, 50);
                args.Add("log");
                args.Add($"-n{count}");
                args.Add("--no-textconv");
                args.Add("--date=short");
                args.Add("--pretty=format:%h %ad %an — %s");
                if (statOnly) args.Add("--stat");
                if (cleanRev is not null) args.Add(cleanRev);
                break;
            case "show":
                args.Add("show");
                args.Add("--no-ext-diff");
                args.Add("--no-textconv");
                args.Add("--date=short");
                if (statOnly) args.Add("--stat");
                args.Add(cleanRev!);
                break;
        }

        // Always terminate revisions/options with "--" and scope to cleanPath or "." so parent git repos cannot leak sibling files.
        args.Add("--");
        args.Add(cleanPath ?? ".");
        return args;
    }

    private static string DecodeUtf8Safe(byte[] bytes, bool truncated)
    {
        if (bytes.Length == 0) return "";
        var len = bytes.Length;
        if (truncated)
        {
            // Trim a trailing incomplete UTF-8 multi-byte sequence split by the byte capture cap.
            var back = 0;
            while (back < 3 && back < len && (bytes[len - 1 - back] & 0xC0) == 0x80)
                back++;
            var leadIndex = len - 1 - back;
            if (leadIndex >= 0)
            {
                var lead = bytes[leadIndex];
                var expected = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
                if (expected > len - leadIndex)
                    len = leadIndex;
            }
        }
        return Encoding.UTF8.GetString(bytes, 0, len);
    }

    private static string FormatToolStatus(GitRepositoryState state, string scopeRoot, WorkspaceGuards? guards)
    {
        if (!state.IsReadable)
        {
            return state.Outcome switch
            {
                GitReadOutcome.NoWorkspace => "Refused: no workspace directory is available.",
                GitReadOutcome.NotARepository => "Refused: this directory is not a git repository.",
                GitReadOutcome.GitMissing => "Refused: git was not found on this machine.",
                GitReadOutcome.UnsafeRepository => "Refused: git refused this directory due to safe.directory ownership.",
                _ => $"Refused: could not read git status{(state.Detail is { Length: > 0 } d ? ": " + d : "")}.",
            };
        }

        var sb = new StringBuilder();
        sb.Append("Branch: ").Append(state.Branch ?? "HEAD (detached)");
        if (state.HasUpstream)
            sb.Append($" ({state.Ahead} ahead, {state.Behind} behind)");
        sb.Append('\n');

        // Git already scoped entries to cleanPath ?? "." (handling symlinks); exclude protected paths here.
        var repoRoot = Path.GetFullPath(state.Root ?? scopeRoot);
        var visibleEntries = state.Entries.Where(entry =>
        {
            if (FullPathInside(repoRoot, entry.RelativePath) is not { } fullEntry) return false;
            return guards is null || !WorkspacePaths.IsProtected(fullEntry, guards);
        }).ToArray();

        if (visibleEntries.Length == 0)
        {
            sb.Append("Clean working tree.");
            return sb.ToString();
        }

        var staged = visibleEntries.Where(e => !e.Untracked && e.IndexState is { Length: > 0 } && e.IndexState != " ").ToArray();
        var unstaged = visibleEntries.Where(e => !e.Untracked && e.WorktreeState is { Length: > 0 } && e.WorktreeState != " ").ToArray();
        var untracked = visibleEntries.Where(e => e.Untracked).ToArray();

        if (staged.Length > 0)
        {
            sb.Append($"Staged ({staged.Length}):\n");
            foreach (var entry in staged)
                sb.Append($"  {entry.IndexState} {entry.RelativePath}\n");
        }
        if (unstaged.Length > 0)
        {
            sb.Append($"Unstaged ({unstaged.Length}):\n");
            foreach (var entry in unstaged)
                sb.Append($"  {entry.WorktreeState} {entry.RelativePath}\n");
        }
        if (untracked.Length > 0)
        {
            sb.Append($"Untracked ({untracked.Length}):\n");
            foreach (var entry in untracked)
                sb.Append($"  ? {entry.RelativePath}\n");
        }
        if (state.Truncated)
            sb.Append($"[List truncated at {MaxEntries} entries.]\n");
        return sb.ToString().TrimEnd('\n');
    }

    private static bool TryValidateRef(string? value, string argName, out string? clean, out string? error)
    {
        clean = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        var trimmed = value.Trim();
        if (trimmed.Length > MaxRefLength)
        {
            error = $"Refused: '{argName}' exceeds {MaxRefLength} characters.";
            return false;
        }
        if (trimmed.StartsWith('-'))
        {
            error = $"Refused: '{argName}' must not start with '-'.";
            return false;
        }
        if (trimmed.Contains(':'))
        {
            error = $"Refused: '{argName}' must not contain ':' object-path or pathspec syntax.";
            return false;
        }
        if (trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            error = $"Refused: '{argName}' must not contain whitespace or control characters.";
            return false;
        }
        clean = trimmed;
        return true;
    }

    private static bool TryValidateRelativePath(string? value, out string? clean, out string? error)
    {
        clean = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        var trimmed = value.Trim();
        if (trimmed.Any(char.IsControl))
        {
            error = "Refused: 'path' must not contain control characters.";
            return false;
        }
        if (Path.IsPathRooted(trimmed) || trimmed.StartsWith('~') || trimmed.StartsWith('-') || trimmed.StartsWith(':'))
        {
            error = "Refused: 'path' must be a repository-relative path.";
            return false;
        }
        var normalized = trimmed.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        if (normalized is "." or "")
            return true;
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
        {
            error = "Refused: 'path' must not escape the repository with '..'.";
            return false;
        }
        clean = string.Join('/', segments);
        return true;
    }
}
