using System.Runtime.CompilerServices;
using System.Text.Json;
using Anthropic.Helpers;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace AxmolHub.Agent;

/// <summary>Leaves streaming and signed thinking aggregation to the official SDK. Unsigned reasoning from
/// another protocol is display history, not a Claude thinking block; it cannot acquire a fabricated signature.</summary>
internal sealed class AnthropicChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
        => InnerClient.GetResponseAsync(Replay(messages), options, cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var aggregator = new MessageContentAggregator();
        var trailing = new List<ChatResponseUpdate>();
        ChatResponseUpdate? current = null;
        async IAsyncEnumerable<RawMessageStreamEvent> Events()
        {
            await foreach (var update in InnerClient.GetStreamingResponseAsync(Replay(messages), options, cancellationToken))
            {
                current = update;
                if (update.RawRepresentation is RawMessageStreamEvent raw) yield return raw;
                else trailing.Add(update);
            }
        }
        await foreach (var raw in aggregator.CollectAsync(Events()))
        {
            var update = current!;
            if (raw.Value is RawMessageStopEvent)
                update.Contents.Add(new ClaudeResponseContent(aggregator.Message().Content
                    .Select(block => block.Json.Clone()).ToList()));
            // The SDK does not turn an error SSE frame into ErrorContent. The transport observer records
            // its provider code in the shared retry scope without changing the bytes.
            if (RequestRetryScope.Current.Value?.StreamFailure is { } failure) throw failure;
            yield return update;
        }
        foreach (var update in trailing) yield return update;
    }

    private static IEnumerable<ChatMessage> Replay(IEnumerable<ChatMessage> messages)
    {
        var result = ReasoningReplay.RejoinToolBatches(
            messages,
            part => part is not TextReasoningContent
                || part is TextReasoningContent { ProtectedData: { Length: > 0 } },
            dropReasoningOnMergedAssistant: true);
        foreach (var message in result.Where(message => message.Role == ChatRole.Assistant))
        {
            var blocks = message.Contents.OfType<ClaudeResponseContent>().LastOrDefault()?.Blocks;
            if (blocks is null && message.AdditionalProperties?.TryGetValue(ClaudeResponseContent.HistoryKey, out var stored) == true)
                blocks = stored as List<JsonElement>;
            if (blocks is { Count: > 0 })
                message.Contents = blocks.Select(block => (AIContent)new ClaudeWireContent
                {
                    RawRepresentation = JsonSerializer.Deserialize<ContentBlockParam>(block)
                        ?? throw new InvalidOperationException("Stored Messages block is invalid."),
                }).ToList();
        }
        return result;
    }
}
