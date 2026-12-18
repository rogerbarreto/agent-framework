// Copyright (c) Microsoft. All rights reserved.

using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Microsoft.Agents.AI.OpenAI.Live.UnitTests;

public sealed class LiveAgentDelegationBridgeTests
{
    [Fact]
    public void TranscriptAccumulatorOrdersOverlappingFragmentsByStartTimestampAndDrainsCleanly()
    {
        // Arrange
        LiveTranscriptAccumulator accumulator = new();
        accumulator.AppendUserDelta("Check my ", startMs: 100, endMs: 400);
        accumulator.AppendAssistantDelta("Sure, ", startMs: 450, endMs: 600);
        accumulator.AppendUserDelta("order 42.", startMs: 400, endMs: 550);

        // Act
        IReadOnlyList<ChatMessage> firstBatch = accumulator.DrainPendingMessages();
        IReadOnlyList<ChatMessage> secondBatch = accumulator.DrainPendingMessages();

        // Assert
        Assert.Equal(2, firstBatch.Count);
        Assert.Equal(ChatRole.User, firstBatch[0].Role);
        Assert.Equal("Check my order 42.", firstBatch[0].Text);
        Assert.Equal(ChatRole.Assistant, firstBatch[1].Role);
        Assert.Equal("Sure,", firstBatch[1].Text);
        Assert.Empty(secondBatch);
    }

    [Fact]
    public async Task BridgeDelegatesToAIAgentEmitsThinkingAndCommentaryReusesSessionAndDeduplicatesReplaysAsync()
    {
        // Arrange
        FakeWebSocket fakeSocket = new();
        LiveClient client = new(
            new ApiKeyCredential("sk-test"),
            new LiveClientOptions
            {
                WebSocketConnector = LiveClientTests.CreateConnector(fakeSocket),
            });
        await using LiveSessionConnection connection = await client.AttachSidebandAsync("live_session_1");

        FakeDelegationAgent agent = new();
        LiveAgentDelegationBridge bridge = new(connection, agent);

        fakeSocket.EnqueueIncomingJson("""{"type":"session.started","event_id":"evt_1","session":{"id":"live_session_1","model":"gpt-live-1.2"}}""");
        fakeSocket.EnqueueIncomingJson("""{"type":"session.input_transcript.delta","event_id":"evt_2","delta":"What is the status of order 42?","start_ms":100,"end_ms":900}""");
        fakeSocket.EnqueueIncomingJson("""{"type":"session.delegation.created","event_id":"evt_del_1","offset_ms":950,"delegation":{"id":"del_1","target":"client"}}""");
        // Simulate a sideband replay of the exact same delegation event_id; it must be deduplicated.
        fakeSocket.EnqueueIncomingJson("""{"type":"session.delegation.created","event_id":"evt_del_1","offset_ms":950,"delegation":{"id":"del_1","target":"client"}}""");

        // Second turn in the same Live call should reuse the same AgentSession.
        fakeSocket.EnqueueIncomingJson("""{"type":"session.input_transcript.delta","event_id":"evt_3","delta":"And when will it arrive?","start_ms":2000,"end_ms":2600}""");
        fakeSocket.EnqueueIncomingJson("""{"type":"session.delegation.created","event_id":"evt_del_2","offset_ms":2700,"delegation":{"id":"del_2","target":"client"}}""");

        // Act
        Task runTask = bridge.RunAsync();
        await agent.WaitForRunCountAsync(2, TimeSpan.FromSeconds(5));
        fakeSocket.EnqueueIncomingJson("""{"type":"session.closed","event_id":"evt_close","reason":"client_closed"}""");
        await runTask;

        // Assert
        Assert.Equal("live_session_1", bridge.LiveSessionId);
        Assert.Equal(1, agent.SessionsCreated);
        Assert.Equal(2, agent.Invocations.Count);
        Assert.Same(agent.Invocations[0].Session, agent.Invocations[1].Session);
        Assert.Equal("What is the status of order 42?", agent.Invocations[0].InputText);
        Assert.Equal("And when will it arrive?", agent.Invocations[1].InputText);

        List<(string Type, string? DelegationId, string? Content)> sent = fakeSocket.SentMessages.ConvertAll(json =>
        {
            using JsonDocument d = JsonDocument.Parse(json);
            return (
                d.RootElement.GetProperty("type").GetString()!,
                d.RootElement.TryGetProperty("delegation_id", out JsonElement del) ? del.GetString() : null,
                d.RootElement.TryGetProperty("content", out JsonElement c) ? c.GetString() : null);
        });

        Assert.Contains(sent, e => e.Type == "session.thinking.append" && e.DelegationId == "del_1" && e.Content!.Contains("lookup_order", StringComparison.Ordinal));
        Assert.Contains(sent, e => e.Type == "session.commentary.append" && e.DelegationId == "del_1" && e.Content == "Order 42 is shipped.");
        Assert.Contains(sent, e => e.Type == "session.commentary.append" && e.DelegationId == "del_2" && e.Content == "Order 42 is shipped.");
    }

    private sealed class FakeAgentSession : AgentSession;

    private sealed class FakeDelegationAgent : AIAgent
    {
        private readonly TaskCompletionSource _twoRunsCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sessionsCreated;
        private int _runCount;

        public int SessionsCreated => Volatile.Read(ref this._sessionsCreated);

        public List<(string InputText, AgentSession? Session)> Invocations { get; } = [];

        public Task WaitForRunCountAsync(int target, TimeSpan timeout)
            => target <= Volatile.Read(ref this._runCount)
                ? Task.CompletedTask
                : this._twoRunsCompleted.Task.WaitAsync(timeout);

        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this._sessionsCreated);
            return new ValueTask<AgentSession>(new FakeAgentSession());
        }

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(AgentSession session, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default)
            => new(JsonSerializer.SerializeToElement(new { }));

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default)
            => new(new FakeAgentSession());

        protected override Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages, AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentResponse(new ChatMessage(ChatRole.Assistant, "Order 42 is shipped.")));

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            string combined = string.Join(" ", messages.Select(m => m.Text));
            lock (this.Invocations)
            {
                this.Invocations.Add((combined, session));
            }

            yield return new AgentResponseUpdate(
                ChatRole.Assistant,
                [new FunctionCallContent("call_1", "lookup_order", new Dictionary<string, object?> { ["orderId"] = "42" })]);

            await Task.Yield();

            yield return new AgentResponseUpdate(ChatRole.Assistant, "Order 42 ");
            yield return new AgentResponseUpdate(ChatRole.Assistant, "is shipped.");

            if (Interlocked.Increment(ref this._runCount) >= 2)
            {
                this._twoRunsCompleted.TrySetResult();
            }
        }
    }
}
