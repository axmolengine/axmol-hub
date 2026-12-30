using System.Collections.Concurrent;
using System.Globalization;
using AxmolHub.Agent;
using AxmolHub.Core;
using static AxmolHub.ChatWorkspace;

namespace AxmolHub;

internal sealed partial class ChatExecutionCoordinator
{
    private sealed class GroupTurnQueue
    {
        public Queue<(string MemberId, int Hop)> Pending { get; } = new();
        public Dictionary<string, int> MemberWakes { get; } = new(StringComparer.Ordinal);
        public bool HadMultiTargetWave { get; set; }
        public bool CanFinalizePlan { get; set; }
    }

    private sealed record ParallelStreamSink(
        ConversationRun ParentRun,
        List<ChatTurn> BufferedToolTurns,
        object ToolLock);

    private sealed record ParallelMemberContext(
        ChatMember Member,
        IReadOnlyList<ChatTurn> SnapshotHistory,
        ParallelStreamSink Sink);

    private readonly Dictionary<string, GroupTurnQueue> _groupQueues = new(StringComparer.Ordinal);

    internal IReadOnlyList<string> QueuedGroupMemberNames(string conversationId)
    {
        if (!_groupQueues.TryGetValue(conversationId, out var queue) || queue.Pending.Count == 0) return [];
        var members = Sessions.Registry.Peek(conversationId)?.Members;
        if (members is null) return [];
        var names = new List<string>(queue.Pending.Count);
        foreach (var (memberId, _) in queue.Pending)
            if (members.FirstOrDefault(m => m.Id == memberId) is { } member)
                names.Add(member.DisplayName);
        return names;
    }

    internal void ClearGroupQueue(string conversationId) => _groupQueues.Remove(conversationId);

    internal void RemoveMemberFromGroupQueue(string conversationId, string memberId)
    {
        if (!_groupQueues.TryGetValue(conversationId, out var queue) || queue.Pending.Count == 0) return;
        var kept = queue.Pending.Where(entry => !string.Equals(entry.MemberId, memberId, StringComparison.Ordinal)).ToArray();
        queue.Pending.Clear();
        foreach (var entry in kept) queue.Pending.Enqueue(entry);
    }

    internal void StartApprovedPlanInGroup(string conversationId, ChatMember executor)
        => EnqueueGroupTargets(conversationId, [executor]);

    private ChatModelOption? ResolveGroupMemberModel(ChatMember member)
        => Providers.FindChatModel(member.ProviderId, member.ModelName);

    private void EnqueueGroupTargets(string conversationId, IReadOnlyList<ChatMember> targets,
        string? unansweredReason = null)
    {
        var queue = new GroupTurnQueue();
        foreach (var target in targets)
        {
            queue.MemberWakes[target.Id] = 1;
            queue.Pending.Enqueue((target.Id, 0));
        }
        _groupQueues[conversationId] = queue;
        StartNextQueuedGroupMember(conversationId, unansweredReason);
    }

