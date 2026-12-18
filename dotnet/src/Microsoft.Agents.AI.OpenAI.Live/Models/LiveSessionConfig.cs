// Copyright (c) Microsoft. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Microsoft.Shared.DiagnosticIds;
using Microsoft.Shared.Diagnostics;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// Controls how readily GPT-Live starts speaking during a pause.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public readonly struct LiveSpeechEagerness : IEquatable<LiveSpeechEagerness>
{
    private readonly string _value;

    /// <summary>
    /// Initializes a new <see cref="LiveSpeechEagerness"/> value.
    /// </summary>
    /// <param name="value">The wire value (such as <c>low</c>, <c>medium</c>, or <c>high</c>).</param>
    public LiveSpeechEagerness(string value)
    {
        this._value = Throw.IfNullOrWhitespace(value);
    }

    /// <summary>Gives the caller more time to continue speaking during pauses.</summary>
    public static LiveSpeechEagerness Low { get; } = new("low");

    /// <summary>Default balanced speech eagerness.</summary>
    public static LiveSpeechEagerness Medium { get; } = new("medium");

    /// <summary>Encourages earlier replies during brief pauses.</summary>
    public static LiveSpeechEagerness High { get; } = new("high");

    /// <summary>Gets the wire string value.</summary>
    public string Value => this._value ?? string.Empty;

    /// <inheritdoc />
    public bool Equals(LiveSpeechEagerness other)
        => string.Equals(this._value, other._value, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => obj is LiveSpeechEagerness other && this.Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
        => this._value is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(this._value);

    /// <inheritdoc />
    public override string ToString() => this.Value;

    /// <summary>Compares two values for equality.</summary>
    public static bool operator ==(LiveSpeechEagerness left, LiveSpeechEagerness right) => left.Equals(right);

    /// <summary>Compares two values for inequality.</summary>
    public static bool operator !=(LiveSpeechEagerness left, LiveSpeechEagerness right) => !left.Equals(right);
}

/// <summary>
/// Startup configuration for a GPT-Live session (immutable after startup except supported Responses delegation updates).
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveSessionConfig
{
    /// <summary>
    /// Initializes a new instance of <see cref="LiveSessionConfig"/>.
    /// </summary>
    /// <param name="model">
    /// The OpenAI Live model ID (for example <c>gpt-live-1.2</c>) or Microsoft Foundry deployment name.
    /// </param>
    public LiveSessionConfig(string model)
    {
        this.Model = Throw.IfNullOrWhitespace(model);
    }

    /// <summary>
    /// Gets or sets the OpenAI Live model ID or Microsoft Foundry deployment name.
    /// </summary>
    public string Model { get; set; }

    /// <summary>
    /// Gets or sets the frontend conversational instructions and delegation policy.
    /// </summary>
    public string? Instructions { get; set; }

    /// <summary>
    /// Gets or sets the startup audio configuration (voice and, for WebSockets only, audio format).
    /// </summary>
    public LiveAudioConfig? Audio { get; set; }

    /// <summary>
    /// Gets or sets the delegation mode (<c>client</c> or <c>responses</c>).
    /// </summary>
    public LiveDelegationConfig? Delegation { get; set; }

    /// <summary>
    /// Gets or sets optional speech eagerness (<c>low</c>, <c>medium</c>, or <c>high</c>).
    /// </summary>
    public LiveSpeechEagerness? SpeechEagerness { get; set; }

    /// <summary>
    /// Gets or sets whether the service stores the session for later forking or download.
    /// </summary>
    public bool? Store { get; set; }

    /// <summary>
    /// Gets or sets an optional stable end-user identifier for safety monitoring.
    /// </summary>
    public string? SafetyIdentifier { get; set; }

    /// <summary>
    /// Gets or sets optional ordered startup text messages seeded before the conversation begins.
    /// </summary>
    public IList<LiveInitialMessage>? Input { get; set; }

    /// <summary>
    /// Gets additional raw JSON properties to merge into the serialized <c>session</c> object.
    /// </summary>
    public IDictionary<string, JsonElement> AdditionalProperties { get; } = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    internal void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("model", this.Model);

        if (this.Instructions is not null)
        {
            writer.WriteString("instructions", this.Instructions);
        }

        if (this.Audio is not null)
        {
            writer.WritePropertyName("audio");
            this.Audio.WriteJson(writer);
        }

        if (this.Delegation is not null)
        {
            writer.WritePropertyName("delegation");
            this.Delegation.WriteJson(writer);
        }

        if (this.SpeechEagerness is { } eagerness)
        {
            writer.WriteString("speech_eagerness", eagerness.Value);
        }

        if (this.Store is { } store)
        {
            writer.WriteBoolean("store", store);
        }

        if (this.SafetyIdentifier is not null)
        {
            writer.WriteString("safety_identifier", this.SafetyIdentifier);
        }

        if (this.Input is { Count: > 0 } input)
        {
            writer.WritePropertyName("input");
            writer.WriteStartArray();
            foreach (LiveInitialMessage item in input)
            {
                item.WriteJson(writer);
            }

            writer.WriteEndArray();
        }

        foreach (KeyValuePair<string, JsonElement> extra in this.AdditionalProperties)
        {
            writer.WritePropertyName(extra.Key);
            extra.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// Startup audio settings for a GPT-Live session.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveAudioConfig
{
    /// <summary>
    /// Gets or sets the audio format for primary WebSocket sessions. Leave <see langword="null"/> for WebRTC sessions.
    /// </summary>
    public LiveAudioFormat? Format { get; set; }

    /// <summary>
    /// Gets or sets the output voice settings.
    /// </summary>
    public LiveAudioOutputConfig? Output { get; set; }

    internal void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        if (this.Format is not null)
        {
            writer.WritePropertyName("format");
            this.Format.WriteJson(writer);
        }

        if (this.Output is not null)
        {
            writer.WritePropertyName("output");
            this.Output.WriteJson(writer);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// Audio encoding and sample rate negotiated for primary WebSocket GPT-Live sessions.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveAudioFormat
{
    /// <summary>
    /// Initializes a new instance of <see cref="LiveAudioFormat"/> defaulting to 24 kHz PCM16.
    /// </summary>
    public LiveAudioFormat(string type = "audio/pcm", int? rate = 24000)
    {
        this.Type = Throw.IfNullOrWhitespace(type);
        this.Rate = rate;
    }

    /// <summary>Gets or sets the MIME-style audio encoding (for example <c>audio/pcm</c>, <c>audio/pcmu</c>, <c>audio/pcma</c>).</summary>
    public string Type { get; set; }

    /// <summary>Gets or sets the sample rate in Hz (for example <c>24000</c> or <c>16000</c> for PCM).</summary>
    public int? Rate { get; set; }

    internal void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("type", this.Type);
        if (this.Rate is { } rate)
        {
            writer.WriteNumber("rate", rate);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// Output voice settings for GPT-Live speech generation.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveAudioOutputConfig
{
    /// <summary>
    /// Initializes a new instance of <see cref="LiveAudioOutputConfig"/>.
    /// </summary>
    /// <param name="voice">Built-in API voice name (such as <c>marin</c>, <c>alloy</c>, <c>yomna</c>, or <c>bossa</c>).</param>
    public LiveAudioOutputConfig(string voice = "marin")
    {
        this.Voice = Throw.IfNullOrWhitespace(voice);
    }

    /// <summary>Gets or sets the built-in voice name.</summary>
    public string Voice { get; set; }

    internal void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("voice", this.Voice);
        writer.WriteEndObject();
    }
}

/// <summary>
/// Delegation settings controlling whether tasks are routed to your application (<c>client</c>)
/// or a hosted OpenAI Responses model (<c>responses</c>).
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveDelegationConfig
{
    /// <summary>
    /// Initializes a new instance of <see cref="LiveDelegationConfig"/>.
    /// </summary>
    public LiveDelegationConfig(string type)
    {
        this.Type = Throw.IfNullOrWhitespace(type);
    }

    /// <summary>Gets or sets the delegation owner (<c>client</c> or <c>responses</c>).</summary>
    public string Type { get; set; }

    /// <summary>Gets or sets the Responses backend configuration when <see cref="Type"/> is <c>responses</c>.</summary>
    public LiveResponsesDelegationConfig? Responses { get; set; }

    /// <summary>Gets or sets the optional delay in milliseconds before an automatic spoken acknowledgement.</summary>
    public int? AcknowledgementDelayMs { get; set; }

    /// <summary>Creates a client-delegation configuration so your Agent Framework agent handles delegated tasks.</summary>
    public static LiveDelegationConfig Client() => new("client");

    /// <summary>Creates a Responses-delegation configuration managed by the OpenAI or Foundry backend.</summary>
    public static LiveDelegationConfig ForResponses(LiveResponsesDelegationConfig responses)
    {
        _ = Throw.IfNull(responses);
        return new("responses") { Responses = responses };
    }

    internal void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("type", this.Type);
        if (this.Responses is not null)
        {
            writer.WritePropertyName("responses");
            this.Responses.WriteJson(writer);
        }

        if (this.AcknowledgementDelayMs is { } delay)
        {
            writer.WriteNumber("acknowledgement_delay_ms", delay);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// Configuration for OpenAI or Foundry-managed Responses delegation within a Live session.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveResponsesDelegationConfig
{
    /// <summary>
    /// Initializes a new instance of <see cref="LiveResponsesDelegationConfig"/>.
    /// </summary>
    /// <param name="model">The Responses model ID or Foundry deployment name (for example <c>gpt-6-luna</c>).</param>
    public LiveResponsesDelegationConfig(string model)
    {
        this.Model = Throw.IfNullOrWhitespace(model);
    }

    /// <summary>Gets or sets the backend Responses model ID or deployment name.</summary>
    public string Model { get; set; }

    /// <summary>Gets or sets backend instructions separate from the Live voice prompt.</summary>
    public string? Instructions { get; set; }

    /// <summary>Gets or sets whether up to 15 seconds of the latest caller audio is sent with each delegated request.</summary>
    public bool? IncludeInputAudio { get; set; }

    /// <summary>Gets or sets the maximum output tokens for each delegated response.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>Gets or sets whether parallel tool calls are enabled on the delegated backend.</summary>
    public bool? ParallelToolCalls { get; set; }

    /// <summary>Gets or sets the optional service tier (such as <c>priority</c>).</summary>
    public string? ServiceTier { get; set; }

    /// <summary>Gets or sets optional raw JSON tool definitions for the Responses backend.</summary>
    public IList<JsonElement>? Tools { get; set; }

    /// <summary>Gets or sets optional tool choice (<c>auto</c>, <c>required</c>, <c>none</c>).</summary>
    public string? ToolChoice { get; set; }

    /// <summary>Gets additional raw JSON properties to merge into the serialized <c>responses</c> object.</summary>
    public IDictionary<string, JsonElement> AdditionalProperties { get; } = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    internal void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("model", this.Model);

        if (this.Instructions is not null)
        {
            writer.WriteString("instructions", this.Instructions);
        }

        if (this.IncludeInputAudio is { } includeAudio)
        {
            writer.WriteBoolean("include_input_audio", includeAudio);
        }

        if (this.MaxOutputTokens is { } maxTokens)
        {
            writer.WriteNumber("max_output_tokens", maxTokens);
        }

        if (this.ParallelToolCalls is { } parallel)
        {
            writer.WriteBoolean("parallel_tool_calls", parallel);
        }

        if (this.ServiceTier is not null)
        {
            writer.WriteString("service_tier", this.ServiceTier);
        }

        if (this.Tools is { Count: > 0 } tools)
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (JsonElement tool in tools)
            {
                tool.WriteTo(writer);
            }

            writer.WriteEndArray();
        }

        if (this.ToolChoice is not null)
        {
            writer.WriteString("tool_choice", this.ToolChoice);
        }

        foreach (KeyValuePair<string, JsonElement> extra in this.AdditionalProperties)
        {
            writer.WritePropertyName(extra.Key);
            extra.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// A text-only initial message seeded into <c>session.input</c> at Live session startup.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveInitialMessage
{
    /// <summary>
    /// Initializes a new instance of <see cref="LiveInitialMessage"/>.
    /// </summary>
    /// <param name="role">Message role (<c>developer</c>, <c>user</c>, or <c>assistant</c>).</param>
    /// <param name="text">Text content of the initial message.</param>
    public LiveInitialMessage(string role, string text)
    {
        this.Role = Throw.IfNullOrWhitespace(role);
        this.Text = Throw.IfNull(text);
    }

    /// <summary>Gets or sets the role (<c>developer</c>, <c>user</c>, or <c>assistant</c>).</summary>
    public string Role { get; set; }

    /// <summary>Gets or sets the message text.</summary>
    public string Text { get; set; }

    internal void WriteJson(Utf8JsonWriter writer)
    {
        string partType = string.Equals(this.Role, "assistant", StringComparison.OrdinalIgnoreCase)
            ? "output_text"
            : "input_text";

        writer.WriteStartObject();
        writer.WriteString("type", "message");
        writer.WriteString("role", this.Role);
        writer.WritePropertyName("content");
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("type", partType);
        writer.WriteString("text", this.Text);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}

/// <summary>
/// Result returned when creating a WebRTC GPT-Live session via <c>POST /live/sessions</c>.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveWebRtcSessionResult
{
    /// <summary>
    /// Initializes a new instance of <see cref="LiveWebRtcSessionResult"/>.
    /// </summary>
    public LiveWebRtcSessionResult(string sessionId, string answerSdp, BinaryData rawJson)
    {
        this.SessionId = Throw.IfNullOrWhitespace(sessionId);
        this.AnswerSdp = Throw.IfNullOrWhitespace(answerSdp);
        this.RawJson = Throw.IfNull(rawJson);
    }

    /// <summary>Gets the opaque Live session identifier (used for sideband attachment).</summary>
    public string SessionId { get; }

    /// <summary>Gets the WebRTC SDP answer returned by the service.</summary>
    public string AnswerSdp { get; }

    /// <summary>Gets the raw JSON payload returned by the service.</summary>
    public BinaryData RawJson { get; }

    internal static LiveWebRtcSessionResult Parse(BinaryData rawJson)
    {
        using JsonDocument doc = JsonDocument.Parse(rawJson);
        JsonElement root = doc.RootElement;

        string? sessionId = root.TryGetProperty("session", out JsonElement sessionElement) &&
            sessionElement.TryGetProperty("id", out JsonElement idElement)
            ? idElement.GetString()
            : null;

        string? answerSdp = root.TryGetProperty("transport", out JsonElement transportElement) &&
            transportElement.TryGetProperty("sdp", out JsonElement sdpElement)
            ? sdpElement.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(answerSdp))
        {
            throw new JsonException($"Invalid Live WebRTC session creation response: {Encoding.UTF8.GetString(rawJson.ToArray())}");
        }

        return new LiveWebRtcSessionResult(sessionId, answerSdp, rawJson);
    }
}
