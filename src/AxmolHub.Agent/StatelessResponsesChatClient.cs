using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AxmolHub.Agent;

/// <summary>
/// Keeps the tool loop stateless before it chooses what to replay. Removing a response id only from the
/// serialized request is too late: the invoking client has already reduced the history to the latest result.
/// </summary>
internal sealed class StatelessResponsesChatClient(IChatClient inner, bool stripReplayState) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        RejectChain(options);
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        response.ConversationId = null;
        if (stripReplayState)
            foreach (var message in response.Messages) StripEncryptedReasoning(message.Contents);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RejectChain(options);
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            update.ConversationId = null;
            if (stripReplayState) StripEncryptedReasoning(update.Contents);
            yield return update;
        }
    }

    // StatelessResponsesPolicy discards relay ciphertext but forwards readable summaries. Do not
    // accumulate and charge for the discarded payload in the invoking client's live history.
    private static void StripEncryptedReasoning(IList<AIContent> contents)
    {
        foreach (var content in contents)
            if (content is TextReasoningContent thought) thought.ProtectedData = null;
    }

    private static void RejectChain(ChatOptions? options)
    {
        if (!string.IsNullOrEmpty(options?.ConversationId))
            throw new InvalidOperationException("This Responses endpoint requires complete history, not a conversation ID.");
    }
}
