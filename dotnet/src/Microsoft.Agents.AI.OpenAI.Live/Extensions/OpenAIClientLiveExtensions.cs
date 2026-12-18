// Copyright (c) Microsoft. All rights reserved.

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Agents.AI.OpenAI.Live;
using Microsoft.Shared.DiagnosticIds;
using Microsoft.Shared.Diagnostics;

namespace OpenAI;

/// <summary>
/// Extension methods bridging <see cref="OpenAIClient"/> (OpenAI SDK 2.15) to <see cref="LiveClient"/>.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public static class OpenAIClientLiveExtensions
{
    /// <summary>
    /// Gets an HTTP-capable <see cref="LiveClient"/> that reuses <paramref name="client"/>'s existing
    /// <see cref="OpenAIClient.Pipeline"/> and <see cref="OpenAIClient.Endpoint"/> for WebRTC session creation
    /// (<c>POST /live/sessions</c>).
    /// </summary>
    /// <remarks>
    /// Because <see cref="OpenAIClient"/> in OpenAI 2.15 does not expose its underlying credential outside its HTTP pipeline,
    /// use <see cref="GetLiveClient(OpenAIClient, ApiKeyCredential, LiveClientOptions?)"/> or
    /// <see cref="GetLiveClient(OpenAIClient, AuthenticationPolicy, LiveClientOptions?)"/> when opening primary or sideband WebSockets.
    /// </remarks>
    public static LiveClient GetLiveClient(this OpenAIClient client)
    {
        _ = Throw.IfNull(client);
        return new LiveClient(client.Pipeline, webSocketPipeline: null, client.Endpoint);
    }

    /// <summary>
    /// Gets a full HTTP and WebSocket <see cref="LiveClient"/> inheriting <paramref name="client"/>'s endpoint
    /// and authenticating with <paramref name="credential"/>.
    /// </summary>
    public static LiveClient GetLiveClient(
        this OpenAIClient client,
        ApiKeyCredential credential,
        LiveClientOptions? options = null)
    {
        _ = Throw.IfNull(client);
        _ = Throw.IfNull(credential);

        LiveClientOptions effectiveOptions = CloneWithFallbackEndpoint(options, client.Endpoint);
        return new LiveClient(credential, effectiveOptions);
    }

    /// <summary>
    /// Gets a full HTTP and WebSocket <see cref="LiveClient"/> inheriting <paramref name="client"/>'s endpoint
    /// and authenticating with <paramref name="authenticationPolicy"/> (such as Microsoft Entra ID for Microsoft Foundry).
    /// </summary>
    public static LiveClient GetLiveClient(
        this OpenAIClient client,
        AuthenticationPolicy authenticationPolicy,
        LiveClientOptions? options = null)
    {
        _ = Throw.IfNull(client);
        _ = Throw.IfNull(authenticationPolicy);

        LiveClientOptions effectiveOptions = CloneWithFallbackEndpoint(options, client.Endpoint);
        return new LiveClient(authenticationPolicy, effectiveOptions);
    }

    private static LiveClientOptions CloneWithFallbackEndpoint(LiveClientOptions? options, Uri fallbackEndpoint)
    {
        LiveClientOptions effective = new()
        {
            Endpoint = options?.Endpoint ?? fallbackEndpoint,
            OrganizationId = options?.OrganizationId,
            ProjectId = options?.ProjectId,
            UserAgentApplicationId = options?.UserAgentApplicationId,
            WebSocketConnector = options?.WebSocketConnector,
        };

        if (options is not null)
        {
            foreach (KeyValuePair<string, string> header in options.Headers)
            {
                effective.Headers[header.Key] = header.Value;
            }
        }

        return effective;
    }
}
