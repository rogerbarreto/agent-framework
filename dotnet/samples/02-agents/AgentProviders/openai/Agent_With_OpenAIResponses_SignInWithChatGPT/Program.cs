// Copyright (c) Microsoft. All rights reserved.

// WARNING: FOR DEMONSTRATION PURPOSES ONLY. DO NOT USE AS-IS IN PRODUCTION.
// This minimal proof of concept demonstrates how to wire OpenAI's Sign in with ChatGPT (SIWC) open-source OAuth flow
// into OpenAI.Responses.ResponsesClient and Microsoft Agent Framework without framework changes.
// It stores tokens in plain JSON without OS secret-store encryption and omits production security/recovery hardening.

using System.ClientModel.Primitives;
using Agent_With_OpenAIResponses_SignInWithChatGPT;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

#pragma warning disable OPENAI001 // OpenAI ResponsesClient is experimental in OpenAI SDK 2.x
#pragma warning disable MAAI001   // AsIChatClientWithStoredOutputDisabled is experimental in Microsoft.Agents.AI.OpenAI

var modelArg = GetArgValue(args, "--model") ?? System.Environment.GetEnvironmentVariable("SIWC_MODEL");
var promptArg = GetArgValue(args, "--prompt") ?? "Reply with a short greeting and explain in one sentence what OAuth PKCE is.";
var portArg = GetArgValue(args, "--port") ?? System.Environment.GetEnvironmentVariable("SIWC_REDIRECT_PORT");
var redirectPort = int.TryParse(portArg, out var parsedPort) ? parsedPort : 1455;
var sendHostId = args.Contains("--send-host-id", StringComparer.OrdinalIgnoreCase) ||
                 string.Equals(System.Environment.GetEnvironmentVariable("SIWC_SEND_HOST_ID"), "true", StringComparison.OrdinalIgnoreCase);
var forceReconsent = args.Contains("--reconsent", StringComparer.OrdinalIgnoreCase);
var logout = args.Contains("--logout", StringComparer.OrdinalIgnoreCase);
var reset = args.Contains("--reset", StringComparer.OrdinalIgnoreCase);

using var tokenProvider = new SignInWithChatGptTokenProvider(new SignInWithChatGptOptions
{
    AppName = "MAF SIWC Sample",
    RedirectPort = redirectPort,
    SendHostId = sendHostId,
});

if (reset)
{
    tokenProvider.ResetLocalState();
    Console.WriteLine("Cleared cached SIWC registration and tokens.");
    if (logout)
    {
        return;
    }
}

if (logout)
{
    await tokenProvider.DisconnectAsync();
    Console.WriteLine("Disconnected ChatGPT session (client registration retained).");
    return;
}

// 1. Run interactive Sign in with ChatGPT (or reuse/refresh cached credentials).
await tokenProvider.SignInAsync(forceReconsent);
Console.WriteLine($"Authenticated as: {tokenProvider.SignedInEmail ?? "(no email claim)"} (client_id: {tokenProvider.IssuedClientId})");

// 2. Discover models available on the signed-in ChatGPT subscription.
var models = await tokenProvider.ListModelsAsync();
if (models.Count > 0)
{
    Console.WriteLine($"Available ChatGPT models ({models.Count}): {string.Join(", ", models.Take(8).Select(m => m.Slug))}");
}

var selectedModel = modelArg ?? (models.Count > 0 ? models[0].Slug : null) ?? "gpt-5.4-mini";
Console.WriteLine($"Using model: {selectedModel}\n");

// 3. Wire the SIWC AuthenticationTokenProvider into OpenAI's ResponsesClient via BearerTokenPolicy.
//    No changes to Microsoft.Extensions.AI.OpenAI or Microsoft.Agents.AI.OpenAI are required.
var responsesClient = new ResponsesClient(
    new BearerTokenPolicy(tokenProvider, SignInWithChatGptTokenProvider.Resource),
    new ResponsesClientOptions
    {
        Endpoint = new Uri(SignInWithChatGptTokenProvider.Resource),
        RetryPolicy = new ClientRetryPolicy(0), // Surface ChatGPT plan-limit 429s immediately, matching OpenAI's SIWC docs.
    });

// 4. Disable server-side response storage (store: false) and adapt SIWC's streaming/role preview constraints.
IChatClient chatClient = new SiwcResponsesChatClient(
    responsesClient.AsIChatClientWithStoredOutputDisabled(model: selectedModel));

AIAgent agent = chatClient.AsAIAgent(
    instructions: "You are a concise, helpful assistant running through Sign in with ChatGPT.",
    name: "ChatGptSubscriptionAgent");

// 5a. Streaming run
Console.WriteLine("--- Streaming run (agent.RunStreamingAsync) ---");
var session = await agent.CreateSessionAsync();
await foreach (var update in agent.RunStreamingAsync(promptArg, session))
{
    Console.Write(update.Text);
}
Console.WriteLine("\n");

// 5b. Non-streaming follow-up using local AgentSession history (store: false, transparently drained from SSE)
Console.WriteLine("--- Non-streaming multi-turn follow-up (agent.RunAsync) ---");
var followUp = await agent.RunAsync("Summarize your previous answer in 8 words or fewer.", session);
Console.WriteLine(followUp.Text);

static string? GetArgValue(string[] cliArgs, string flag)
{
    for (var i = 0; i < cliArgs.Length - 1; i++)
    {
        if (string.Equals(cliArgs[i], flag, StringComparison.OrdinalIgnoreCase))
        {
            return cliArgs[i + 1];
        }
    }

    return null;
}
