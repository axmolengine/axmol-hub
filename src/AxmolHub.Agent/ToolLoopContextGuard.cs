using System.Text.Json;
using AxmolHub.Core;
using Microsoft.Extensions.AI;

namespace AxmolHub.Agent;

/// <summary>
/// Keeps the tool loop inside the model's window.
///
/// <see cref="ContextTrimmer"/> runs once per request, before the first iteration; a loop that reads six files
/// grows the message list afterwards and nothing else is watching. Elision rewrites the *text* of older tool
/// results and drops the bytes of older pictures, but never removes a message, which is the whole point: a
/// provider rejects an assistant message whose call has no result, so shrinking the window by dropping messages
/// would trade a slow request for a failed one. Replay the same reductions until a new batch is needed.
/// </summary>
public sealed class ToolLoopContextGuard(IChatClient innerClient, int budgetTokens, int schemaTokens = 0)
    : DelegatingChatClient(innerClient)
{
    /// <summary>Lets a run owner compact and resume at a complete tool boundary instead of repeatedly rewriting
    /// the cached prefix. Standalone callers retain the existing elision fallback unless they opt in.</summary>
    public bool YieldForCompaction { get; init; }
    public Func<Task<bool>>? CanYieldForCompaction { get; init; }
    public Func<Task>? ValidateSelection { get; init; }
    private int _requests;

    // Rebuild carriers at every live boundary, not only when a saved conversation is replayed.
    public Func<string, ChatMessage?>? ToolFrame { get; init; }

    /// <summary>The newest results are the ones the model is reasoning about right now.</summary>
    public const int KeepRecentResults = 4;

    /// <summary>Below this a result is left alone: replacing 200 characters with a 90-character placeholder
    /// buys nothing and loses the answer.</summary>
    private const int SmallestWorthEliding = 512;

    /// <summary>Older placeholders may still appear in replayed tool histories.</summary>
    public const string ElidedResultPrefix = "[elided:";

    /// <summary>
    /// Asked once before every request the loop makes, whether the user has added something to the conversation.
    ///
    /// <para>This is where a steer lands. The guard sits inside the invoking client, so it is reached once per
    /// iteration with the message list as the loop has grown it — which is also the first moment a new
    /// instruction can be handed over without throwing away an answer in progress, and the only such moment: the
    /// list at this point ends in the tool results the model is waiting on, so a user message after them is a
    /// shape the bridge accepts. Cancelling the stream to get the point across sooner costs the reasoning behind
    /// an answer nobody asked to lose.</para>
    /// </summary>
    public Func<Task<ChatMessage?>>? PendingInterjection { get; init; }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var list = await WithInterjectionAsync(messages).ConfigureAwait(false);
        return await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var list = await WithInterjectionAsync(messages).ConfigureAwait(false);
        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken)
                           .ConfigureAwait(false))
            yield return update;
    }

    /// <summary>The list that goes out: whatever the user added, then the older results shrunk to fit. In that
    /// order, because the budget has to be spent with the new instruction already counted against it.</summary>
    private async Task<List<ChatMessage>> WithInterjectionAsync(IEnumerable<ChatMessage> messages)
    {
        if (ValidateSelection is { } validate) await validate().ConfigureAwait(false);
        var list = messages.ToList();
        var atToolBoundary = AtToolBoundary(list);
        if (ToolFrame is { } frameFor)
        {
            var carried = list.Where(message => message.AdditionalProperties?.ContainsKey(ToolSpinGuard.CapturedFrameKey) == true)
                .Select(message => message.AdditionalProperties![ToolSpinGuard.CapturedFrameKey] as string)
                .ToHashSet(StringComparer.Ordinal);
            for (var index = list.Count - 1; index >= 0; index--)
            {
                var frames = list[index].Contents.OfType<FunctionResultContent>()
                    .Where(result => !carried.Contains(result.CallId))
                    .Select(result => _elisions.Frame(result.CallId) ?? frameFor(result.CallId)).OfType<ChatMessage>().ToList();
                list.InsertRange(index + 1, frames);
            }
        }
        if (PendingInterjection is { } ask && atToolBoundary)
        {
            // FunctionInvokingChatClient owns this mutable history and appends later responses to it.
            // A steer must enter that history before the next response, not only this request's copy.
            // Validate before consuming the callback: an unsupported caller must not silently lose a message.
            if (messages is not IList<ChatMessage> { IsReadOnly: false } history)
                throw new InvalidOperationException("Mid-run messages require mutable tool-loop history.");
            if (await ask().ConfigureAwait(false) is { } interjection)
            {
                history.Add(interjection);
                list.Add(interjection);
            }
        }
        // Never yield the first request: an owner whose compaction cannot shrink the prompt must still have
        // a finite fallback. Later boundaries contain every result in the preceding batch, so no tool repeats.
        // The owner measures retained history, including anything already trimmed from this list.
        var schema = Math.Max(0, schemaTokens);
        if (YieldForCompaction && _requests > 0 && atToolBoundary
            && (CanYieldForCompaction is { } decide ? await decide().ConfigureAwait(false)
                : ContextCompaction.ShouldCompact(EstimateTokens(list) + schema, budgetTokens + schema)))
            throw new ToolLoopContextBoundaryException();
        _requests++;
        LastEstimatedInputTokens = _elisions.Apply(list, budgetTokens) + schema;
        return list;
    }

    // Only the outgoing copy is shortened. The spin guard sees the original history.
    private readonly Elisions _elisions = new();
    public IReadOnlySet<string> ElidedCallIds => _elisions.CallIds;

    /// <summary>Whether this list ends where a person may legitimately be answered: on the results of the calls
    /// the model asked for. Anything else — the first request of a turn, or a list still open on a call with no
    /// result — is a place where adding a user message either stacks two of them or splits a call from its
    /// answer, and both are shapes a bridge that wants alternating roles refuses.</summary>
    private static bool AtToolBoundary(List<ChatMessage> list)
        => list.Count > 0 && list[^1].Contents.Any(content => content is FunctionResultContent);

    /// <summary>
    /// What the request that went out last cost in Hub's own currency — messages plus the declared tool schemas.
    /// It exists so a reported token count can be paired with the estimate of the exact request that produced it.
    /// What makes "last" mean "this one" is that the loop sends one request at a time —
    /// <c>AllowConcurrentInvocation = false</c> on the invoking client, and the batch starter runs <i>tools</i>
    /// side by side without ever putting a second list in flight.
    /// </summary>
    public int LastEstimatedInputTokens { get; private set; }

    public static List<ChatMessage> Elide(IEnumerable<ChatMessage> messages, int budgetTokens)
    {
        var list = messages.ToList();
        new Elisions().Apply(list, budgetTokens);
        return list;
    }

    // The invoker keeps the original messages. Only frame carriers are rebuilt each round;
    // key those by call ID so we can reuse the reduced copy without reloading the image.
    private sealed class Elisions
    {
        private readonly Dictionary<object, ChatMessage> _copies = [];
        public HashSet<string> CallIds { get; } = new(StringComparer.Ordinal);
        public ChatMessage? Frame(string callId) => _copies.GetValueOrDefault(callId);

        private static object Key(ChatMessage message)
            => message.AdditionalProperties?.TryGetValue(ToolSpinGuard.CapturedFrameKey, out var id) == true
                && id is string callId ? callId : message;

        public int Apply(List<ChatMessage> list, int budget)
        {
            var candidates = new List<int>();
            for (var i = 0; i < list.Count; i++)
            {
                var message = list[i];
                if (_copies.TryGetValue(Key(message), out var copy)) list[i] = copy;
                else if (message.Contents.Any(part => part is FunctionResultContent or DataContent)) candidates.Add(i);
            }

            var used = EstimateTokens(list);
            if (used <= budget) return used;
            var target = ContextCompaction.TargetTokens(budget);
            var cap = Math.Clamp(budget / 128, 48, 512);
            for (var i = 0; i < candidates.Count - KeepRecentResults && used > target; i++)
            {
                var index = candidates[i];
                var original = list[index];
                ChatMessage? copy = null;
                for (var j = 0; j < original.Contents.Count; j++)
                {
                    var part = original.Contents[j];
                    var reduced = Reduce(part, cap);
                    if (ReferenceEquals(part, reduced)) continue;
                    if (copy is null)
                    {
                        copy = original.Clone();
                        copy.Contents = [.. original.Contents];
                    }
                    copy.Contents[j] = reduced;
                }
                if (copy is null) continue;
                list[index] = _copies[Key(original)] = copy;
                used -= EstimateTokens([original]) - EstimateTokens([copy]);
            }
            return used;
        }

        private AIContent Reduce(AIContent part, int cap)
        {
            if (part is DataContent picture)
                return new TextContent($"[elided: the {picture.MediaType ?? "binary"} attachment is no longer in this "
                    + "request — ask the user to attach it again, or capture it again, if you still need it]");
            if (part is not FunctionResultContent result || TextOf(result) is not { Length: > SmallestWorthEliding } text)
                return part;
            var shortened = ToolResultCap.ApplyTokenBudget(text, cap, "elided");
            if (shortened == text) return part;
            CallIds.Add(result.CallId);
            return new FunctionResultContent(result.CallId, shortened) { Exception = result.Exception };
        }
    }

    private static string? TextOf(FunctionResultContent result) => result.Result switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        null => null,
        _ => result.Result.ToString(),
    };

    /// <summary>
    /// Prices the outgoing list in the same currency as <see cref="ContextTrimmer"/>. Core cannot see
    /// <see cref="ChatMessage"/>, so the walk over content types has to live here — but the <i>weighting</i> does
    /// not, and that is the point: this used to be a second char/3 policy, which meant the two estimators could
    /// and did disagree about the same bytes. One message pays its framing once, however many content parts it
    /// carries, and a picture is priced in tokens rather than converted to imaginary characters so it survives a
    /// division.
    /// </summary>
    internal static int EstimateTokens(IReadOnlyList<ChatMessage> messages)
    {
        var tokens = 0;
        foreach (var message in messages)
        {
            var units = 0L;
            foreach (var content in message.Contents)
                units += content switch
                {
                    // TextReasoningContent is a sibling of TextContent, not a subclass — Microsoft.Extensions.AI
                    // states so in its own docs — so it needs its own arm. Before it had one, a 30k-character
                    // chain of thought was free inside the loop that grows it: the guard would decide it had
                    // room while the request was already past the window.
                    TextReasoningContent thought => TokenWeighing.Units(thought.Text)
                        + TokenWeighing.Units(thought.ProtectedData),
                    TextContent text => TokenWeighing.Units(text.Text),
                    FunctionResultContent result => TokenWeighing.Units(TextOf(result)),
                    FunctionCallContent call => call.Arguments is null
                        ? 0L
                        : TokenWeighing.Units(JsonSerializer.Serialize(call.Arguments)),
                    // A picture contributes no characters to a character count, and left unpriced it would bill
                    // an 8 MiB screenshot as free and let the loop grow the request past the window on exactly the
                    // turn where ContextTrimmer had already charged for it.
                    DataContent => (long)ContextTrimmer.ImageTokenCost * ContextTrimmer.CharactersPerToken,
                    _ => 0L,
                };
            tokens += ContextTrimmer.ToTokens(units) + ContextTrimmer.MessageOverheadTokens;
        }

        return tokens;
    }
}

/// <summary>A completed tool batch needs compaction before the next model request. No request was sent.</summary>
public sealed class ToolLoopContextBoundaryException() : Exception("Tool-loop context reached the compaction boundary.");
