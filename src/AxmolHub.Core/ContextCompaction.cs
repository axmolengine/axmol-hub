namespace AxmolHub.Core;

/// <summary>
/// When a conversation gets compacted, how far, and by which tier.
///
/// <para>The rule used to be <c>used * 2 &gt;= budget</c> — half the raw window, with a single response: ask the
/// model to summarize. Half of a 128 000-token window is 64 000 tokens of transcript, so the trigger arrived long
/// before anything was wrong, and it arrived straight at the most expensive tier. These ratios separate <i>when</i>
/// to act from <i>what</i> to do about it, and the room they are measured against is the window minus the answer's
/// share — what the conversation can actually hold.</para>
///
/// <para>Acting at 85% leaves a segment's worth of tool results before the ceiling. Stopping at 60% means one
/// compaction buys a quarter of the window rather than a few more messages. Normal compaction summarizes a
/// pair-closed prefix. Clearing stored results is reserved for overflow recovery.</para>
/// </summary>
public static class ContextCompaction
{
    /// <summary>How full the room has to be before anything is done about it.</summary>
    public const double TriggerRatio = 0.85;

    /// <summary>How full the conversation should be left. A tier that cannot get under this has not finished the
    /// job, and the tier below is what gets asked to finish it.</summary>
    public const double TargetRatio = 0.60;

    /// <summary>How full before compaction is admitted to having failed. Past this the transcript's own floor —
    /// the system prompt, the tool declarations, and the newest turn, which is never dropped — is simply larger
    /// than the window, and pressing the same button again only spends another request.</summary>
    public const double HardStopRatio = 0.97;

    /// <summary>How many compactions may run without reaching <see cref="TargetRatio"/> before Hub stops
    /// compacting that session on its own. A person can still compress by hand: what is being bounded is Hub
    /// spending money in a loop, not a request someone asked for.</summary>
    public const int MaximumIneffectiveCompactions = 3;

    /// <summary>Give a failed summary fresh material before interrupting the same tool loop again.</summary>
    public const int RetryAfterCalls = 4;

    /// <summary>How full a conversation has to be before compressing it by hand is allowed. Below this a person
    /// is asking to summarize a session that still has most of its room, which spends a request to make the
    /// conversation worse: the summary replaces text the model could have read.
    ///
    /// <para>Only the hand-pressed button asks this. <see cref="ShouldCompact"/> stays the whole rule for a
    /// compaction Hub decides on: what is bounded there is the transcript's size, not a person's request.</para>
    /// </summary>
    public const double ManualFloorRatio = 0.5;

    /// <summary>Whether compressing this conversation by hand is worth doing rather than spending a request on a
    /// session that is not yet large enough to need one.</summary>
    public static bool CanCompactByHand(int used, int room) => Ratio(used, room) >= ManualFloorRatio;

    /// <summary>The newest tool results a clear leaves alone. The model is reasoning about these; a file it read
    /// six calls ago it can read again, and the one it just read it may still be quoting.</summary>
    public const int KeepRecentResults = 6;

    /// <summary>Fill of one conversation. A room of zero reads as full rather than empty: a model whose own
    /// schemas leave it no space is a real condition, and reporting 0% used is how an unfittable request gets
    /// sent anyway.</summary>
    public static double Ratio(int used, int room) => room <= 0 ? 1d : (double)used / room;

    /// <summary>Whether this conversation should be compacted at all.</summary>
    public static bool ShouldCompact(int used, int room) => Ratio(used, room) >= TriggerRatio;

    /// <summary>The meter displays the same threshold as the compaction decision.</summary>
    public static int TriggerTokens(int room) => (int)Math.Ceiling(room * TriggerRatio);

    /// <summary>Whether a tier finished the job.</summary>
    public static bool ReachedTarget(int used, int room) => Ratio(used, room) <= TargetRatio;

    /// <summary>How full the transcript may be left, in tokens, for a room of this size.</summary>
    public static int TargetTokens(int room) => (int)Math.Ceiling(Math.Max(0, room) * TargetRatio);

    /// <summary>The fewest messages a prefix must hold before summarizing it is worth a request. One message is
    /// not a prefix: both <c>CanCompressContext</c> and the request builder refuse fewer, so a candidate measure that
    /// counted them would report work no tier can do — the attempt then looks like a failure, and three of those
    /// block a session that is perfectly well.</summary>
    public const int SummarizablePrefixMinimum = 2;

    /// <summary>Whether this transcript has a prefix the summarizer may take, by the same rule the summarizer is
    /// asked with — one place, because the two drifting apart is exactly what reported a phantom candidate.</summary>
    public static bool CanSummarize(IReadOnlyList<ChatTurn> messages, int summaryThroughMessageCount)
        => ContextCompression.CutPoint(messages)
           - Math.Clamp(summaryThroughMessageCount, 0, messages.Count) >= SummarizablePrefixMinimum;

    /// <summary>The summarizable span after the summary boundary. Count tool results only once.
    /// This is the number a block records, so recovery can ask whether
    /// there is materially more to work with instead of merely whether candidates exist — a model that answers a
    /// summary with nothing leaves exactly the same candidates behind, and retrying those is a paid request that
    /// fails the same way.
    ///
    /// <para>Zero means no tier has anything to take back, which is the whole of "there are no candidates": the
    /// two questions were once two functions, each scanning the history for a cut point on every compaction
    /// attempt.</para>
    ///
    /// <para><b>The cut point is computed once, outside the loop, on purpose.</b> It walks the transcript and
    /// builds a set of answered call ids per step of its own while loop, so asking it per iteration turns a linear
    /// sum into a quadratic one — on a session with a thousand turns, on the thread that paints the window.</para>
    /// </summary>
    public static int CandidateTokens(IReadOnlyList<ChatTurn> messages, int summaryThroughMessageCount)
    {
        var start = Math.Clamp(summaryThroughMessageCount, 0, messages.Count);
        var cut = ContextCompression.CutPoint(messages);
        var span = 0;
        if (cut - start >= SummarizablePrefixMinimum)
            for (var index = start; index < cut; index++)
                span += ContextTrimmer.EstimateTokens(messages[index]);
        return span;
    }

