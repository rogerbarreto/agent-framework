// Copyright (c) Microsoft. All rights reserved.

using System.ClientModel.Primitives;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using Microsoft.Shared.DiagnosticIds;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// Configuration options for <see cref="LiveClient"/> targeting either direct OpenAI (<c>https://api.openai.com/v1</c>)
/// or Microsoft Foundry (<c>https://&lt;resource&gt;.openai.azure.com/openai/v1</c>).
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveClientOptions : ClientPipelineOptions
{
    private static readonly Uri s_defaultOpenAIEndpoint = new("https://api.openai.com/v1");

    /// <summary>
    /// Gets or sets the base service endpoint URI.
    /// </summary>
    /// <remarks>
    /// Defaults to <c>https://api.openai.com/v1</c>. For Microsoft Foundry resources, pass either
    /// <c>https://&lt;resource&gt;.openai.azure.com</c> or <c>https://&lt;resource&gt;.openai.azure.com/openai/v1</c>.
    /// </remarks>
    public Uri? Endpoint { get; set; }

    /// <summary>
    /// Gets or sets the optional <c>OpenAI-Organization</c> header value.
    /// </summary>
    public string? OrganizationId { get; set; }

    /// <summary>
    /// Gets or sets the optional <c>OpenAI-Project</c> header value.
    /// </summary>
    public string? ProjectId { get; set; }

    /// <summary>
    /// Gets or sets an optional application identifier included in the <c>User-Agent</c> header.
    /// </summary>
    public string? UserAgentApplicationId { get; set; }

    /// <summary>
    /// Gets additional request headers applied to both HTTP and WebSocket Live requests.
    /// </summary>
    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional WebSocket connector override used for deterministic unit testing.
    /// </summary>
    internal Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<WebSocket>>? WebSocketConnector { get; set; }

    /// <summary>
    /// Resolves the normalized HTTP base endpoint URI (without a trailing slash).
    /// </summary>
    internal Uri ResolveHttpBaseEndpoint()
        => NormalizeHttpBaseEndpoint(this.Endpoint);

    internal static Uri NormalizeHttpBaseEndpoint(Uri? endpoint)
    {
        if (endpoint is null)
        {
            return s_defaultOpenAIEndpoint;
        }

        UriBuilder builder = new(endpoint)
        {
            Query = string.Empty,
            Fragment = string.Empty,
        };

        // Allow callers to pass ws/wss endpoints as well as http/https.
        if (string.Equals(builder.Scheme, "ws", StringComparison.OrdinalIgnoreCase))
        {
            builder.Scheme = "http";
        }
        else if (string.Equals(builder.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            builder.Scheme = "https";
        }

        string path = builder.Path.TrimEnd('/');

        // Azure OpenAI / Microsoft Foundry resources serve GPT-Live under /openai/v1/live/sessions.
        // If a caller supplies only the root resource host (for example https://<res>.openai.azure.com),
        // append /openai/v1 automatically so both OpenAI and Foundry endpoints behave identically.
        if (string.IsNullOrEmpty(path))
        {
            bool isAzureEndpoint =
                builder.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase) ||
                builder.Host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase);

            path = isAzureEndpoint ? "/openai/v1" : "/v1";
        }

        builder.Path = path;
        return builder.Uri;
    }

    internal static Uri BuildLiveSessionsHttpUri(Uri baseEndpoint)
    {
        Uri normalized = NormalizeHttpBaseEndpoint(baseEndpoint);
        UriBuilder builder = new(normalized);
        string path = builder.Path.TrimEnd('/');
        if (!path.EndsWith("/live/sessions", StringComparison.OrdinalIgnoreCase))
        {
            path += "/live/sessions";
        }

        builder.Path = path;
        return builder.Uri;
    }

    internal static Uri BuildLiveSessionsWebSocketUri(Uri baseEndpoint)
    {
        Uri httpUri = BuildLiveSessionsHttpUri(baseEndpoint);
        return ToWebSocketUri(httpUri);
    }

    internal static Uri BuildSidebandAttachWebSocketUri(Uri baseEndpoint, string sessionId)
    {
        Uri httpSessionsUri = BuildLiveSessionsHttpUri(baseEndpoint);
        UriBuilder builder = new(httpSessionsUri)
        {
            Path = $"{httpSessionsUri.AbsolutePath.TrimEnd('/')}/{Uri.EscapeDataString(sessionId)}/attach",
        };
        return ToWebSocketUri(builder.Uri);
    }

    private static Uri ToWebSocketUri(Uri httpUri)
    {
        UriBuilder builder = new(httpUri);
        if (string.Equals(httpUri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            builder.Scheme = "ws";
        }
        else if (string.Equals(httpUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            builder.Scheme = "wss";
        }

        return builder.Uri;
    }
}
