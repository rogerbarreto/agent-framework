// Copyright (c) Microsoft. All rights reserved.

// Demonstrates OpenAI / Microsoft Foundry GPT-Live (gpt-live-1.2) over WebRTC (audio + optional H.264 video)
// bridged via a server-side sideband WebSocket to an Agent Framework AIAgent using Client delegation.

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading.Channels;
using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.OpenAI.Live;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
WebApplication app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

string? apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
string? configuredEndpoint = Environment.GetEnvironmentVariable("OPENAI_LIVE_ENDPOINT");
string endpointStr = !string.IsNullOrWhiteSpace(configuredEndpoint)
    ? configuredEndpoint
    : !string.IsNullOrWhiteSpace(apiKey)
        ? "https://api.openai.com/v1"
        : throw new InvalidOperationException(
            "Set OPENAI_LIVE_ENDPOINT (for example https://<your-resource>.openai.azure.com/openai/v1) " +
            "or set OPENAI_API_KEY to target https://api.openai.com/v1.");
string liveDeployment = Environment.GetEnvironmentVariable("OPENAI_LIVE_DEPLOYMENT") ?? "gpt-live-1.2";
string delegationDeployment = Environment.GetEnvironmentVariable("OPENAI_DELEGATION_DEPLOYMENT") ?? "gpt-6-luna";

Uri endpoint = new(endpointStr);
bool useApiKey = !string.IsNullOrWhiteSpace(apiKey);

// Construct authentication policy once so both LiveClient (HTTP + Sideband WS) and ResponsesClient share it.
AuthenticationPolicy authPolicy = useApiKey
    ? ApiKeyAuthenticationPolicy.CreateBearerAuthorizationPolicy(new ApiKeyCredential(apiKey!))
    : new EntraBearerAuthPolicy(new DefaultAzureCredential(), "https://cognitiveservices.azure.com/.default");

LiveClient liveClient = new(authPolicy, new LiveClientOptions { Endpoint = endpoint });

// Build the delegated Agent Framework AIAgent backed by Responses API (for example gpt-6-luna on Foundry)
// with local AIFunction tools that execute privately on the server.
OpenAIClient openAIClient = new(authPolicy, new OpenAIClientOptions { Endpoint = endpoint });
AIAgent delegatedAgent = openAIClient
    .GetResponsesClient()
    .AsAIAgent(
        model: delegationDeployment,
        name: "LiveBackendAgent",
        instructions: "You are a concise backend specialist supporting a real-time voice assistant. " +
            "Use your tools to answer order lookups and time checks accurately. Return short, natural spoken answers.",
        tools:
        [
            AIFunctionFactory.Create(LookupOrderStatus),
            AIFunctionFactory.Create(GetCurrentUtcTime),
        ]);

ConcurrentDictionary<string, Channel<string>> sessionLogChannels = new(StringComparer.Ordinal);

app.MapGet("/api/live/config", () => Results.Ok(new
{
    endpoint = liveClient.Endpoint.ToString(),
    liveDeployment,
    delegationDeployment,
    authMode = useApiKey ? "API Key" : "Microsoft Entra ID (DefaultAzureCredential)",
}));