    private void StartNextQueuedGroupMember(string conversationId, string? unansweredReason = null)
    {
        if (!_groupQueues.TryGetValue(conversationId, out var queue)) return;
        if (_disposed || IsRunning(conversationId)) return;
        var conversation = Sessions.Registry.Peek(conversationId) ?? Sessions.Registry.Load(conversationId);
        if (conversation is not { IsGroup: true, Archived: false })
        {
            _groupQueues.Remove(conversationId);
            return;
        }
        // Keep the group queue intact when temporarily waiting for a run slot, compaction, or handoff,
        // and reuse the existing wake queue to resume once capacity frees up.
        if (_compressingConversations.Contains(conversationId)
            || _handoffCancellations.ContainsKey(conversationId)
            || !HasRunSlot(conversation))
        {
            if (!_wakeQueue.Contains(conversationId)) _wakeQueue.Add(conversationId);
            return;
        }

        while (queue.Pending.Count > 0)
        {
            var headHop = queue.Pending.Peek().Hop;
            var resolvable = new List<(ChatMember Member, ChatModelOption Choice, int Hop)>();
            while (queue.Pending.Count > 0 && queue.Pending.Peek().Hop == headHop)
            {
                var (memberId, hop) = queue.Pending.Dequeue();
                var member = conversation.Members!.FirstOrDefault(m => m.Id == memberId);
                if (member is null) continue;
                if (ResolveGroupMemberModel(member) is { } choice)
                {
                    resolvable.Add((member, choice, hop));
                    continue;
                }
                var notice = string.Format(CultureInfo.CurrentCulture,
                    HubStrings.Get("ChatGroupMemberUnavailable"), member.DisplayName);
                Sessions.Registry.TryUpdate(conversationId, opened => opened.Append(ChatTurn.Notice(notice)));
                Changed?.Invoke();
            }
            if (resolvable.Count == 0) continue;
            if (headHop == 0 && resolvable.Count >= 2)
                queue.HadMultiTargetWave = true;

            var requireNetworkApproval = PreferencesProvider?.Invoke().RequireNetworkApproval == true;
            var isAcpByMember = resolvable.ToDictionary(x => x.Member.Id, x => x.Choice.Provider.IsAcp, StringComparer.Ordinal);
            if (GroupChatRules.CanRunParallelWave(
                    resolvable.Select(x => x.Member).ToArray(),
                    conversation.Mode,
                    m => isAcpByMember.GetValueOrDefault(m.Id),
                    requireNetworkApproval)
                && StartParallelGroupRun(conversationId, resolvable, headHop, unansweredReason))
            {
                return;
            }

            // Re-queue remaining siblings ahead of later-hop entries so serial execution stays ordered.
            if (resolvable.Count > 1)
            {
                var tail = queue.Pending.ToArray();
                queue.Pending.Clear();
                for (var i = 1; i < resolvable.Count; i++)
                    queue.Pending.Enqueue((resolvable[i].Member.Id, resolvable[i].Hop));
                foreach (var entry in tail)
                    queue.Pending.Enqueue(entry);
            }
            StartRun(conversationId, unansweredReason: unansweredReason, memberId: resolvable[0].Member.Id, groupHop: headHop);
            return;
        }
        var canFinalizePlan = queue.CanFinalizePlan && !queue.HadMultiTargetWave;
        _groupQueues.Remove(conversationId);
        if (canFinalizePlan
            && !HasPendingSpawnedChildren(conversationId)
            && !HasUnansweredQueuedWake(conversationId)
            && MarkCompletedPlanPending(conversationId))
        {
            Changed?.Invoke();
            AttentionRequired?.Invoke(conversationId, ChatAttentionKind.PlanApproval);
        }
    }

    private bool StartParallelGroupRun(string conversationId,
        IReadOnlyList<(ChatMember Member, ChatModelOption Choice, int Hop)> targets,
        int groupHop, string? unansweredReason)
    {
        if (_disposed || IsRunning(conversationId) || targets.Count < 2) return false;
        var candidate = Sessions.Registry.Peek(conversationId) ?? Sessions.Registry.Load(conversationId);
        if (candidate is null || candidate.Archived || !candidate.IsGroup) return false;
        if (_compressingConversations.Contains(conversationId) || _handoffCancellations.ContainsKey(conversationId))
            return false;
        if (!HasRunSlot(candidate)) return false;

        _wakeQueue.Remove(conversationId);
        PrepareConversationForRun(conversationId, unansweredReason, repairToolOrder: true);

        var frozenTargets = targets
            .Select(t => (Member: FreezeMember(t.Member), t.Choice, t.Hop))
            .ToArray();
        var parentRun = new ConversationRun(conversationId, IdleTimeout, FirstFrameTimeout)
        {
            GroupHop = groupHop,
        };
        var children = frozenTargets
            .Select(t => new ConversationRun(conversationId, IdleTimeout, FirstFrameTimeout)
            {
                MemberId = t.Member.Id,
                MemberName = t.Member.DisplayName,
                GroupHop = t.Hop,
            })
            .ToArray();
        parentRun.AttachParallelChildren(children);
        _runs[conversationId] = parentRun;
        _ = RunParallelGroupWaveAsync(parentRun, frozenTargets, children);
        RunsChanged?.Invoke(conversationId);
        return true;
    }

