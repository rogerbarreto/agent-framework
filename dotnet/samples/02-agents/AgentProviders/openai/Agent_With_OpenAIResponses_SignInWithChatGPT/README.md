# OpenAI Responses with Sign in with ChatGPT (SIWC) Reference Sample

> **Warning: For demonstration purposes only. Do not use as-is in production.**
> This prototype is a minimal proof of concept created to show how Sign in with ChatGPT (SIWC) can be wired into `OpenAI.Responses.ResponsesClient` and Microsoft Agent Framework without framework changes. It is **not production-ready**: among other simplifications, it stores OAuth tokens in plain JSON on disk without OS secret-store encryption, omits full multi-account and failure-recovery hardening, and targets OpenAI's preview SIWC protocol. Follow OpenAI's [SIWC documentation](https://developers.openai.com/siwc/token-sharing-open-source) and [sign-in-with-chatgpt-devkit](https://github.com/openai/sign-in-with-chatgpt-devkit) security guidance before shipping any real integration.

Minimal self-contained .NET console prototype demonstrating how to authenticate `OpenAI.Responses.ResponsesClient` and Microsoft Agent Framework (`AIAgent`) with a user's ChatGPT subscription using OpenAI's official [Sign in with ChatGPT (SIWC) open-source flow](https://developers.openai.com/siwc/token-sharing-open-source), without modifying `Microsoft.Extensions.AI.OpenAI` or `Microsoft.Agents.AI.OpenAI`.

## What this demonstrates

1. **`SignInWithChatGptTokenProvider`** (`System.ClientModel.AuthenticationTokenProvider`):
   - Mirrors the OAuth flow in [`openai/sign-in-with-chatgpt-devkit`](https://github.com/openai/sign-in-with-chatgpt-devkit) (`packages/local/src/oauth.ts`):
     - OIDC discovery from `https://auth.openai.com/.well-known/openid-configuration`
     - Loopback IPv4 callback (`http://127.0.0.1:<port>/auth/callback`) over `TcpListener` (no Windows URLACL required)
     - Authorization Code + PKCE (`S256`), `state`, `nonce`, and first-time dynamic registration (`client_id=dynamic_agent_client`)
     - RS256 JWKS verification of the returned `id_token` and check for `chatgpt.tokens.use.direct` scope
     - Serialized rotating `refresh_token` renewal
   - Passed directly into `ResponsesClient` via `System.ClientModel.Primitives.BearerTokenPolicy`.
2. **`SiwcResponsesChatClient`** (`DelegatingChatClient`):
   - Paired with MAF's `AsIChatClientWithStoredOutputDisabled(model)` (`store: false`).
   - Transparently drains `GetStreamingResponseAsync` in `GetResponseAsync` so non-streaming `agent.RunAsync(...)` satisfies SIWC's `stream: true` preview requirement.
   - Rewrites `ChatRole.System` input messages to `developer` and clears SIWC-disallowed `ChatOptions`.

## Run

```powershell
dotnet run --tl:off
```

Optional flags:

- `--model <slug>` (or `SIWC_MODEL`): Override the model selected from `GET /v1/models`.
- `--port <port>` (or `SIWC_REDIRECT_PORT`): Loopback callback port (defaults to `1455`; use `0` for any free port).
- `--send-host-id` (or `SIWC_SEND_HOST_ID=true`): Include `ext_agent_host_id` in the authorize URL (off by default to match `openai/sign-in-with-chatgpt-devkit`).
- `--reconsent`: Prompt for consent again (`prompt=consent`) if plan usage was previously declined.
- `--logout`: Revoke the refresh token and clear local tokens (retains the issued `client_id`).
- `--reset`: Delete cached registration and tokens under `%LOCALAPPDATA%\maf-siwc-sample\`.
- `--prompt "<text>"`: Custom prompt for the first turn.

## Security note

This reference prototype stores cached tokens as plain JSON under `%LOCALAPPDATA%\maf-siwc-sample\credentials.json`. Production apps must encrypt persisted credentials with an OS-backed secret store (such as DPAPI on Windows or Keychain on macOS).
