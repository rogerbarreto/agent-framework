// Copyright (c) Microsoft. All rights reserved.

using System.ClientModel.Primitives;
using Azure.Core;
using Azure.Identity;

namespace Microsoft.Agents.AI.OpenAI.Live.UnitTests;

/// <summary>
/// Opt-in live integration tests against a real Microsoft Foundry GPT-Live deployment
/// (such as <c>gpt-live-1.2</c>).
/// Set <c>OPENAI_LIVE_ENDPOINT</c> and <c>OPENAI_LIVE_DEPLOYMENT</c> to run.
/// </summary>
public sealed class FoundryLiveIntegrationTests
{
    [Fact]
    public async Task PrimaryWebSocketHandshakeContextAppendAndGracefulCloseSucceedsAgainstFoundryAsync()
    {
        string? endpoint = Environment.GetEnvironmentVariable("OPENAI_LIVE_ENDPOINT");
        string? deployment = Environment.GetEnvironmentVariable("OPENAI_LIVE_DEPLOYMENT");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(deployment))
        {
            return;
        }

        // Arrange: authenticate via Microsoft Entra ID against Cognitive Services scope.
        LiveClient client = new(
            new EntraTokenAuthPolicy(new DefaultAzureCredential(), "https://cognitiveservices.azure.com/.default"),
            new LiveClientOptions
            {
                Endpoint = new Uri(endpoint),
            });

        using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(30));

        // Act
        await using LiveSessionConnection connection = await client.ConnectAsync(timeoutCts.Token);

        await connection.StartSessionAsync(
            new LiveSessionConfig(deployment)
            {
                Instructions = "You are a concise voice test assistant. Respond briefly when prompted.",
                Audio = new LiveAudioConfig
                {
                    Format = new LiveAudioFormat("audio/pcm", 24000),
                    Output = new LiveAudioOutputConfig("marin"),
                },
                Delegation = LiveDelegationConfig.Client(),
                Input =
                [
                    new LiveInitialMessage("developer", "Greet the caller briefly in English saying hello, then pause."),
                ],
            },
            eventId: "test_start",
            cancellationToken: timeoutCts.Token);

        LiveSessionStartedEvent? started = null;
        LiveContextAppendedEvent? thinkingAck = null;
        LiveSessionClosedEvent? closed = null;
        List<LiveErrorEvent> errors = [];
        int outputAudioFrames = 0;

        // Send a short silent 24 kHz PCM16 chunk after startup so the session timeline advances.
        byte[] silence200Ms = new byte[24000 * 2 / 5];

        await foreach (LiveServerEvent evt in connection.ReceiveEventsAsync(timeoutCts.Token))
        {
            switch (evt)
            {
                case LiveSessionStartedEvent s:
                    started = s;
                    await connection.AppendInputAudioAsync(silence200Ms, "test_silence_1", timeoutCts.Token);
                    await connection.AppendThinkingAsync("Live integration smoke test verified.", delegationId: null, eventId: "test_think_1", cancellationToken: timeoutCts.Token);
                    break;

                case LiveContextAppendedEvent ack when string.Equals(ack.ClientEventId, "test_think_1", StringComparison.Ordinal):
                    thinkingAck = ack;
                    await connection.CloseSessionAsync("test_close", timeoutCts.Token);
                    break;

                case LiveOutputAudioDeltaEvent:
                    outputAudioFrames++;
                    break;

                case LiveErrorEvent err:
                    errors.Add(err);
                    await connection.CloseSessionAsync("test_close_after_err", timeoutCts.Token);
                    break;

                case LiveSessionClosedEvent c:
                    closed = c;
                    break;
            }

            if (closed is not null)
            {
                break;
            }
        }

        // Assert
        Assert.Empty(errors);
        Assert.NotNull(started);
        Assert.False(string.IsNullOrWhiteSpace(started!.SessionId));
        Assert.NotNull(thinkingAck);
        Assert.NotNull(closed);
        Assert.True(outputAudioFrames >= 0);
    }

    private sealed class EntraTokenAuthPolicy(TokenCredential credential, string scope) : AuthenticationPolicy
    {
        private readonly TokenRequestContext _context = new([scope]);

        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            AccessToken token = credential.GetToken(this._context, message.CancellationToken);
            message.Request.Headers.Set("Authorization", $"Bearer {token.Token}");
            ProcessNext(message, pipeline, currentIndex);
        }

        public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            AccessToken token = await credential.GetTokenAsync(this._context, message.CancellationToken).ConfigureAwait(false);
            message.Request.Headers.Set("Authorization", $"Bearer {token.Token}");
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        }
    }
}
