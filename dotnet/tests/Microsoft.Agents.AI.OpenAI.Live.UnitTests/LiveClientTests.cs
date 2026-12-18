// Copyright (c) Microsoft. All rights reserved.

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OpenAI;

namespace Microsoft.Agents.AI.OpenAI.Live.UnitTests;

public sealed class LiveClientTests
{
    [Theory]
    [InlineData(null, "https://api.openai.com/v1/live/sessions", "wss://api.openai.com/v1/live/sessions")]
    [InlineData("https://api.openai.com", "https://api.openai.com/v1/live/sessions", "wss://api.openai.com/v1/live/sessions")]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/live/sessions", "wss://api.openai.com/v1/live/sessions")]
    [InlineData("https://my-foundry-resource.openai.azure.com", "https://my-foundry-resource.openai.azure.com/openai/v1/live/sessions", "wss://my-foundry-resource.openai.azure.com/openai/v1/live/sessions")]
    [InlineData("https://my-foundry-resource.openai.azure.com/openai/v1", "https://my-foundry-resource.openai.azure.com/openai/v1/live/sessions", "wss://my-foundry-resource.openai.azure.com/openai/v1/live/sessions")]
    [InlineData("wss://my-foundry-resource.openai.azure.com/openai/v1", "https://my-foundry-resource.openai.azure.com/openai/v1/live/sessions", "wss://my-foundry-resource.openai.azure.com/openai/v1/live/sessions")]
    public void EndpointNormalizationResolvesOpenAIAndFoundryUris(string? configuredEndpoint, string expectedHttp, string expectedWs)
    {
        // Arrange
        Uri? input = configuredEndpoint is null ? null : new Uri(configuredEndpoint);
        Uri normalized = LiveClientOptions.NormalizeHttpBaseEndpoint(input);

        // Act
        Uri httpUri = LiveClientOptions.BuildLiveSessionsHttpUri(normalized);
        Uri wsUri = LiveClientOptions.BuildLiveSessionsWebSocketUri(normalized);
        Uri sidebandUri = LiveClientOptions.BuildSidebandAttachWebSocketUri(normalized, "live_abc123");

        // Assert
        Assert.Equal(expectedHttp, httpUri.ToString());
        Assert.Equal(expectedWs, wsUri.ToString());
        Assert.Equal($"{expectedWs}/live_abc123/attach", sidebandUri.ToString());
    }

    [Fact]
    public async Task ConnectAsyncRunsAuthenticationPolicyAndPassesHeadersToWebSocketAsync()
    {
        // Arrange
        Uri? capturedUri = null;
        IReadOnlyDictionary<string, string>? capturedHeaders = null;
        FakeWebSocket fakeSocket = new();

        LiveClientOptions options = new()
        {
            Endpoint = new Uri("https://my-foundry-resource.openai.azure.com"),
            OrganizationId = "org-123",
            ProjectId = "proj-456",
            WebSocketConnector = CreateConnector(fakeSocket, (uri, headers) =>
            {
                capturedUri = uri;
                capturedHeaders = headers;
            }),
        };
        options.Headers["x-custom-test"] = "yes";

        LiveClient client = new(new StaticBearerAuthPolicy("entra-access-token"), options);

        // Act
        await using LiveSessionConnection connection = await client.ConnectAsync();

        // Assert
        Assert.NotNull(capturedUri);
        Assert.Equal("wss://my-foundry-resource.openai.azure.com/openai/v1/live/sessions", capturedUri!.ToString());
        Assert.NotNull(capturedHeaders);
        Assert.Equal("Bearer entra-access-token", capturedHeaders!["Authorization"]);
        Assert.Equal("org-123", capturedHeaders["OpenAI-Organization"]);
        Assert.Equal("proj-456", capturedHeaders["OpenAI-Project"]);
        Assert.Equal("yes", capturedHeaders["x-custom-test"]);
        Assert.False(connection.IsSideband);
    }

