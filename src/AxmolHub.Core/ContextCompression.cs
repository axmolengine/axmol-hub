namespace AxmolHub.Core;

/// <summary>
/// Where a conversation may be cut in half for summarization. A provider rejects an assistant message whose
/// tool call has no result, so a cut landing between the two invalidates both halves — the archived prefix on
/// replay and the summary request itself. Walking the boundary back until the prefix is pair-closed beats
/// reasoning about every transcript shape, which is why the compression cut cannot simply be
/// "everything but the newest four turns".
/// </summary>
public static class ContextCompression
{
    /// <summary>Adds a freshly summarized range to the summary already stored rather than replacing it.</summary>
    /// <para>Every compaction covers turns the previous summary never saw, so rewriting the stored text through one
    /// more summary loses detail that nothing left in the transcript can restore: the third summary is a summary of
    /// a summary of a summary, and the loss compounds with the session's length. Sections are kept side by side
    /// instead, and the newest one — the turns a person is actually still working on — survives verbatim.</para>
    public static string AddSection(string? previous, string section)
    {
        if (string.IsNullOrWhiteSpace(previous)) return section;
        if (string.IsNullOrWhiteSpace(section)) return previous;
        return previous + "\n\n" + section;
    }

    /// <summary>Whether a stored summary has outgrown what may be stored, so the next summarization has to rewrite
    /// it whole instead of adding to it. Measured with the same bound that will be applied when it is injected, so
    /// "over the ceiling" means the same thing in both places.</summary>
    public static bool ExceedsCeiling(string? summary, int ceilingTokens)
        => !string.IsNullOrWhiteSpace(summary)
           && ToolResultCap.ApplyTokenBudget(summary, ceilingTokens).Length < summary.Length;

    /// <summary>The largest cut that still keeps the newest <paramref name="keepRecent"/> turns and leaves no
    /// unanswered tool call in the archived prefix.</summary>
    public static int CutPoint(IReadOnlyList<ChatTurn> messages, int keepRecent = 4)
    {
        var cut = Math.Max(0, messages.Count - Math.Max(0, keepRecent));
        while (cut > 0 && SplitsToolCall(messages, cut)) cut--;
        return cut;
    }

    // Never let the sliding window discard the start of a prefix we are about to archive.
    // Prefer complete turns. Only shorten a tool result if even the first pair cannot fit.
    public static IReadOnlyList<ChatTurn> FitSummaryPrefix(IReadOnlyList<ChatTurn> prefix, int budget)
    {
        if (budget <= 0 || prefix.Count < ContextCompaction.SummarizablePrefixMinimum) return [];
        var count = 0;
        var remaining = budget;
        foreach (var turn in prefix)
        {
            remaining -= ContextTrimmer.EstimateTokens(turn);
            if (remaining < 0) break;
            count++;
        }
        if (count == prefix.Count) return prefix;
        count = CutPoint(prefix, prefix.Count - count);
        if (count >= ContextCompaction.SummarizablePrefixMinimum) return prefix.Take(count).ToList();
        var first = ContextCompaction.SummarizablePrefixMinimum;
        while (first < prefix.Count && SplitsToolCall(prefix, first)) first++;
        var batch = prefix.Take(first).ToList();
        var excess = batch.Sum(ContextTrimmer.EstimateTokens) - budget;
        var reduced = ContextElider.Clear(batch, batch.Count, excess);
        return reduced.Tokens >= excess ? reduced.Messages : [];
    }

    public static bool SplitsToolCall(IReadOnlyList<ChatTurn> messages, int cut)
    {
        if (cut <= 0 || cut >= messages.Count) return false;

        var answered = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < cut; i++)
            if (messages[i].Role == ChatRoles.Tool && messages[i].ToolCallId is { Length: > 0 } id) answered.Add(id);
        for (var i = 0; i < cut; i++)
            if (messages[i].Role == ChatRoles.Assistant && messages[i].ToolCallId is { Length: > 0 } id && !answered.Contains(id))
                return true;

