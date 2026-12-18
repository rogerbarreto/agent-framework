// Copyright (c) Microsoft. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Shared.DiagnosticIds;
using Microsoft.Shared.Diagnostics;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// Base type for JSON server events received over a GPT-Live WebSocket or WebRTC data channel.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public abstract class LiveServerEvent
{
    /// <summary>
    /// Initializes a new instance of <see cref="LiveServerEvent"/>.
    /// </summary>
    protected LiveServerEvent(string eventType, string? eventId, BinaryData rawJson)
    {
        this.EventType = Throw.IfNullOrWhitespace(eventType);
        this.EventId = eventId;
        this.RawJson = Throw.IfNull(rawJson);
    }

    /// <summary>Gets the wire event discriminator (the JSON <c>type</c> property).</summary>
    public string EventType { get; }

    /// <summary>Gets the optional server-assigned <c>event_id</c>.</summary>
    public string? EventId { get; }

    /// <summary>Gets the full raw UTF-8 JSON payload for this event.</summary>
    public BinaryData RawJson { get; }
}

/// <summary>Emitted when a GPT-Live session is active and ready for media and commands (<c>session.started</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveSessionStartedEvent : LiveServerEvent
{
    internal LiveSessionStartedEvent(
        string? eventId,
        string? sessionId,
        string? model,
        string? status,
        string? speechEagerness,
        JsonElement sessionJson,
        BinaryData rawJson)
        : base("session.started", eventId, rawJson)
    {
        this.SessionId = sessionId;
        this.Model = model;
        this.Status = status;
        this.SpeechEagerness = speechEagerness;
        this.Session = sessionJson;
    }

    /// <summary>Gets the live session identifier.</summary>
    public string? SessionId { get; }

    /// <summary>Gets the resolved model or deployment name.</summary>
    public string? Model { get; }

    /// <summary>Gets the session status reported by the service.</summary>
    public string? Status { get; }

    /// <summary>Gets the resolved speech eagerness, if reported by the service.</summary>
    public string? SpeechEagerness { get; }

    /// <summary>Gets the raw <c>session</c> JSON object.</summary>
    public JsonElement Session { get; }
}

/// <summary>Emitted after a successful <c>session.update</c> command (<c>session.updated</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveSessionUpdatedEvent : LiveServerEvent
{
    internal LiveSessionUpdatedEvent(string? eventId, string? clientEventId, JsonElement sessionJson, BinaryData rawJson)
        : base("session.updated", eventId, rawJson)
    {
        this.ClientEventId = clientEventId;
        this.Session = sessionJson;
    }

    /// <summary>Gets the correlated <c>client_event_id</c>, if echoed.</summary>
    public string? ClientEventId { get; }

    /// <summary>Gets the updated <c>session</c> JSON object.</summary>
    public JsonElement Session { get; }
}

/// <summary>Emitted when a caller speech transcript fragment arrives (<c>session.input_transcript.delta</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveInputTranscriptDeltaEvent : LiveServerEvent
{
    internal LiveInputTranscriptDeltaEvent(string? eventId, string delta, long? startMs, long? endMs, BinaryData rawJson)
        : base("session.input_transcript.delta", eventId, rawJson)
    {
        this.Delta = delta;
        this.StartMs = startMs;
        this.EndMs = endMs;
    }

    /// <summary>Gets the text fragment spoken by the caller.</summary>
    public string Delta { get; }

    /// <summary>Gets the inclusive start timestamp in milliseconds on the session timeline.</summary>
    public long? StartMs { get; }

    /// <summary>Gets the exclusive end timestamp in milliseconds on the session timeline.</summary>
    public long? EndMs { get; }
}

/// <summary>Emitted when an assistant speech transcript fragment arrives (<c>session.output_transcript.delta</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveOutputTranscriptDeltaEvent : LiveServerEvent
{
    internal LiveOutputTranscriptDeltaEvent(string? eventId, string delta, long? startMs, long? endMs, BinaryData rawJson)
        : base("session.output_transcript.delta", eventId, rawJson)
    {
        this.Delta = delta;
        this.StartMs = startMs;
        this.EndMs = endMs;
    }

    /// <summary>Gets the text fragment spoken by the Live model.</summary>
    public string Delta { get; }

    /// <summary>Gets the inclusive start timestamp in milliseconds on the session timeline.</summary>
    public long? StartMs { get; }

    /// <summary>Gets the exclusive end timestamp in milliseconds on the session timeline.</summary>
    public long? EndMs { get; }
}