    [Fact]
    public async Task AttachSidebandAsyncUsesAttachPathAndMarksConnectionAsSidebandAsync()
    {
        // Arrange
        Uri? capturedUri = null;
        FakeWebSocket fakeSocket = new();
        LiveClientOptions options = new()
        {
            Endpoint = new Uri("https://my-foundry-resource.openai.azure.com/openai/v1"),
            WebSocketConnector = CreateConnector(fakeSocket, (uri, _) => capturedUri = uri),
        };

        LiveClient client = new(new ApiKeyCredential("test-api-key"), options);

        // Act
        await using LiveSessionConnection sideband = await client.AttachSidebandAsync("sess_999");

        // Assert
        Assert.Equal("wss://my-foundry-resource.openai.azure.com/openai/v1/live/sessions/sess_999/attach", capturedUri!.ToString());
        Assert.True(sideband.IsSideband);
    }

    [Fact]
    public async Task OpenAIClientExtensionAllowsHttpOnlyAndExplainsWebSocketCredentialRequirementAsync()
    {
        // Arrange
        OpenAIClient openAIClient = new(
            new ApiKeyCredential("sk-test"),
            new OpenAIClientOptions { Endpoint = new Uri("https://my-foundry-resource.openai.azure.com/openai/v1") });

        // Act
        LiveClient httpOnlyLive = openAIClient.GetLiveClient();

        // Assert
        Assert.Equal("https://my-foundry-resource.openai.azure.com/openai/v1", httpOnlyLive.Endpoint.ToString());
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => httpOnlyLive.ConnectAsync());
        Assert.Contains("GetLiveClient(credential)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionStartAndContextAppendSerializeStrictLiveSchemaAsync()
    {
        // Arrange
        FakeWebSocket fakeSocket = new();
        LiveClientOptions options = new()
        {
            WebSocketConnector = CreateConnector(fakeSocket),
        };
        LiveClient client = new(new ApiKeyCredential("sk-test"), options);
        await using LiveSessionConnection connection = await client.ConnectAsync();

        LiveSessionConfig config = new("gpt-live-1.2")
        {
            Instructions = "Be concise.",
            Audio = new LiveAudioConfig
            {
                Format = new LiveAudioFormat("audio/pcm", 24000),
                Output = new LiveAudioOutputConfig("marin"),
            },
            Delegation = LiveDelegationConfig.Client(),
            SpeechEagerness = LiveSpeechEagerness.Low,
        };

        // Act
        await connection.StartSessionAsync(config, eventId: "evt_start");
        await connection.AppendThinkingAsync("Quiet note.", delegationId: null, eventId: "evt_think");
        await connection.AppendCommentaryAsync("Speakable update.", delegationId: "del_1", eventId: "evt_comm");

        // Assert
        Assert.Equal(3, fakeSocket.SentMessages.Count);

        using JsonDocument startDoc = JsonDocument.Parse(fakeSocket.SentMessages[0]);
        Assert.Equal("session.start", startDoc.RootElement.GetProperty("type").GetString());
        Assert.Equal("evt_start", startDoc.RootElement.GetProperty("event_id").GetString());
        JsonElement sessionEl = startDoc.RootElement.GetProperty("session");
        Assert.Equal("gpt-live-1.2", sessionEl.GetProperty("model").GetString());
        Assert.Equal("low", sessionEl.GetProperty("speech_eagerness").GetString());
        Assert.Equal("client", sessionEl.GetProperty("delegation").GetProperty("type").GetString());
        Assert.False(sessionEl.TryGetProperty("store", out _));
        Assert.False(sessionEl.TryGetProperty("safety_identifier", out _));

        using JsonDocument thinkDoc = JsonDocument.Parse(fakeSocket.SentMessages[1]);
        Assert.Equal("session.thinking.append", thinkDoc.RootElement.GetProperty("type").GetString());
        Assert.True(thinkDoc.RootElement.TryGetProperty("delegation_id", out JsonElement delNull));
        Assert.Equal(JsonValueKind.Null, delNull.ValueKind);

        using JsonDocument commDoc = JsonDocument.Parse(fakeSocket.SentMessages[2]);
        Assert.Equal("session.commentary.append", commDoc.RootElement.GetProperty("type").GetString());
        Assert.Equal("del_1", commDoc.RootElement.GetProperty("delegation_id").GetString());
        Assert.Equal("Speakable update.", commDoc.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public void EventParserHandlesKnownAndUnknownServerEventsForwardCompatibly()
    {
        // Arrange & Act
        LiveServerEvent started = LiveServerEventParser.Parse(BinaryData.FromString(
            """{"type":"session.started","event_id":"e1","session":{"id":"live_42","model":"gpt-live-1.2","status":"active","speech_eagerness":"medium"}}"""));
        LiveServerEvent delegation = LiveServerEventParser.Parse(BinaryData.FromString(
            """{"type":"session.delegation.created","event_id":"e2","offset_ms":1500,"delegation":{"id":"del_7","target":"client"}}"""));
        LiveServerEvent unknown = LiveServerEventParser.Parse(BinaryData.FromString(
            """{"type":"session.future_event","event_id":"e3","payload":{"x":1}}"""));

        // Assert
        LiveSessionStartedEvent startedEvent = Assert.IsType<LiveSessionStartedEvent>(started);
        Assert.Equal("live_42", startedEvent.SessionId);
        Assert.Equal("gpt-live-1.2", startedEvent.Model);
        Assert.Equal("medium", startedEvent.SpeechEagerness);

        LiveDelegationCreatedEvent delegationEvent = Assert.IsType<LiveDelegationCreatedEvent>(delegation);
        Assert.Equal("del_7", delegationEvent.DelegationId);
        Assert.Equal("client", delegationEvent.Target);
        Assert.Equal(1500, delegationEvent.OffsetMs);

        LiveUnknownServerEvent unknownEvent = Assert.IsType<LiveUnknownServerEvent>(unknown);
        Assert.Equal("session.future_event", unknownEvent.EventType);
        Assert.Equal("e3", unknownEvent.EventId);
    }

    internal static Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<WebSocket>> CreateConnector(
        WebSocket socket,
        Action<Uri, IReadOnlyDictionary<string, string>>? onConnect = null)
        => (uri, headers, _) =>
        {
            onConnect?.Invoke(uri, headers);
            return Task.FromResult(socket);
        };

    private sealed class StaticBearerAuthPolicy(string token) : AuthenticationPolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            message.Request.Headers.Set("Authorization", $"Bearer {token}");
            ProcessNext(message, pipeline, currentIndex);
        }

        public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            message.Request.Headers.Set("Authorization", $"Bearer {token}");
            return ProcessNextAsync(message, pipeline, currentIndex);
        }
    }
}