    private static ChatMember FreezeMember(ChatMember member) => new()
    {
        Id = member.Id,
        DisplayName = member.DisplayName,
        ProviderId = member.ProviderId,
        ModelName = member.ModelName,
        Access = ChatMemberAccess.Normalize(member.Access),
        ReasoningEffort = member.ReasoningEffort,
        RolePrompt = member.RolePrompt,
    };

    private async Task RunParallelGroupWaveAsync(
        ConversationRun parentRun,
        IReadOnlyList<(ChatMember Member, ChatModelOption Choice, int Hop)> targets,
        IReadOnlyList<ConversationRun> children)
    {
        var conversationId = parentRun.ConversationId;
        var completedReplies = new ConcurrentQueue<(ChatMember Member, string Reply)>();
        var anyCompleted = false;
        var waveResult = RunResult.Failed;
        var providerGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        using var globalGate = new SemaphoreSlim(Math.Min(GroupChatRules.MaxParallelMembers, targets.Count));
        try
        {
            await CompactTiersAsync(parentRun, "Auto compaction", forced: false).ConfigureAwait(false);
            if (!parentRun.StopRequested)
            {
                var snapshotHistory = await ReadOnUiAsync(() =>
                {
                    var conv = Sessions.Registry.Peek(conversationId);
                    if (conv is null) return (IReadOnlyList<ChatTurn>)[];
                    return MaterializePlans(conv.Messages.Skip(SummaryMessageCount(conv))
                        .Where(turn => turn.Role != ChatRoles.Notice));
                }).ConfigureAwait(false);

                var tasks = new Task<bool>[targets.Count];
                for (var i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    var child = children[i];
                    var providerGate = providerGates.GetOrAdd(
                        target.Choice.Provider.Id,
                        _ => new SemaphoreSlim(GroupChatRules.MaxParallelPerProvider));
                    tasks[i] = RunParallelMemberAsync(
                        parentRun, child, target.Member, target.Choice,
                        snapshotHistory, globalGate, providerGate, completedReplies);
                }
                var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);
                anyCompleted = outcomes.Any(ok => ok);
            }

            waveResult = parentRun.StopRequested
                ? RunResult.Cancelled
                : anyCompleted ? RunResult.Completed : RunResult.Failed;

            if (waveResult == RunResult.Completed)
            {
                await ApplyOnUiAsync(() =>
                {
                    if (parentRun.StopRequested) return;
                    if (Sessions.Registry.Peek(conversationId) is not { IsGroup: true, Archived: false, GroupAutoRelay: true } groupConv)
                        return;
                    if (!_groupQueues.TryGetValue(conversationId, out var q)) return;
                    var pendingIds = q.Pending.Select(entry => entry.MemberId).ToHashSet(StringComparer.Ordinal);
                    while (completedReplies.TryDequeue(out var entry))
                    {
                        if (groupConv.Members!.FirstOrDefault(m => m.Id == entry.Member.Id) is not { } speaker)
                            continue;
                        foreach (var next in GroupChatRules.ResolveRelayTargets(
                                     entry.Reply, speaker, groupConv.Members!, q.MemberWakes, parentRun.GroupHop,
                                     pendingMemberIds: pendingIds))
                        {
                            q.Pending.Enqueue((next.Id, parentRun.GroupHop + 1));
                            pendingIds.Add(next.Id);
                        }
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            waveResult = parentRun.StopRequested
                ? RunResult.Cancelled
                : anyCompleted ? RunResult.Completed : RunResult.Failed;
        }
        catch (Exception ex)
        {
            Audit(conversationId, $"Parallel group wave failed: {ex.GetType().Name}: {ex.Message}");
            waveResult = parentRun.StopRequested
                ? RunResult.Cancelled
                : anyCompleted ? RunResult.Completed : RunResult.Failed;
        }
        finally
        {
            foreach (var gate in providerGates.Values) gate.Dispose();
            if (parentRun.StopRequested) waveResult = RunResult.Cancelled;
            CompleteRun(parentRun, waveResult, receivedText: anyCompleted,
                noticeKey: parentRun.StopRequested ? "ChatCancelled" : null, danger: false, detail: null);
        }
    }

    private async Task<bool> RunParallelMemberAsync(
        ConversationRun parentRun,
        ConversationRun childRun,
        ChatMember member,
        ChatModelOption choice,
        IReadOnlyList<ChatTurn> snapshotHistory,
        SemaphoreSlim globalGate,
        SemaphoreSlim providerGate,
        ConcurrentQueue<(ChatMember Member, string Reply)> completedReplies)
    {
        var conversationId = parentRun.ConversationId;
        var memberResult = RunResult.Cancelled;
        string? noticeKey = null;
        string? failureDetail = null;
        var bufferedToolTurns = new List<ChatTurn>();
        var toolLock = new object();
        var context = new ParallelMemberContext(
            member, snapshotHistory, new ParallelStreamSink(parentRun, bufferedToolTurns, toolLock));
        var acquiredGlobal = false;
        var acquiredProvider = false;

        try
        {
            // Wait using StopToken only so queued members never hit _firstFrameTimeout before starting.
            await globalGate.WaitAsync(childRun.StopToken).ConfigureAwait(false);
            acquiredGlobal = true;
            await providerGate.WaitAsync(childRun.StopToken).ConfigureAwait(false);
            acquiredProvider = true;
            if (!parentRun.StopRequested && !childRun.StopRequested)
            {
                var outcome = await StreamSegmentAsync(childRun, mayRecover: true, parallel: context)
                    .ConfigureAwait(false);
                memberResult = outcome.Result == RunResult.ModelChanged ? RunResult.Cancelled : outcome.Result;
                noticeKey = outcome.NoticeKey;
                failureDetail = outcome.Detail;
            }
        }
        catch (OperationCanceledException)
        {
            memberResult = parentRun.StopRequested || childRun.StopRequested
                ? RunResult.Cancelled
                : RunResult.TimedOut;
            noticeKey = memberResult == RunResult.TimedOut ? "ChatTimedOut" : null;
        }
        catch (Exception ex)
        {
            memberResult = RunResult.Failed;
            noticeKey = "ChatFailed";
            failureDetail = ex.Message;
            Audit(conversationId,
                $"Parallel group member @{member.DisplayName} failed on {choice.ModelName}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (acquiredProvider) providerGate.Release();
            if (acquiredGlobal) globalGate.Release();
        }

        childRun.Finish(memberResult);
        var reply = childRun.LiveText;
        var thought = childRun.LiveReasoning;
        var thoughtFor = childRun.ReasoningElapsed;
        var hasContent = reply.Length > 0 || thought.Length > 0 || childRun.LiveClaudeThinking is { Count: > 0 };
        var succeeded = memberResult == RunResult.Completed && reply.Length > 0;
        var replyText = reply;

        try
        {
            await ApplyOnUiAsync(() =>
            {
                Sessions.Registry.TryUpdate(conversationId, opened =>
                {
                    // Persist completed tool pairs independently of whether final prose arrived.
                    lock (toolLock)
                        AppendPairedToolTurns(opened, bufferedToolTurns);

                    if (hasContent)
                    {
                        var assistantTurn = new ChatTurn(ChatRoles.Assistant, reply, DateTimeOffset.Now)
                        {
                            SpeakerMemberId = member.Id,
                            SpeakerName = member.DisplayName,
                            Reasoning = thought.Length > 0 ? thought : null,
                            ClaudeThinking = childRun.LiveClaudeThinking,
                            ClaudeContent = childRun.LiveClaudeContent,
                            ReasoningElapsed = thought.Length > 0 ? thoughtFor : null,
                            WebSearch = childRun.StoredSearches(),
                            RunElapsed = memberResult == RunResult.Completed ? childRun.Elapsed : null,
                            RunModel = memberResult == RunResult.Completed ? childRun.RequestSelection.Model : null,
                            RunReasoningEffort = memberResult == RunResult.Completed ? childRun.RequestSelection.Effort : null,
                        };
                        if (memberResult == RunResult.Completed)
                            assistantTurn = ApplyCompletedReplyMetadata(assistantTurn, opened.WorkspaceRoot, out replyText);
                        opened.Append(assistantTurn);
                        CommitRunCosts(opened, childRun, opened.Messages.Count - 1, allowTailFallback: false);
                    }
                    else
                    {
                        var stamped = -1;
                        if (!parentRun.StopRequested && !childRun.StopRequested
                            && memberResult is not (RunResult.Completed or RunResult.Cancelled))
                        {
                            var reason = FormatParallelFailure(noticeKey, failureDetail);
                            var notice = string.Format(CultureInfo.CurrentCulture,
                                HubStrings.Get("ChatGroupMemberFailedFormat"), member.DisplayName, reason);
                            opened.Append(ChatTurn.Notice(notice));
                            stamped = opened.Messages.Count - 1;
                        }
                        CommitRunCosts(opened, childRun, stamped, allowTailFallback: false);
                    }
                });
                Changed?.Invoke();
            }).ConfigureAwait(false);

            SchedulePaint(parentRun);
            if (succeeded) completedReplies.Enqueue((member, replyText));
            return succeeded;
        }
        catch (Exception ex)
        {
            Audit(conversationId,
                $"Parallel group member @{member.DisplayName} finalization failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static string FormatParallelFailure(string? noticeKey, string? detail)
    {
        var baseText = noticeKey is { Length: > 0 } ? HubStrings.Get(noticeKey) : "";
        if (string.IsNullOrWhiteSpace(detail))
            return baseText.Length > 0 ? baseText : HubStrings.Get("ChatNoResponse");
        if (baseText.Length == 0 || detail.StartsWith(baseText, StringComparison.Ordinal))
            return detail;
        return detail.StartsWith(" (", StringComparison.Ordinal)
            ? baseText + detail
            : $"{baseText}: {detail}";
    }

    private static void AppendPairedToolTurns(Conversation opened, IReadOnlyList<ChatTurn> bufferedToolTurns)
    {
        if (bufferedToolTurns.Count == 0) return;
        var resultsByCallId = new Dictionary<string, Queue<ChatTurn>>(StringComparer.Ordinal);
        foreach (var toolTurn in bufferedToolTurns)
        {
            if (toolTurn.Role != ChatRoles.Tool || toolTurn.ToolCallId is not { Length: > 0 } resultId) continue;
            if (!resultsByCallId.TryGetValue(resultId, out var queue))
                resultsByCallId[resultId] = queue = new Queue<ChatTurn>();
            queue.Enqueue(toolTurn);
        }

        // Pair each member's tool calls with its own results before writing so identical call IDs across
        // concurrent providers never attach a result to another member's earlier call.
        foreach (var toolTurn in bufferedToolTurns)
        {
            if (toolTurn.Role == ChatRoles.Tool) continue;
            if (toolTurn.ToolCallId is not { Length: > 0 } callId)
            {
                opened.Append(toolTurn);
                continue;
            }
            if (resultsByCallId.TryGetValue(callId, out var queue) && queue.TryDequeue(out var result))
            {
                opened.Append(toolTurn);
                opened.Append(result);
            }
        }
    }
}