/// <summary>Emitted when synthesized audio bytes arrive (<c>session.output_audio.delta</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveOutputAudioDeltaEvent : LiveServerEvent
{
    internal LiveOutputAudioDeltaEvent(string? eventId, string base64Delta, long? startMs, long? endMs, BinaryData rawJson)
        : base("session.output_audio.delta", eventId, rawJson)
    {
        this.Base64Delta = base64Delta;
        this.StartMs = startMs;
        this.EndMs = endMs;
    }

    /// <summary>Gets the base64-encoded raw output audio payload.</summary>
    public string Base64Delta { get; }

    /// <summary>Gets the optional inclusive start time in milliseconds on the session timeline.</summary>
    public long? StartMs { get; }

    /// <summary>Gets the optional exclusive end time in milliseconds on the session timeline.</summary>
    public long? EndMs { get; }

    /// <summary>Decodes <see cref="Base64Delta"/> into raw PCM audio bytes.</summary>
    public byte[] GetAudioBytes()
        => string.IsNullOrEmpty(this.Base64Delta) ? [] : Convert.FromBase64String(this.Base64Delta);
}

/// <summary>Emitted on sideband sockets reflecting caller audio (<c>session.input_audio.append</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveReflectedInputAudioEvent : LiveServerEvent
{
    internal LiveReflectedInputAudioEvent(string? eventId, string base64Audio, BinaryData rawJson)
        : base("session.input_audio.append", eventId, rawJson)
    {
        this.Base64Audio = base64Audio;
    }

    /// <summary>Gets the base64-encoded reflected PCM16LE 24 kHz audio payload.</summary>
    public string Base64Audio { get; }
}

/// <summary>Emitted when input audio muting state changes (<c>session.input_audio.muted</c> or <c>session.input_audio.unmuted</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveInputAudioMuteChangedEvent : LiveServerEvent
{
    internal LiveInputAudioMuteChangedEvent(string eventType, string? eventId, string? clientEventId, bool isMuted, BinaryData rawJson)
        : base(eventType, eventId, rawJson)
    {
        this.ClientEventId = clientEventId;
        this.IsMuted = isMuted;
    }

    /// <summary>Gets the correlated client event ID.</summary>
    public string? ClientEventId { get; }

    /// <summary>Gets whether input audio is now muted.</summary>
    public bool IsMuted { get; }
}

/// <summary>
/// Emitted when context appended via <c>session.instructions.append</c>, <c>session.thinking.append</c>,
/// or <c>session.commentary.append</c> is accepted by the session timeline.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveContextAppendedEvent : LiveServerEvent
{
    internal LiveContextAppendedEvent(
        string eventType,
        string? eventId,
        string? clientEventId,
        long? startMs,
        long? endMs,
        BinaryData rawJson)
        : base(eventType, eventId, rawJson)
    {
        this.ClientEventId = clientEventId;
        this.StartMs = startMs;
        this.EndMs = endMs;
    }

    /// <summary>Gets the correlated <c>client_event_id</c>.</summary>
    public string? ClientEventId { get; }

    /// <summary>Gets the estimated start offset on the session timeline in milliseconds.</summary>
    public long? StartMs { get; }

    /// <summary>Gets the estimated end offset on the session timeline in milliseconds.</summary>
    public long? EndMs { get; }
}

/// <summary>
/// Emitted when GPT-Live decides to delegate a task to the backend (<c>session.delegation.created</c>).
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveDelegationCreatedEvent : LiveServerEvent
{
    internal LiveDelegationCreatedEvent(
        string? eventId,
        string delegationId,
        string? target,
        string? responseId,
        long? offsetMs,
        JsonElement delegationJson,
        BinaryData rawJson)
        : base("session.delegation.created", eventId, rawJson)
    {
        this.DelegationId = delegationId;
        this.Target = target;
        this.ResponseId = responseId;
        this.OffsetMs = offsetMs;
        this.Delegation = delegationJson;
    }

    /// <summary>Gets the unique delegation identifier used to correlate follow-up context appends.</summary>
    public string DelegationId { get; }

    /// <summary>Gets the delegation target (<c>client</c> or <c>responses</c>).</summary>
    public string? Target { get; }

    /// <summary>Gets the backend Responses ID when <see cref="Target"/> is <c>responses</c>.</summary>
    public string? ResponseId { get; }

    /// <summary>Gets the offset in milliseconds on the session timeline when delegation triggered.</summary>
    public long? OffsetMs { get; }

    /// <summary>Gets the raw <c>delegation</c> JSON object.</summary>
    public JsonElement Delegation { get; }
}

/// <summary>Emitted when a managed Responses backend forwards a nested streaming event (<c>response.event</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveResponseEventEnvelope : LiveServerEvent
{
    internal LiveResponseEventEnvelope(
        string? eventId,
        string? delegationId,
        string? innerEventType,
        JsonElement innerEvent,
        BinaryData rawJson)
        : base("response.event", eventId, rawJson)
    {
        this.DelegationId = delegationId;
        this.InnerEventType = innerEventType;
        this.InnerEvent = innerEvent;
    }

    /// <summary>Gets the outer Live delegation identifier.</summary>
    public string? DelegationId { get; }

    /// <summary>Gets the nested Responses event <c>type</c> (for example <c>response.output_item.done</c>).</summary>
    public string? InnerEventType { get; }

    /// <summary>Gets the nested Responses event payload.</summary>
    public JsonElement InnerEvent { get; }
}