internal sealed class FakeWebSocket : WebSocket
{
    private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
    private WebSocketState _state = WebSocketState.Open;

    public List<string> SentMessages { get; } = [];

    public override WebSocketCloseStatus? CloseStatus => this._state == WebSocketState.Closed ? WebSocketCloseStatus.NormalClosure : null;

    public override string? CloseStatusDescription => null;

    public override WebSocketState State => this._state;

    public override string? SubProtocol => null;

    public void EnqueueIncomingJson(string json) => this._incoming.Writer.TryWrite(json);

    public void EnqueueClose() => this._incoming.Writer.TryWrite(null);

    public override void Abort() => this._state = WebSocketState.Aborted;

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        this._state = WebSocketState.Closed;
        this._incoming.Writer.TryComplete();
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        this._state = WebSocketState.CloseSent;
        return Task.CompletedTask;
    }

    public override void Dispose()
    {
        this._state = WebSocketState.Closed;
        this._incoming.Writer.TryComplete();
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        ValueWebSocketReceiveResult result = await this.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
        return new WebSocketReceiveResult(result.Count, result.MessageType, result.EndOfMessage);
    }

    public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!await this._incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            this._state = WebSocketState.Closed;
            return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true);
        }

        string? next = await this._incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (next is null)
        {
            this._state = WebSocketState.CloseReceived;
            return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true);
        }

        byte[] bytes = Encoding.UTF8.GetBytes(next);
        bytes.CopyTo(buffer);
        return new ValueWebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, endOfMessage: true);
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        this.SentMessages.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
        return Task.CompletedTask;
    }

    public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken)
    {
        this.SentMessages.Add(Encoding.UTF8.GetString(buffer.Span));
        return ValueTask.CompletedTask;
    }
}
