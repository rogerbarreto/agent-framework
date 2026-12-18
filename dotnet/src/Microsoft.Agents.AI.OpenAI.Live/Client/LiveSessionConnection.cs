// Copyright (c) Microsoft. All rights reserved.

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Shared.DiagnosticIds;
using Microsoft.Shared.Diagnostics;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// Represents an active WebSocket connection to a GPT-Live primary session (<c>/live/sessions</c>)
/// or server-side sideband (<c>/live/sessions/{session_id}/attach</c>).
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveSessionConnection : IAsyncDisposable, IDisposable
{
    private readonly WebSocket _webSocket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _disposed;

    internal LiveSessionConnection(WebSocket webSocket, Uri endpoint, bool isSideband)
    {
        this._webSocket = Throw.IfNull(webSocket);
        this.Endpoint = Throw.IfNull(endpoint);
        this.IsSideband = isSideband;
    }

    /// <summary>Gets the WebSocket URI this connection is attached to.</summary>
    public Uri Endpoint { get; }

    /// <summary>Gets a value indicating whether this connection is a sideband (<c>/attach</c>) socket.</summary>
    public bool IsSideband { get; }

    /// <summary>Gets the current underlying <see cref="WebSocketState"/>.</summary>
    public WebSocketState State => this._webSocket.State;

    /// <summary>
    /// Sends <c>session.start</c> as the first frame on a primary WebSocket connection.
    /// </summary>
    /// <remarks>
    /// Do not call this on an already-running session attached via <see cref="LiveClient.AttachSidebandAsync"/>.
    /// </remarks>
    public Task StartSessionAsync(LiveSessionConfig session, string? eventId = null, CancellationToken cancellationToken = default)
    {
        _ = Throw.IfNull(session);

        return this.SendSerializedAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "session.start");
            WriteOptionalEventId(writer, eventId);
            writer.WritePropertyName("session");
            session.WriteJson(writer);
            writer.WriteEndObject();
        }, cancellationToken);
    }

    /// <summary>
    /// Sends <c>session.update</c> to update mutable Responses delegation settings mid-session.
    /// </summary>
    public Task UpdateResponsesDelegationAsync(LiveResponsesDelegationConfig responses, string? eventId = null, CancellationToken cancellationToken = default)
    {
        _ = Throw.IfNull(responses);

        return this.SendSerializedAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "session.update");
            WriteOptionalEventId(writer, eventId);
            writer.WritePropertyName("session");
            writer.WriteStartObject();
            writer.WritePropertyName("delegation");
            LiveDelegationConfig.ForResponses(responses).WriteJson(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, cancellationToken);
    }

    /// <summary>
    /// Appends raw PCM audio bytes to the primary WebSocket session (<c>session.input_audio.append</c>).
    /// </summary>
    public Task AppendInputAudioAsync(ReadOnlyMemory<byte> pcmAudio, string? eventId = null, CancellationToken cancellationToken = default)
    {
        string base64 = Convert.ToBase64String(pcmAudio.Span);
        return this.SendSerializedAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "session.input_audio.append");
            WriteOptionalEventId(writer, eventId);
            writer.WriteString("audio", base64);
            writer.WriteEndObject();
        }, cancellationToken);
    }

    /// <summary>Mutes caller input audio without closing the session (<c>session.input_audio.mute</c>).</summary>
    public Task MuteInputAudioAsync(string? eventId = null, CancellationToken cancellationToken = default)
        => this.SendSimpleCommandAsync("session.input_audio.mute", eventId, cancellationToken);

    /// <summary>Resumes caller input audio (<c>session.input_audio.unmute</c>).</summary>
    public Task UnmuteInputAudioAsync(string? eventId = null, CancellationToken cancellationToken = default)
        => this.SendSimpleCommandAsync("session.input_audio.unmute", eventId, cancellationToken);

    /// <summary>
    /// Appends trusted application instructions to the running session (<c>session.instructions.append</c>).
    /// </summary>
    public Task AppendInstructionsAsync(string content, string? delegationId = null, string? eventId = null, CancellationToken cancellationToken = default)
        => this.SendContextAppendAsync("session.instructions.append", content, delegationId, eventId, cancellationToken);

    /// <summary>
    /// Appends silent factual context to the running session without forcing immediate speech (<c>session.thinking.append</c>).
    /// </summary>
    public Task AppendThinkingAsync(string content, string? delegationId = null, string? eventId = null, CancellationToken cancellationToken = default)
        => this.SendContextAppendAsync("session.thinking.append", content, delegationId, eventId, cancellationToken);

    /// <summary>
    /// Appends speakable information for GPT-Live to convey to the caller (<c>session.commentary.append</c>).
    /// </summary>
    public Task AppendCommentaryAsync(string content, string? delegationId = null, string? eventId = null, CancellationToken cancellationToken = default)
        => this.SendContextAppendAsync("session.commentary.append", content, delegationId, eventId, cancellationToken);

    /// <summary>
    /// Submits a Responses tool output or approval item during Responses delegation (<c>response.item.create</c>).
    /// </summary>
    public Task CreateResponseItemAsync(JsonElement item, string? eventId = null, CancellationToken cancellationToken = default)
    {
        return this.SendSerializedAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "response.item.create");
            WriteOptionalEventId(writer, eventId);
            writer.WritePropertyName("item");
            item.WriteTo(writer);
            writer.WriteEndObject();
        }, cancellationToken);
    }

    /// <summary>
    /// Continues a delegated Responses run after submitting pending tool outputs (<c>response.create</c>).
    /// </summary>
    public Task CreateResponseAsync(string? eventId = null, CancellationToken cancellationToken = default)
        => this.SendSimpleCommandAsync("response.create", eventId, cancellationToken);

    /// <summary>
    /// Requests graceful session shutdown (<c>session.close</c>). Keep reading events until <see cref="LiveSessionClosedEvent"/> arrives.
    /// </summary>
    public Task CloseSessionAsync(string? eventId = null, CancellationToken cancellationToken = default)
        => this.SendSimpleCommandAsync("session.close", eventId, cancellationToken);

    /// <summary>
    /// Sends a raw UTF-8 JSON client event payload over the Live WebSocket connection.
    /// </summary>
    public async Task SendCommandAsync(BinaryData commandJson, CancellationToken cancellationToken = default)
    {
        _ = Throw.IfNull(commandJson);
        this.ThrowIfDisposed();

        // ClientWebSocket only permits a single concurrent SendAsync call; serialize writes via SemaphoreSlim.
        await this._sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await this._webSocket.SendAsync(commandJson.ToMemory(), WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this._sendLock.Release();
        }
    }

    /// <summary>
    /// Streams parsed <see cref="LiveServerEvent"/> frames until the remote endpoint closes or <paramref name="cancellationToken"/> fires.
    /// </summary>
    public async IAsyncEnumerable<LiveServerEvent> ReceiveEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        this.ThrowIfDisposed();

        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        using MemoryStream frameStream = new();

        try
        {
            while (!cancellationToken.IsCancellationRequested &&
                this._webSocket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                frameStream.SetLength(0);
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await this._webSocket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        yield break;
                    }

                    if (result.Count > 0)
                    {
                        frameStream.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text && frameStream.Length > 0)
                {
                    BinaryData payload = BinaryData.FromBytes(frameStream.ToArray());
                    yield return LiveServerEventParser.Parse(payload);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (this._webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using CancellationTokenSource closeCts = new(TimeSpan.FromSeconds(5));
                await this._webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing Live session", closeCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore timeout during best-effort socket teardown.
        }
        catch (WebSocketException)
        {
            // Socket already aborted or dropped by remote host.
        }
        finally
        {
            this._webSocket.Dispose();
            this._sendLock.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) != 0)
        {
            return;
        }

        this._webSocket.Dispose();
        this._sendLock.Dispose();
    }

    private Task SendSimpleCommandAsync(string eventType, string? eventId, CancellationToken cancellationToken)
    {
        return this.SendSerializedAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", eventType);
            WriteOptionalEventId(writer, eventId);
            writer.WriteEndObject();
        }, cancellationToken);
    }

    private Task SendContextAppendAsync(
        string eventType,
        string content,
        string? delegationId,
        string? eventId,
        CancellationToken cancellationToken)
    {
        _ = Throw.IfNullOrWhitespace(content);

        return this.SendSerializedAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", eventType);
            WriteOptionalEventId(writer, eventId);

            // GPT-Live requires delegation_id to be present on all context append events,
            // using explicit JSON null when injecting session-wide context.
            if (delegationId is null)
            {
                writer.WriteNull("delegation_id");
            }
            else
            {
                writer.WriteString("delegation_id", delegationId);
            }

            writer.WriteString("content", content);
            writer.WriteEndObject();
        }, cancellationToken);
    }

    private Task SendSerializedAsync(Action<Utf8JsonWriter> writeAction, CancellationToken cancellationToken)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writeAction(writer);
        }

        return this.SendCommandAsync(BinaryData.FromBytes(buffer.WrittenMemory), cancellationToken);
    }

    private static void WriteOptionalEventId(Utf8JsonWriter writer, string? eventId)
    {
        if (!string.IsNullOrWhiteSpace(eventId))
        {
            writer.WriteString("event_id", eventId);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this._disposed) != 0, this);
    }
}
