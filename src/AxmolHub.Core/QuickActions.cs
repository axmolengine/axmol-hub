using System.Text.Json;

namespace AxmolHub.Core;

public static class QuickActionKinds
{
    public const string Reply = "reply";
    public const string GitCommit = "git:commit";
    public const string GitPush = "git:push";
    public const string GitCommitPush = "git:commit_push";

    public static bool IsGit(string? kind) => kind is GitCommit or GitPush or GitCommitPush;
}

/// <summary>One model-suggested quick reply or local deterministic action attached to a completed assistant turn.</summary>
public sealed record QuickAction(string Kind, string Label = "");

/// <summary>Parses, strips, and resolves the optional trailing <c>Quick actions: [...]</c> metadata line.</summary>
public static class QuickActions
{
    public const string Marker = "Quick actions:";
    public const int MaxCount = 3;
    public const int MaxLabelLength = 48;

    public static bool IsWellFormedLine(string? line) => TryParseLine(line, out _);

    /// <summary>Extracts one trailing <c>Quick actions: [...]</c> line outside code fences and strips it from the text.</summary>
    public static (List<QuickAction> Actions, string Text) Extract(string? text)
    {
        var normalized = TextEol.ToLf(text ?? "");
        if (normalized.Length == 0) return ([], normalized);

        var lines = normalized.Split('\n');
        var outside = new bool[lines.Length];
        var fences = new MarkdownFenceTracker();
        for (var i = 0; i < lines.Length; i++)
            if (!fences.Advance(lines[i])) outside[i] = !fences.IsInsideFence;

        var found = -1;
        List<QuickAction>? actions = null;
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0) continue;
            if (!outside[i]) break;
            if (trimmed is GoalContinuation.CompleteMarker or GoalContinuation.BlockedMarker
                || CommitSummary.IsWellFormedLine(trimmed)) continue;
            if (!TryParseLine(trimmed, out var parsed)) break;
            if (found >= 0) return ([], normalized);
            found = i;
            actions = parsed;
        }
        if (found < 0) return ([], normalized);

        var before = string.Join('\n', lines[..found]).TrimEnd();
        var after = string.Join('\n', lines[(found + 1)..]).Trim();
        var cleaned = before.Length == 0 ? after : after.Length == 0 ? before : before + "\n\n" + after;
        return (actions ?? [], cleaned);
    }

    /// <summary>Filters explicit actions for the current workspace and fills Commit-summary Git fallbacks within <see cref="MaxCount"/>.</summary>
    public static List<QuickAction> Resolve(IReadOnlyList<QuickAction>? explicitActions, bool gitEligible, bool hasCommitSummary)
    {
        var resolved = new List<QuickAction>(MaxCount);
        var seenGit = new HashSet<string>(StringComparer.Ordinal);
        if (explicitActions is not null)
        {
            foreach (var action in explicitActions)
            {
                if (resolved.Count >= MaxCount) break;
                if (QuickActionKinds.IsGit(action.Kind))
                {
                    if (gitEligible && seenGit.Add(action.Kind)) resolved.Add(action);
                }
                else if (action.Kind == QuickActionKinds.Reply && !string.IsNullOrWhiteSpace(action.Label))
                {
                    resolved.Add(action);
                }
            }
        }
        if (seenGit.Count == 0 && gitEligible && hasCommitSummary)
        {
            if (resolved.Count >= MaxCount) resolved.RemoveAt(resolved.Count - 1);
            foreach (var kind in new[] { QuickActionKinds.GitCommit, QuickActionKinds.GitCommitPush, QuickActionKinds.GitPush })
                if (resolved.Count < MaxCount) resolved.Add(new QuickAction(kind));
        }
        return resolved;
    }

    private static bool TryParseLine(string? line, out List<QuickAction> actions)
    {
        actions = [];
        if (string.IsNullOrWhiteSpace(line)) return false;
        var span = line.Trim();
        if (!span.StartsWith(Marker, StringComparison.OrdinalIgnoreCase)) return false;
        var payload = span[Marker.Length..].Trim();
        if (payload.Length < 2 || payload[0] != '[' || payload[^1] != ']') return false;

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (actions.Count >= MaxCount) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (Str(item, "action") is { } rawAction)
                {
                    var kind = rawAction.Trim().ToLowerInvariant();
                    if (QuickActionKinds.IsGit(kind) && seen.Add(kind)) actions.Add(new QuickAction(kind));
                    continue;
                }
                var label = Str(item, "label")?.Trim() ?? "";
                if (label.Length is > 0 and <= MaxLabelLength && !label.Any(char.IsControl) && seen.Add($"r:{label}"))
                    actions.Add(new QuickAction(QuickActionKinds.Reply, label));
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static string? Str(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                return prop.Value.GetString();
        return null;
    }
}