/// <summary>Emitted periodically with cumulative session usage metrics (<c>session.usage.updated</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveSessionUsageUpdatedEvent : LiveServerEvent
{
    internal LiveSessionUsageUpdatedEvent(string? eventId, JsonElement usage, BinaryData rawJson)
        : base("session.usage.updated", eventId, rawJson)
    {
        this.Usage = usage;
    }

    /// <summary>Gets the cumulative <c>usage</c> JSON object.</summary>
    public JsonElement Usage { get; }
}

/// <summary>Emitted when the Live session has drained and finalized (<c>session.closed</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveSessionClosedEvent : LiveServerEvent
{
    internal LiveSessionClosedEvent(string? eventId, string? reason, JsonElement usage, BinaryData rawJson)
        : base("session.closed", eventId, rawJson)
    {
        this.Reason = reason;
        this.Usage = usage;
    }

    /// <summary>Gets the close reason reported by the service.</summary>
    public string? Reason { get; }

    /// <summary>Gets the final cumulative usage snapshot, if included.</summary>
    public JsonElement Usage { get; }
}

/// <summary>Emitted when the Live service reports a protocol or backend error (<c>error</c>).</summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveErrorEvent : LiveServerEvent
{
    internal LiveErrorEvent(
        string? eventId,
        string? clientEventId,
        string? errorType,
        string? code,
        string? message,
        string? param,
        BinaryData rawJson)
        : base("error", eventId, rawJson)
    {
        this.ClientEventId = clientEventId;
        this.ErrorType = errorType;
        this.Code = code;
        this.Message = message;
        this.Param = param;
    }

    /// <summary>Gets the correlated <c>client_event_id</c>, if echoed.</summary>
    public string? ClientEventId { get; }

    /// <summary>Gets the error category.</summary>
    public string? ErrorType { get; }

    /// <summary>Gets the machine-readable error code.</summary>
    public string? Code { get; }

    /// <summary>Gets the human-readable error message.</summary>
    public string? Message { get; }

    /// <summary>Gets the offending parameter name, if reported.</summary>
    public string? Param { get; }
}

/// <summary>
/// Preserves any server event type not explicitly modeled by this SDK version so forward-compatible
/// additions from OpenAI or Microsoft Foundry never throw during deserialization.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveUnknownServerEvent : LiveServerEvent
{
    internal LiveUnknownServerEvent(string eventType, string? eventId, BinaryData rawJson)
        : base(eventType, eventId, rawJson)
    {
    }
}

