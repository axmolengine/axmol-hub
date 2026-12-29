namespace AxmolHub.Core;

/// <summary>Goal-level decisions; provider attempts never enter these counters.</summary>
public static class GoalContinuation
{
    public const int DefaultLimit = 0;
    public const int EmptyRunLimit = 3;
    public const string CompleteMarker = "[GOAL_COMPLETE]";
    public const string BlockedMarker = "[GOAL_BLOCKED]";

    /// <summary>Only a standalone final control line outside Markdown fences is executable metadata.
    /// An optional commit-summary trailer may follow it; ordinary prose may not.</summary>
    public static (string? Marker, string Text) ParseFinalMarker(string? answer)
    {
        var text = TextEol.ToLf(answer ?? "");
        var end = text.Length;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        var start = end == 0 ? 0 : text.LastIndexOf('\n', end - 1) + 1;
        var line = text[start..end];
        // App features emit trailing metadata. Optional commit-summary or quick-actions trailers must neither
        // hide a goal marker nor become a requirement for one.
        while (IsTrailingMetadataLine(line))
        {
            end = start;
            while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
            start = end == 0 ? 0 : text.LastIndexOf('\n', end - 1) + 1;
            line = text[start..end];
        }
        if (line is not (CompleteMarker or BlockedMarker)) return (null, text);
        var fences = new MarkdownFenceTracker();
        foreach (var previous in text[..start].Split('\n'))
            fences.Advance(previous);
        if (fences.IsInsideFence) return (null, text);
        var before = text[..start].TrimEnd();
        var after = text[end..].Trim();
        return (line, before.Length == 0 ? after : after.Length == 0 ? before : before + "\n\n" + after);
    }

    private static bool IsTrailingMetadataLine(string line)
        => CommitSummary.IsWellFormedLine(line) || QuickActions.IsWellFormedLine(line);

    public static GoalDecision Decide(string? answer, bool madeProgress, int emptyRuns, int continuations,
        int continuationLimit = DefaultLimit, int noProgressLimit = EmptyRunLimit,
        bool completionAllowed = true)
    {
        var marker = ParseFinalMarker(answer).Marker;
        if (marker == CompleteMarker && completionAllowed)
            return new(ChatGoalStates.Complete, false, 0, "model_reported");
        if (marker == BlockedMarker)
            return new(ChatGoalStates.Blocked, false, 0, "blocked");
        var empty = madeProgress ? 0 : emptyRuns + 1;
        if (empty >= noProgressLimit) return new(ChatGoalStates.Paused, false, empty, "no_progress");
        if (continuationLimit > 0 && continuations >= continuationLimit)
            return new(ChatGoalStates.BudgetLimited, false, empty, "limit");
        return new(ChatGoalStates.Active, true, empty, marker == CompleteMarker ? "verification_required" : null);
    }
}

public sealed record GoalDecision(string State, bool Continue, int EmptyRuns, string? Reason = null);
