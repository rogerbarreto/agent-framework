// Copyright (c) Microsoft. All rights reserved.

// WARNING: FOR DEMONSTRATION PURPOSES ONLY. DO NOT USE AS-IS IN PRODUCTION.
// Minimal adapter illustrating how to bridge OpenAI's preview SIWC Responses API constraints onto IChatClient.

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Agent_With_OpenAIResponses_SignInWithChatGPT;

/// <summary>
/// Thin <see cref="DelegatingChatClient"/> that adapts standard <see cref="IChatClient"/> calls to
/// OpenAI's Sign in with ChatGPT (SIWC) Responses API preview constraints:
/// <list type="bullet">
///   <item>SIWC requires <c>stream: true</c> on every HTTP request, so non-streaming <see cref="GetResponseAsync"/> drains <see cref="GetStreamingResponseAsync"/>.</item>
///   <item>SIWC rejects explicit <c>{ role: "system" }</c> input items, so system messages are rewritten to <c>developer</c>.</item>
///   <item>SIWC rejects <c>temperature</c>, <c>top_p</c>, <c>max_output_tokens</c>, <c>previous_response_id</c>, and <c>background</c>, so those options are cleared.</item>
/// </list>
/// Combine this with <c>AsIChatClientWithStoredOutputDisabled</c> so every request sends <c>store: false</c>.
/// </summary>
internal sealed class SiwcResponsesChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    private static readonly ChatRole DeveloperRole = new("developer");

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        // OpenAI's SIWC direct route rejects non-streaming HTTP requests (stream: false),
        // so aggregate the streaming response transparently to keep agent.RunAsync working.
        this.GetStreamingResponseAsync(messages, options, cancellationToken)
            .ToChatResponseAsync(cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var adaptedMessages = AdaptMessages(messages);
        var adaptedOptions = AdaptOptions(options);

        await foreach (var update in base.GetStreamingResponseAsync(adaptedMessages, adaptedOptions, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private static IEnumerable<ChatMessage> AdaptMessages(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                var rewritten = message.Clone();
                rewritten.Role = DeveloperRole;
                yield return rewritten;
            }
            else
            {
                yield return message;
            }
        }
    }

    private static ChatOptions? AdaptOptions(ChatOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        var clone = options.Clone();
        clone.Temperature = null;
        clone.TopP = null;
        clone.MaxOutputTokens = null;
        clone.ConversationId = null;
        clone.AllowBackgroundResponses = null;
        return clone;
    }
}