/// <summary>
/// Parses raw UTF-8 JSON frames from GPT-Live into strongly typed <see cref="LiveServerEvent"/> instances.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public static class LiveServerEventParser
{
    /// <summary>
    /// Parses a UTF-8 JSON server event payload into a <see cref="LiveServerEvent"/>.
    /// </summary>
    /// <param name="rawJson">The raw UTF-8 JSON event bytes.</param>
    /// <returns>A strongly typed <see cref="LiveServerEvent"/> or <see cref="LiveUnknownServerEvent"/>.</returns>
    public static LiveServerEvent Parse(BinaryData rawJson)
    {
        _ = Throw.IfNull(rawJson);

        using JsonDocument doc = JsonDocument.Parse(rawJson);
        JsonElement root = doc.RootElement;

        string eventType = GetOptionalString(root, "type") ?? "unknown";
        string? eventId = GetOptionalString(root, "event_id");

        return eventType switch
        {
            "session.started" => ParseSessionStarted(root, eventId, rawJson),
            "session.updated" => new LiveSessionUpdatedEvent(
                eventId,
                GetOptionalString(root, "client_event_id"),
                CloneOptionalProperty(root, "session"),
                rawJson),
            "session.input_transcript.delta" => new LiveInputTranscriptDeltaEvent(
                eventId,
                GetOptionalString(root, "delta") ?? string.Empty,
                GetOptionalInt64(root, "start_ms"),
                GetOptionalInt64(root, "end_ms"),
                rawJson),
            "session.output_transcript.delta" => new LiveOutputTranscriptDeltaEvent(
                eventId,
                GetOptionalString(root, "delta") ?? string.Empty,
                GetOptionalInt64(root, "start_ms"),
                GetOptionalInt64(root, "end_ms"),
                rawJson),
            "session.output_audio.delta" => new LiveOutputAudioDeltaEvent(
                eventId,
                GetOptionalString(root, "delta") ?? string.Empty,
                GetOptionalInt64(root, "start_ms"),
                GetOptionalInt64(root, "end_ms"),
                rawJson),
            "session.input_audio.append" => new LiveReflectedInputAudioEvent(
                eventId,
                GetOptionalString(root, "audio") ?? string.Empty,
                rawJson),
            "session.input_audio.muted" => new LiveInputAudioMuteChangedEvent(
                eventType,
                eventId,
                GetOptionalString(root, "client_event_id"),
                isMuted: true,
                rawJson),
            "session.input_audio.unmuted" => new LiveInputAudioMuteChangedEvent(
                eventType,
                eventId,
                GetOptionalString(root, "client_event_id"),
                isMuted: false,
                rawJson),
            "session.instructions.appended" or "session.thinking.appended" or "session.commentary.appended" => new LiveContextAppendedEvent(
                eventType,
                eventId,
                GetOptionalString(root, "client_event_id"),
                GetOptionalInt64(root, "start_ms"),
                GetOptionalInt64(root, "end_ms"),
                rawJson),
            "session.delegation.created" => ParseDelegationCreated(root, eventId, rawJson),
            "response.event" => ParseResponseEventEnvelope(root, eventId, rawJson),
            "session.usage.updated" => new LiveSessionUsageUpdatedEvent(
                eventId,
                CloneOptionalProperty(root, "usage"),
                rawJson),
            "session.closed" => new LiveSessionClosedEvent(
                eventId,
                GetOptionalString(root, "reason"),
                CloneOptionalProperty(root, "usage"),
                rawJson),
            "error" => ParseError(root, eventId, rawJson),
            _ => new LiveUnknownServerEvent(eventType, eventId, rawJson),
        };
    }

    private static LiveSessionStartedEvent ParseSessionStarted(JsonElement root, string? eventId, BinaryData rawJson)
    {
        JsonElement session = CloneOptionalProperty(root, "session");
        string? sessionId = session.ValueKind == JsonValueKind.Object ? GetOptionalString(session, "id") : null;
        string? model = session.ValueKind == JsonValueKind.Object ? GetOptionalString(session, "model") : null;
        string? status = session.ValueKind == JsonValueKind.Object ? GetOptionalString(session, "status") : null;
        string? speechEagerness = session.ValueKind == JsonValueKind.Object ? GetOptionalString(session, "speech_eagerness") : null;

        return new LiveSessionStartedEvent(eventId, sessionId, model, status, speechEagerness, session, rawJson);
    }

    private static LiveDelegationCreatedEvent ParseDelegationCreated(JsonElement root, string? eventId, BinaryData rawJson)
    {
        JsonElement delegation = CloneOptionalProperty(root, "delegation");
        string? delegationId = delegation.ValueKind == JsonValueKind.Object ? GetOptionalString(delegation, "id") : null;
        delegationId ??= GetOptionalString(root, "delegation_id") ?? eventId ?? string.Empty;

        string? target = delegation.ValueKind == JsonValueKind.Object ? GetOptionalString(delegation, "target") : GetOptionalString(root, "target");
        string? responseId = delegation.ValueKind == JsonValueKind.Object ? GetOptionalString(delegation, "response_id") : GetOptionalString(root, "response_id");
        long? offsetMs = GetOptionalInt64(root, "offset_ms") ?? (delegation.ValueKind == JsonValueKind.Object ? GetOptionalInt64(delegation, "offset_ms") : null);

        return new LiveDelegationCreatedEvent(eventId, delegationId, target, responseId, offsetMs, delegation, rawJson);
    }

    private static LiveResponseEventEnvelope ParseResponseEventEnvelope(JsonElement root, string? eventId, BinaryData rawJson)
    {
        JsonElement inner = CloneOptionalProperty(root, "event");
        string? innerType = inner.ValueKind == JsonValueKind.Object ? GetOptionalString(inner, "type") : null;
        return new LiveResponseEventEnvelope(
            eventId,
            GetOptionalString(root, "delegation_id"),
            innerType,
            inner,
            rawJson);
    }

    private static LiveErrorEvent ParseError(JsonElement root, string? eventId, BinaryData rawJson)
    {
        string? clientEventId = GetOptionalString(root, "client_event_id");
        JsonElement errorObj = root.TryGetProperty("error", out JsonElement e) && e.ValueKind == JsonValueKind.Object ? e : root;

        return new LiveErrorEvent(
            eventId,
            clientEventId ?? GetOptionalString(errorObj, "client_event_id"),
            GetOptionalString(errorObj, "type"),
            GetOptionalString(errorObj, "code"),
            GetOptionalString(errorObj, "message"),
            GetOptionalString(errorObj, "param"),
            rawJson);
    }

    private static string? GetOptionalString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static long? GetOptionalInt64(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long value)
            ? value
            : null;

    private static JsonElement CloneOptionalProperty(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out JsonElement prop)
            ? prop.Clone()
            : default;
}