app.MapPost("/api/live/session", async (WebRtcOfferRequest offer, ILoggerFactory loggerFactory, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(offer.Sdp))
    {
        return Results.BadRequest(new { error = "An SDP offer is required." });
    }

    LiveSessionConfig sessionConfig = new(liveDeployment)
    {
        Instructions =
            "You are a friendly, concise real-time voice and camera assistant. " +
            "Answer general conversation and questions about what the caller shows on camera directly. " +
            "Delegate requests that need order status lookups or exact current UTC time to the backend.",
        Audio = new LiveAudioConfig
        {
            Output = new LiveAudioOutputConfig(string.IsNullOrWhiteSpace(offer.Voice) ? "marin" : offer.Voice),
        },
        Delegation = LiveDelegationConfig.Client(),
    };

    LiveWebRtcSessionResult created = await liveClient.CreateWebRtcSessionAsync(sessionConfig, offer.Sdp, ct);

    Channel<string> logChannel = sessionLogChannels.GetOrAdd(
        created.SessionId,
        _ => Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = false }));

    ILogger bridgeLogger = loggerFactory.CreateLogger("LiveAgentBridge");

    // Attach a sideband WebSocket in the background so Agent Framework handles client delegations
    // while audio and video stay directly on the browser's WebRTC media tracks.
    _ = Task.Run(async () =>
    {
        try
        {
            PublishLog(logChannel, $"Attaching sideband to session {created.SessionId}...");
            await using LiveSessionConnection sideband = await liveClient.AttachSidebandAsync(created.SessionId, app.Lifetime.ApplicationStopping);
            PublishLog(logChannel, $"Sideband attached. Delegating tasks to AIAgent ({delegationDeployment}).");

            LiveAgentDelegationBridge bridge = new(
                sideband,
                delegatedAgent,
                options: new LiveAgentDelegationBridgeOptions
                {
                    Logger = bridgeLogger,
                    OnEventObserved = (evt, _) =>
                    {
                        string summary = evt switch
                        {
                            LiveDelegationCreatedEvent d => $"[AF Bridge] Delegation {d.DelegationId} triggered (target={d.Target}) -> invoking AIAgent...",
                            LiveContextAppendedEvent a => $"[AF Bridge] Context accepted ({a.EventType})",
                            LiveErrorEvent e => $"[Live Error] {e.Code}: {e.Message}",
                            LiveSessionClosedEvent c => $"[Live] Session closed (reason={c.Reason})",
                            _ => string.Empty,
                        };
                        if (!string.IsNullOrEmpty(summary))
                        {
                            PublishLog(logChannel, summary);
                        }

                        return ValueTask.CompletedTask;
                    },
                    OnDelegationError = (d, ex, _) =>
                    {
                        PublishLog(logChannel, $"[AF Bridge Error] Delegation {d.DelegationId}: {ex.Message}");
                        return ValueTask.CompletedTask;
                    },
                });

            await bridge.RunAsync(app.Lifetime.ApplicationStopping);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            bridgeLogger.LogError(ex, "Sideband bridge ended with error for session {SessionId}.", created.SessionId);
            PublishLog(logChannel, $"[Sideband Error] {ex.Message}");
        }
        finally
        {
            logChannel.Writer.TryComplete();
            sessionLogChannels.TryRemove(created.SessionId, out _);
        }
    }, app.Lifetime.ApplicationStopping);

    return Results.Ok(new
    {
        sessionId = created.SessionId,
        answerSdp = created.AnswerSdp,
    });
});

app.MapGet("/api/live/sessions/{sessionId}/events", async (string sessionId, HttpContext context, CancellationToken ct) =>
{
    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";

    if (!sessionLogChannels.TryGetValue(sessionId, out Channel<string>? channel))
    {
        await context.Response.WriteAsync("data: Sideband stream closed.\n\n", ct);
        return;
    }

    await foreach (string line in channel.Reader.ReadAllAsync(ct))
    {
        string payload = JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow, message = line });
        await context.Response.WriteAsync($"data: {payload}\n\n", ct);
        await context.Response.Body.FlushAsync(ct);
    }
});

Console.WriteLine($"OpenAI Live WebRTC + Agent Framework sample listening on {string.Join(", ", app.Urls.Count > 0 ? app.Urls : ["http://localhost:5000"])}");
Console.WriteLine($"  Endpoint:   {liveClient.Endpoint}");
Console.WriteLine($"  Live model: {liveDeployment}");
Console.WriteLine($"  AF backend: {delegationDeployment}");
Console.WriteLine($"  Auth mode:  {(useApiKey ? "API Key" : "Microsoft Entra ID (DefaultAzureCredential)")}");

app.Run();

[Description("Looks up the live shipping status and ETA of a customer order by order ID.")]
static string LookupOrderStatus([Description("Order number, such as 42 or 1001.")] string orderId) =>
    orderId.Trim() switch
    {
        "42" => "Order 42 is out for delivery via express courier and arrives today by 5:00 PM.",
        "1001" => "Order 1001 is packed at the warehouse and ships tomorrow morning.",
        _ => $"Order {orderId} was found in processing and is scheduled to ship within 2 business days.",
    };

[Description("Returns the exact current UTC date and time.")]
static string GetCurrentUtcTime() => DateTimeOffset.UtcNow.ToString("O");

static void PublishLog(Channel<string> channel, string message) => channel.Writer.TryWrite(message);

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized from JSON by ASP.NET Core Minimal APIs.")]
internal sealed record WebRtcOfferRequest(string Sdp, string? Voice = null);

internal sealed class EntraBearerAuthPolicy(TokenCredential credential, string scope) : AuthenticationPolicy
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
