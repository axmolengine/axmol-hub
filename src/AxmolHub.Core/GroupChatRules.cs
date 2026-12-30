using System.Text;
using System.Text.RegularExpressions;

namespace AxmolHub.Core;

/// <summary>Pure mention parsing, relay budgeting and cross-provider history projection for group task sessions.</summary>
public static class GroupChatRules
{
    public const int MaxMembers = 8;
    public const int MaxParallelMembers = 4;
    public const int MaxParallelPerProvider = 2;
    public const int DefaultMaxAutoHops = 4;
    public const int MaxAutoFanOut = 2;
    public const int MaxAutoRepliesPerMember = 2;
    public const int MaxNameLength = 40;
    public const int MaxRolePromptLength = 2000;
    public const string EveryoneKeywordEn = "all";
    public const string EveryoneKeywordZh = "所有人";

    public static bool ValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        return trimmed.Length is > 0 and <= MaxNameLength
               && !string.Equals(trimmed, EveryoneKeywordZh, StringComparison.Ordinal)
               && !trimmed.Equals(EveryoneKeywordEn, StringComparison.OrdinalIgnoreCase)
               && !trimmed.Any(c => char.IsControl(c) || c is '@' or '`');
    }

    public static string ShortModelLabel(string modelName)
    {
        var tail = modelName.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
        if (tail.Length > MaxNameLength) tail = tail[..MaxNameLength].Trim();
        return ValidName(tail) ? tail : "AI";
    }

    public static string UniqueName(string? candidate, IReadOnlyList<ChatMember> existing, string? excludeMemberId = null)
    {
        var baseName = ValidName(candidate) ? candidate!.Trim() : "AI";
        bool Taken(string value) => existing.Any(m =>
            !string.Equals(m.Id, excludeMemberId, StringComparison.Ordinal)
            && m.DisplayName.Equals(value, StringComparison.OrdinalIgnoreCase));
        if (!Taken(baseName)) return baseName;
        for (var n = 2; n < 1000; n++)
        {
            var suffix = $" {n}";
            var stem = baseName.Length + suffix.Length > MaxNameLength
                ? baseName[..(MaxNameLength - suffix.Length)].TrimEnd()
                : baseName;
            var numbered = stem + suffix;
            if (!Taken(numbered)) return numbered;
        }
        return baseName;
    }

    public sealed record MentionResult(IReadOnlyList<string> MemberIds, bool MentionsAll);

    public static MentionResult ParseMentions(string? text, IReadOnlyList<ChatMember> members)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('@') || members.Count == 0)
            return new([], false);
        var ordered = members.Where(m => ValidName(m.DisplayName))
            .OrderByDescending(m => m.DisplayName.Length)
            .ToArray();
        var alternatives = string.Join('|',
            ordered.Select(m => Regex.Escape(m.DisplayName))
                .Append(EveryoneKeywordZh)
                .Append(EveryoneKeywordEn));
        var pattern = @"(?<![\p{L}\p{N}_@\\])@(" + alternatives + @")(?![\p{L}\p{N}_])";
        var ids = new List<string>();
        var all = false;
        foreach (Match match in Regex.Matches(WithoutCode(text), pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            var value = match.Groups[1].Value;
            if (value == EveryoneKeywordZh || value.Equals(EveryoneKeywordEn, StringComparison.OrdinalIgnoreCase))
            {
                all = true;
            }
            else if (ordered.FirstOrDefault(m => m.DisplayName.Equals(value, StringComparison.OrdinalIgnoreCase)) is { } member
                     && !ids.Contains(member.Id))
            {
                ids.Add(member.Id);
            }
        }
        return new(ids, all);
    }

    /// <summary>
    /// Resolves the effective workspace permission cap for a turn by intersecting the session workflow mode
    /// (<see cref="ChatModes"/>) with the member's configured access (<see cref="ChatMemberAccess"/>).
    /// </summary>
    public static string EffectiveAccess(string? sessionMode, string? memberAccess)
        => ChatModes.Normalize(sessionMode) is ChatModes.Ask or ChatModes.Plan
            ? ChatMemberAccess.Read
            : ChatMemberAccess.Normalize(memberAccess);

    /// <summary>
    /// Returns true when a multi-member group wave can safely run in parallel without workspace conflicts,
    /// tool-approval ambiguity, or stateful ACP process contention.
    /// </summary>
    public static bool CanRunParallelWave(
        IReadOnlyList<ChatMember> targets,
        string? sessionMode,
        Func<ChatMember, bool> isAcpProvider,
        bool requireNetworkApproval)
    {
        if (targets.Count < 2 || requireNetworkApproval) return false;
        foreach (var member in targets)
        {
            if (EffectiveAccess(sessionMode, member.Access) != ChatMemberAccess.Read || isAcpProvider(member))
                return false;
        }
        return true;
    }

    public sealed record PlanExecutorResolution(IReadOnlyList<ChatMember> WriteMembers, ChatMember? Selected);

    /// <summary>Selects the writable group member that should execute an approved plan.</summary>
    public static PlanExecutorResolution ResolvePlanExecutor(
        IReadOnlyList<ChatMember> members,
        string? defaultMemberId,
        string? preferredMemberId = null)
    {
        var writers = members.Where(m => ChatMemberAccess.Normalize(m.Access) == ChatMemberAccess.Write).ToArray();
        if (writers.Length == 0) return new([], null);
        var selected = (!string.IsNullOrEmpty(preferredMemberId)
                ? writers.FirstOrDefault(m => string.Equals(m.Id, preferredMemberId, StringComparison.Ordinal))
                : null)
            ?? (!string.IsNullOrEmpty(defaultMemberId)
                ? writers.FirstOrDefault(m => string.Equals(m.Id, defaultMemberId, StringComparison.Ordinal))
                : null)
            ?? writers[0];
        return new(writers, selected);
    }

    public static IReadOnlyList<ChatMember> ResolveUserTargets(
        string? text,
        IReadOnlyList<ChatMember> members,
        string? defaultMemberId = null)
    {
        if (members.Count == 0) return [];
        var mentions = ParseMentions(text, members);
        if (mentions.MentionsAll) return [.. members];
        if (mentions.MemberIds.Count > 0)
        {
            var byId = members.ToDictionary(m => m.Id, StringComparer.Ordinal);
            return mentions.MemberIds.Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
        }
        var primary = members.FirstOrDefault(m => string.Equals(m.Id, defaultMemberId, StringComparison.Ordinal))
                      ?? members[0];
        return [primary];
    }

    public static IReadOnlyList<ChatMember> ResolveRelayTargets(
        string? replyText,
        ChatMember speaker,
        IReadOnlyList<ChatMember> members,
        IDictionary<string, int> memberWakes,
        int currentHop,
        int maxHops = DefaultMaxAutoHops,
        IReadOnlySet<string>? pendingMemberIds = null,
        int maxRepliesPerMember = MaxAutoRepliesPerMember)
    {
        if (currentHop < 0 || currentHop >= maxHops || maxRepliesPerMember <= 0 || string.IsNullOrWhiteSpace(replyText))
            return [];
        // AI replies never expand @all to prevent runaway broadcasts.
        var mentions = ParseMentions(replyText, members);
        if (mentions.MemberIds.Count == 0) return [];
        var byId = members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var targets = new List<ChatMember>(MaxAutoFanOut);
        foreach (var id in mentions.MemberIds)
        {
            if (string.Equals(id, speaker.Id, StringComparison.Ordinal)) continue;
            if (!byId.TryGetValue(id, out var target)) continue;
            if (pendingMemberIds?.Contains(id) == true) continue;
            var wakes = memberWakes.TryGetValue(id, out var count) ? count : 0;
            if (wakes >= maxRepliesPerMember) continue;
            memberWakes[id] = wakes + 1;
            targets.Add(target);
            if (targets.Count == MaxAutoFanOut) break;
        }
        return targets;
    }

    /// <summary>
    /// Projects a shared group transcript for one speaking member so foreign tool calls and provider-specific
    /// thinking signatures (e.g. Claude thinking blocks, Gemini thought signatures) never cross provider
    /// boundaries, while keeping this member's own turns intact.
    /// </summary>
    public static List<ChatTurn> ProjectHistoryForMember(IReadOnlyList<ChatTurn> history, ChatMember speaker)
    {
        var projected = new List<ChatTurn>(history.Count);
        var ownCallIds = new HashSet<string>(StringComparer.Ordinal);
        var pendingForeign = new StringBuilder();

        void FlushForeign()
        {
            if (pendingForeign.Length == 0) return;
            projected.Add(ChatTurn.User(pendingForeign.ToString().TrimEnd()));
            pendingForeign.Clear();
        }

        foreach (var turn in history)
        {
            if (turn.Role == ChatRoles.Notice) continue;

            if (turn.Role == ChatRoles.User)
            {
                FlushForeign();
                projected.Add(turn);
                continue;
            }

            if (turn.Role == ChatRoles.Tool)
            {
                var belongsToSpeaker = string.IsNullOrEmpty(turn.SpeakerMemberId)
                    || string.Equals(turn.SpeakerMemberId, speaker.Id, StringComparison.Ordinal);
                if (belongsToSpeaker && turn.ToolCallId is { Length: > 0 } callId && ownCallIds.Contains(callId))
                {
                    FlushForeign();
                    projected.Add(turn);
                }
                continue;
            }

            if (turn.Role == ChatRoles.Assistant)
            {
                var isOwn = string.Equals(turn.SpeakerMemberId, speaker.Id, StringComparison.Ordinal);
                if (isOwn)
                {
                    FlushForeign();
                    if (turn.ToolCallId is { Length: > 0 } callId) ownCallIds.Add(callId);
                    projected.Add(turn);
                    continue;
                }

                // Foreign member (or pre-group assistant turn): keep only visible prose as attributed context.
                if (!string.IsNullOrWhiteSpace(turn.Text))
                {
                    var label = string.IsNullOrWhiteSpace(turn.SpeakerName) ? "Assistant" : turn.SpeakerName;
                    if (pendingForeign.Length > 0) pendingForeign.Append("\n\n");
                    pendingForeign.Append('[').Append(label).Append("]: ").Append(turn.Text.Trim());
                }
                continue;
            }

            FlushForeign();
            projected.Add(turn);
        }

        FlushForeign();
        return projected;
    }

    private static string WithoutCode(string text)
    {
        var output = new StringBuilder(text.Length);
        char? fence = null;
        foreach (var line in TextEol.ToLf(text).Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (fence is { } marker)
            {
                if (trimmed.StartsWith(new string(marker, 3), StringComparison.Ordinal)) fence = null;
            }
            else if (trimmed.StartsWith("```", StringComparison.Ordinal)) fence = '`';
            else if (trimmed.StartsWith("~~~", StringComparison.Ordinal)) fence = '~';
            else output.Append(Regex.Replace(line, @"(`+).*?\1", " "));
            output.Append('\n');
        }
        return output.ToString();
    }
}