        // A suffix starting with a result means its call stayed behind in the prefix, which the scan above
        // already reports; this keeps the invariant visible at the boundary itself.
        return messages[cut].Role == ChatRoles.Tool;
    }

    /// <summary>
    /// Flattens a session's stored summary, metadata and turns into a single plain-text transcript for a
    /// stateless one-turn handoff summary request. Flattening keeps the summarizing call at exactly one user
    /// turn so a relay's per-session turn limit cannot refuse the summary that is meant to escape it.
    /// Returns an empty string when there is no conversational content to hand off.
    /// </summary>
    public static string BuildHandoffTranscript(
        IReadOnlyList<ChatTurn> turns,
        string? previousSummary,
        int summaryStart,
        string? goal,
        string? goalState,
        IReadOnlyList<ChangedFile>? changedFiles,
        int inputBudgetTokens)
    {
        var start = Math.Clamp(summaryStart, 0, turns.Count);
        var toolNames = TranscriptProjection.CallNames(turns);
        var byId = new Dictionary<string, ChatTurn>(StringComparer.Ordinal);
        foreach (var t in turns)
            if (t.Id is { Length: > 0 } tid) byId[tid] = t;

        var blocks = new List<string>();
        var latestUserBlockIndex = -1;
        for (var i = start; i < turns.Count; i++)
        {
            var turn = turns[i];
            if (FormatHandoffTurn(turn, byId, toolNames) is not { } block) continue;
            if (turn.Role == ChatRoles.User && turn.InjectedFrom is null
                && (!string.IsNullOrWhiteSpace(turn.Text) || !string.IsNullOrWhiteSpace(turn.AttachedContext)))
                latestUserBlockIndex = blocks.Count;
            blocks.Add(block);
        }

        if (blocks.Count == 0 && string.IsNullOrWhiteSpace(previousSummary))
            return "";

        var budget = Math.Max(512, inputBudgetTokens);
        var headerBudget = budget / 2;
        var headerParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(previousSummary))
            headerParts.Add("[Earlier summary]\n" + Cap(previousSummary.Trim(), Math.Max(192, budget / 3)));
        if (!string.IsNullOrWhiteSpace(goal))
            headerParts.Add($"[Active goal{(string.IsNullOrWhiteSpace(goalState) ? "" : $" ({goalState})")}]\n"
                + Cap(goal.Trim(), Math.Min(512, headerBudget / 2)));
        if (changedFiles is { Count: > 0 })
        {
            var modified = changedFiles
                .Where(f => f.Verdict is ChangeVerdict.Created or ChangeVerdict.Edited
                    or ChangeVerdict.Deleted or ChangeVerdict.Moved)
                .Select(f => $"- {f.Verdict}: {f.RelativePath}")
                .Distinct(StringComparer.Ordinal)
                .Take(40)
                .ToList();
            if (modified.Count > 0)
                headerParts.Add("[Modified files]\n" + string.Join('\n', modified));
        }

        var header = headerParts.Count > 0 ? Cap(string.Join("\n\n", headerParts), headerBudget) : "";
        var remaining = Math.Max(128, budget - (header.Length > 0 ? ContextTrimmer.EstimateTokens(header) : 0) - 64);
        var kept = new List<string>();
        var keptLatestUser = false;
        var omitted = false;
        for (var i = blocks.Count - 1; i >= 0; i--)
        {
            var tokens = ContextTrimmer.EstimateTokens(blocks[i]);
            if (tokens <= remaining)
            {
                kept.Add(blocks[i]);
                keptLatestUser |= i == latestUserBlockIndex;
                remaining -= tokens;
            }
            else
            {
                if (kept.Count == 0)
                {
                    kept.Add(Cap(blocks[i], remaining));
                    keptLatestUser = i == latestUserBlockIndex;
                    omitted = i > 0;
                }
                else omitted = true;
                break;
            }
        }
        kept.Reverse();

        // Reserve room for the latest real user request if a long trailing tool chain would otherwise crowd it out.
        var sections = new List<string>();
        if (header.Length > 0) sections.Add(header);
        if (!keptLatestUser && latestUserBlockIndex >= 0)
            sections.Add("[Latest user request]\n" + Cap(blocks[latestUserBlockIndex], Math.Min(400, budget / 4)));
        if (omitted) sections.Add("[... earlier turns omitted to fit budget ...]");
        if (kept.Count > 0) sections.Add("[Conversation transcript]\n" + string.Join("\n\n", kept));
        return TextEol.ToLf(string.Join("\n\n", sections));
    }

    private static string? FormatHandoffTurn(
        ChatTurn turn, Dictionary<string, ChatTurn> byId, Dictionary<string, string> toolNames)
    {
        if (turn.Role == ChatRoles.User)
        {
            var parts = new List<string>();
            if (turn.ReplyToId is { Length: > 0 } replyId && byId.TryGetValue(replyId, out var cited)
                && !string.IsNullOrWhiteSpace(cited.Text))
                parts.Add("[Replying to] " + Cap(cited.Text.Trim(), 200));
            if (!string.IsNullOrWhiteSpace(turn.Text)) parts.Add(turn.Text.Trim());
            if (turn.Images.Count > 0) parts.Add($"[{turn.Images.Count} image(s) attached]");
            if (!string.IsNullOrWhiteSpace(turn.AttachedContext))
                parts.Add("[Attached context]\n" + Cap(turn.AttachedContext.Trim(), 600));
            if (parts.Count == 0) return null;
            var label = turn.InjectedFrom is { Length: > 0 } ? "[Message from another session]" : "[User]";
            return label + "\n" + Cap(string.Join('\n', parts), 2000);
        }
        if (turn.Role == ChatRoles.Assistant)
        {
            if (turn.ToolCallId is { Length: > 0 })
            {
                var name = string.IsNullOrWhiteSpace(turn.ToolName) ? "tool" : turn.ToolName;
                var args = string.IsNullOrWhiteSpace(turn.ToolArguments) ? "" : " " + Cap(turn.ToolArguments.Trim(), 300);
                var narration = turn.Text.Trim();
                var callLine = $"[Tool call: {name}]{args}";
                return narration.Length > 0 ? "[Assistant]\n" + Cap(narration, 800) + "\n" + callLine : callLine;
            }
            return string.IsNullOrWhiteSpace(turn.Text) ? null : "[Assistant]\n" + Cap(turn.Text.Trim(), 2000);
        }
        if (turn.Role == ChatRoles.Tool)
        {
            var name = turn.ToolCallId is { Length: > 0 } id && toolNames.TryGetValue(id, out var mapped) ? mapped : "tool";
            var status = turn.ToolFailed ? ", failed" : "";
            if (ContextElider.IsCleared(turn)) return $"[Tool result ({name}{status}): cleared]";
            var output = turn.Text.Trim();
            return output.Length == 0 ? null : $"[Tool result ({name}{status})]\n" + Cap(output, turn.ToolFailed ? 600 : 400);
        }
        return null;
    }

    private static string Cap(string text, int maxTokens) => ToolResultCap.ApplyTokenBudget(text, maxTokens);
}
