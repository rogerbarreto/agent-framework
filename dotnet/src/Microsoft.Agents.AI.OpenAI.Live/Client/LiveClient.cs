// Copyright (c) Microsoft. All rights reserved.

using System.Buffers;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Shared.DiagnosticIds;
using Microsoft.Shared.Diagnostics;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// Experimental <see cref="System.ClientModel"/> client for OpenAI and Microsoft Foundry GPT-Live sessions
/// (<c>/live/sessions</c> and <c>/live/sessions/{session_id}/attach</c>).
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveClient
{
    private readonly ClientPipeline? _webSocketPipeline;

    /// <summary>
    /// Initializes a new <see cref="LiveClient"/> using a raw API key.
    /// </summary>
    public LiveClient(string apiKey, LiveClientOptions? options = null)
        : this(new ApiKeyCredential(Throw.IfNullOrWhitespace(apiKey)), options)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="LiveClient"/> using an <see cref="ApiKeyCredential"/>.
    /// </summary>
    public LiveClient(ApiKeyCredential credential, LiveClientOptions? options = null)
        : this(ApiKeyAuthenticationPolicy.CreateBearerAuthorizationPolicy(Throw.IfNull(credential)), options)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="LiveClient"/> using a <see cref="AuthenticationPolicy"/>
    /// (for example a <see cref="BearerTokenPolicy"/> backed by Microsoft Entra ID for Microsoft Foundry).
    /// </summary>
    public LiveClient(AuthenticationPolicy authenticationPolicy, LiveClientOptions? options = null)
    {
        _ = Throw.IfNull(authenticationPolicy);
        options ??= new LiveClientOptions();

        this.Endpoint = options.ResolveHttpBaseEndpoint();
        PipelinePolicy[] perCallPolicies = BuildPerCallPolicies(options);

        this.Pipeline = ClientPipeline.Create(
            options,
            perCallPolicies,
            perTryPolicies: [authenticationPolicy],
            beforeTransportPolicies: []);

        ClientPipelineOptions wsPipelineOptions = new()
        {
            Transport = new WebSocketPipelineTransport(options.WebSocketConnector),
        };
        this._webSocketPipeline = ClientPipeline.Create(
            wsPipelineOptions,
            perCallPolicies,
            perTryPolicies: [authenticationPolicy],
            beforeTransportPolicies: []);
    }

    /// <summary>
    /// Initializes a <see cref="LiveClient"/> reusing an existing HTTP <see cref="ClientPipeline"/>
    /// (for example from <c>OpenAIClient.Pipeline</c>) and an optional WebSocket <see cref="ClientPipeline"/>.
    /// </summary>
    internal LiveClient(ClientPipeline httpPipeline, ClientPipeline? webSocketPipeline, Uri endpoint)
    {
        this.Pipeline = Throw.IfNull(httpPipeline);
        this._webSocketPipeline = webSocketPipeline;
        this.Endpoint = LiveClientOptions.NormalizeHttpBaseEndpoint(Throw.IfNull(endpoint));
    }

    /// <summary>Gets the normalized HTTP base endpoint URI.</summary>
    public Uri Endpoint { get; }

    /// <summary>Gets the HTTP <see cref="ClientPipeline"/> used for REST Live operations.</summary>
    public ClientPipeline Pipeline { get; }

    /// <summary>
    /// Creates a WebRTC GPT-Live session via <c>POST /live/sessions</c> and returns the session ID and SDP answer.
    /// </summary>
    public async Task<LiveWebRtcSessionResult> CreateWebRtcSessionAsync(
        LiveSessionConfig session,
        string sdpOffer,
        CancellationToken cancellationToken = default)
    {
        _ = Throw.IfNull(session);
        _ = Throw.IfNullOrWhitespace(sdpOffer);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("session");
            session.WriteJson(writer);
            writer.WritePropertyName("transport");
            writer.WriteStartObject();
            writer.WriteString("type", "webrtc");
            writer.WriteString("sdp", sdpOffer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        BinaryData responseData = await this.CreateWebRtcSessionAsync(
            BinaryData.FromBytes(buffer.WrittenMemory),
            cancellationToken).ConfigureAwait(false);

        return LiveWebRtcSessionResult.Parse(responseData);
    }

    /// <summary>
    /// Protocol overload posting raw JSON directly to <c>POST /live/sessions</c> and returning the raw response bytes.
    /// </summary>
    public async Task<BinaryData> CreateWebRtcSessionAsync(
        BinaryData requestBody,
        CancellationToken cancellationToken = default)
    {
        _ = Throw.IfNull(requestBody);

        Uri requestUri = LiveClientOptions.BuildLiveSessionsHttpUri(this.Endpoint);
        using PipelineMessage message = this.Pipeline.CreateMessage();
        message.Request.Method = "POST";
        message.Request.Uri = requestUri;
        message.Request.Headers.Set("Content-Type", "application/json");
        message.Request.Headers.Set("Accept", "application/json");
        message.Request.Content = BinaryContent.Create(requestBody);
        message.Apply(new RequestOptions { CancellationToken = cancellationToken });

        await this.Pipeline.SendAsync(message, cancellationToken).ConfigureAwait(false);

        PipelineResponse response = message.Response
            ?? throw new InvalidOperationException("No HTTP response was returned from the GPT-Live endpoint.");

        if (response.Status is < 200 or >= 300)
        {
            throw new ClientResultException(response);
        }

        return response.Content;
    }

    /// <summary>
    /// Connects a primary WebSocket to <c>wss://.../live/sessions</c>.
    /// Call <see cref="LiveSessionConnection.StartSessionAsync"/> after connecting.
    /// </summary>
    public Task<LiveSessionConnection> ConnectAsync(CancellationToken cancellationToken = default)
    {
        Uri wsUri = LiveClientOptions.BuildLiveSessionsWebSocketUri(this.Endpoint);
        return this.OpenWebSocketAsync(wsUri, isSideband: false, cancellationToken);
    }

    /// <summary>
    /// Attaches a server-side sideband WebSocket to an existing WebRTC or SIP Live session at
    /// <c>wss://.../live/sessions/{session_id}/attach</c>.
    /// </summary>
    public Task<LiveSessionConnection> AttachSidebandAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        _ = Throw.IfNullOrWhitespace(sessionId);

        Uri wsUri = LiveClientOptions.BuildSidebandAttachWebSocketUri(this.Endpoint, sessionId);
        return this.OpenWebSocketAsync(wsUri, isSideband: true, cancellationToken);
    }

    private async Task<LiveSessionConnection> OpenWebSocketAsync(Uri wsUri, bool isSideband, CancellationToken cancellationToken)
    {
        if (this._webSocketPipeline is null)
        {
            throw new InvalidOperationException(
                "This LiveClient was created from an existing OpenAIClient without supplying WebSocket credentials. " +
                "OpenAI 2.15.0 keeps OpenAIClient credentials private inside its HTTP pipeline, so WebSocket connections " +
                "require calling openAIClient.GetLiveClient(credential) or openAIClient.GetLiveClient(authenticationPolicy), " +
                "or constructing LiveClient directly.");
        }

        using WebSocketPipelineTransport.WebSocketPipelineMessage message =
            (WebSocketPipelineTransport.WebSocketPipelineMessage)this._webSocketPipeline.CreateMessage();

        // Authentication policies expect an http/https request URI during SendAsync; WebSocketPipelineTransport switches back to ws/wss.
        UriBuilder httpUri = new(wsUri);
        if (string.Equals(wsUri.Scheme, "ws", StringComparison.OrdinalIgnoreCase))
        {
            httpUri.Scheme = "http";
        }
        else if (string.Equals(wsUri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            httpUri.Scheme = "https";
        }

        message.Request.Method = "GET";
        message.Request.Uri = httpUri.Uri;
        message.Apply(new RequestOptions { CancellationToken = cancellationToken });

        await this._webSocketPipeline.SendAsync(message, cancellationToken).ConfigureAwait(false);
        message.ThrowIfHandshakeFailed();

        WebSocket socket = message.TakeSocket()
            ?? throw new InvalidOperationException("The WebSocket pipeline completed without establishing a socket.");

        return new LiveSessionConnection(socket, wsUri, isSideband);
    }

    private static PipelinePolicy[] BuildPerCallPolicies(LiveClientOptions options)
    {
        Dictionary<string, string> staticHeaders = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(options.OrganizationId))
        {
            staticHeaders["OpenAI-Organization"] = options.OrganizationId;
        }

        if (!string.IsNullOrWhiteSpace(options.ProjectId))
        {
            staticHeaders["OpenAI-Project"] = options.ProjectId;
        }

        if (!string.IsNullOrWhiteSpace(options.UserAgentApplicationId))
        {
            staticHeaders["User-Agent"] = options.UserAgentApplicationId;
        }

        foreach (KeyValuePair<string, string> header in options.Headers)
        {
            staticHeaders[header.Key] = header.Value;
        }

        return staticHeaders.Count > 0 ? [new StaticHeadersPolicy(staticHeaders)] : [];
    }

    private sealed class StaticHeadersPolicy(IReadOnlyDictionary<string, string> headers) : PipelinePolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            this.ApplyHeaders(message);
            ProcessNext(message, pipeline, currentIndex);
        }

        public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            this.ApplyHeaders(message);
            return ProcessNextAsync(message, pipeline, currentIndex);
        }

        private void ApplyHeaders(PipelineMessage message)
        {
            foreach (KeyValuePair<string, string> header in headers)
            {
                message.Request.Headers.Set(header.Key, header.Value);
            }
        }
    }
}