    /// <summary>Whether a blocked session has enough new material to be worth another attempt.
    ///
    /// <para><b>Why twice as much, not "any".</b> A block is set by attempts that had something to work with and
    /// still left the session above target — a summary the model answered with nothing, say. Those candidates are
    /// still there afterwards, so lifting the block for their mere presence resets the allowance forever and buys
    /// the same failing request again. Waiting for twice as much makes recovery logarithmic in the conversation's
    /// growth: a session that keeps failing is retried once per doubling rather than once per round. A block
    /// recorded before this was tracked carries zero, and gets one attempt so age alone can never pin it.</para>
    /// </summary>
    public static bool ShouldRecover(int currentCandidates, int blockedCandidates)
        => blockedCandidates <= 0 || (long)currentCandidates >= 2L * blockedCandidates;

    /// <summary>Whether the conversation is past the point where any tier can help.</summary>
    public static bool IsHardStopped(int used, int room) => Ratio(used, room) >= HardStopRatio;
}

/// <summary>
/// Overflow recovery can clear older tool results in a request copy or the stored transcript.
///
/// <para><b>Nothing is ever removed.</b> A provider rejects an assistant message whose tool call has no result, so
/// dropping a result would invalidate the entire request — the same reason the summarizer's cut walks back off a
/// split pair. Replacing text keeps the call, its answer, and their order, which is what the transcript is for.
/// The picture references go and their files do not: the bytes in the session's image directory are the user's
/// attachment, and the request boundary already decides per call whether to load them.</para>
/// </summary>
public static class ContextElider
{
    /// <summary>The marker that says a turn's body was cleared here rather than never written. Tested by prefix,
    /// so clearing an already-cleared turn does nothing and the meter can count what is left.</summary>
    public const string Marker = "[context cleared";

    /// <summary>How far the last clear reached, as a message count. A watermark rather than a re-scan because the
    /// turns after it are the ones the model is working with today, and a second clear must not reach back into
    /// them while the first one's savings are still being spent.</summary>
    public static int Boundary(IReadOnlyList<ChatTurn> messages, int keepRecent = ContextCompaction.KeepRecentResults)
        => ContextCompression.CutPoint(messages, keepRecent);

    /// <summary>Whether this turn's body is a placeholder rather than an answer.</summary>
    public static bool IsCleared(ChatTurn? turn)
        => turn?.Text.StartsWith(Marker, StringComparison.Ordinal) == true;

    /// <summary>Whether clearing this turn would buy anything. A failed call's one-line error and an already
    /// cleared result are both smaller than the sentence that would replace them.</summary>
    public static bool IsClearable(ChatTurn turn)
        => turn.Role == ChatRoles.Tool && !IsCleared(turn)
           && (turn.Text.Length > SmallestWorthClearing || turn.Images.Count > 0);

    /// <summary>Below this the placeholder costs more than it saves.</summary>
    private const int SmallestWorthClearing = 200;

    /// <summary>Shorten only the unsummarized range, oldest first. Keep the original timestamps so
    /// the meter cannot count a rewritten turn as new input after the last measurement.</summary>
    public static ClearedToolResults Clear(IReadOnlyList<ChatTurn> messages, int through, int budgetTokens,
        int from = 0)
    {
        var kept = messages.ToList();
        var saved = 0;
        var index = Math.Max(0, from);
        through = Math.Min(through, kept.Count);
        for (; index < through && saved < budgetTokens; index++)
        {
            var turn = kept[index];
            if (!IsClearable(turn)) continue;
            var cleared = turn with { Text = PlaceholderFor(turn), Images = [] };
            var saving = ContextTrimmer.EstimateTokens(turn) - ContextTrimmer.EstimateTokens(cleared);
            if (saving <= 0) continue;
            kept[index] = cleared;
            saved += saving;
        }
        return new ClearedToolResults(kept, Math.Min(index, through), saved);
    }

    public readonly record struct ClearedToolResults(List<ChatTurn> Messages, int Through, int Tokens);

    private static string PlaceholderFor(ChatTurn turn)
    {
        var pictures = turn.Images.Count;
        // Named with the tool that answered and the size that was there: the one way back is to ask that tool
        // again, and a model reading only "[cleared]" cannot tell a file it can re-read from a step that was
        // skipped. The call and its arguments are the turn before this one, which clearing never touches, so the
        // tool's name here plus that call is enough to reconstruct what was lost.
        var tool = string.IsNullOrEmpty(turn.ToolName) ? "the tool" : turn.ToolName;
        var body = $"{Marker}: {tool} returned {turn.Text.Length} characters; the answer was removed to keep this "
                   + $"conversation inside the model's window — call {tool} again if you still need it]";
        return pictures == 0
            ? body
            : $"{Marker}: {tool} returned {turn.Text.Length} characters and {pictures} captured picture(s); both "
              + "were removed to keep this conversation inside the model's window — the picture files are still on "
              + $"disk, and {tool} can be called again if you still need them]";
    }
}
