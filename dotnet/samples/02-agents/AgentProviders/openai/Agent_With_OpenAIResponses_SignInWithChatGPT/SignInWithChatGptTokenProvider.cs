// Copyright (c) Microsoft. All rights reserved.

// WARNING: FOR DEMONSTRATION PURPOSES ONLY. DO NOT USE AS-IS IN PRODUCTION.
// This minimal prototype omits production security hardening (including OS-backed credential encryption,
// multi-account isolation, CSP/origin hardening, and full error recovery). Use only as a starting reference
// alongside OpenAI's official SIWC docs and openai/sign-in-with-chatgpt-devkit.

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Agent_With_OpenAIResponses_SignInWithChatGPT;

/// <summary>
/// Options for <see cref="SignInWithChatGptTokenProvider"/>.
/// Mirrors the local open-source flow in <c>openai/sign-in-with-chatgpt-devkit</c>.
/// </summary>
internal sealed class SignInWithChatGptOptions
{
    /// <summary>Human-readable app name shown to the user during first-time dynamic client registration.</summary>
    public string AppName { get; init; } = "MAF SIWC Sample";

    /// <summary>IPv4 loopback callback port (<c>127.0.0.1</c>). Use <c>0</c> to select any free port.</summary>
    public int RedirectPort { get; init; } = 1455;

    /// <summary>
    /// Whether to include <c>ext_agent_host_id</c> in the authorization URL.
    /// Defaults to <see langword="false"/> to match <c>openai/sign-in-with-chatgpt-devkit</c>
    /// (some OpenAI deployments time out when it is included; enable via <c>--send-host-id</c> if needed).
    /// </summary>
    public bool SendHostId { get; init; }

    /// <summary>Directory used to persist the host ID, issued client ID, and cached OAuth tokens.</summary>
    public string StorageDirectory { get; init; } = Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
        "maf-siwc-sample");

    /// <summary>Optional hook to override how the system browser is launched.</summary>
    public Action<string>? OpenBrowser { get; init; }
}

/// <summary>
/// Minimal <see cref="AuthenticationTokenProvider"/> implementing OpenAI's Sign in with ChatGPT (SIWC)
/// open-source browser OAuth 2.0 + PKCE flow with dynamic client registration and rotating token refresh.
/// </summary>
/// <remarks>
/// Reference prototype: tokens are stored as plain JSON under <see cref="SignInWithChatGptOptions.StorageDirectory"/>.
/// A production desktop/CLI app MUST encrypt persisted tokens using an OS-backed secret store (such as Windows DPAPI,
/// macOS Keychain, or libsecret), as <c>openai/sign-in-with-chatgpt-devkit</c> requires via <c>CredentialEncryption</c>.
/// </remarks>
internal sealed class SignInWithChatGptTokenProvider : AuthenticationTokenProvider, IDisposable
{
    public const string Issuer = "https://auth.openai.com";
    public const string Resource = "https://api.openai.com/v1";
    private const string DynamicClientId = "dynamic_agent_client";
    private const string CallbackPath = "/auth/callback";
    private const string PlanUsageScope = "chatgpt.tokens.use.direct";
    private const string RequestedScopes = $"openid profile email offline_access resource.invoke {PlanUsageScope}";
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);
    private static readonly Regex ClientIdPattern = new("^[a-zA-Z0-9_-]{1,200}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly SignInWithChatGptOptions _options;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly string _credentialsPath;
    private readonly string _hostPath;
    private OidcDiscoveryDocument? _discovery;
    private JsonWebKeySet? _jwks;
    private StoredState? _state;

    public SignInWithChatGptTokenProvider(SignInWithChatGptOptions? options = null, HttpClient? httpClient = null)
    {
        this._options = options ?? new SignInWithChatGptOptions();
        this._httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        this._credentialsPath = Path.Combine(this._options.StorageDirectory, "credentials.json");
        this._hostPath = Path.Combine(this._options.StorageDirectory, "host.json");
    }

    public string? SignedInEmail => this._state?.Email;
    public string? IssuedClientId => this._state?.ClientId;

    public override GetTokenOptions? CreateTokenOptions(IReadOnlyDictionary<string, object> properties) =>
        new(properties);

    public override AuthenticationToken GetToken(GetTokenOptions options, CancellationToken cancellationToken) =>
        this.GetTokenAsync(options, cancellationToken).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<AuthenticationToken> GetTokenAsync(GetTokenOptions options, CancellationToken cancellationToken)
    {
        var token = await this.EnsureValidAccessTokenAsync(forceReconsent: false, cancellationToken).ConfigureAwait(false);
        var refreshOn = token.ExpiresAt - RefreshMargin;
        return new AuthenticationToken(token.AccessToken, "Bearer", token.ExpiresAt, refreshOn);
    }

    /// <summary>Ensures the user is authenticated and authorized for ChatGPT plan usage.</summary>
    public async Task SignInAsync(bool forceReconsent = false, CancellationToken cancellationToken = default)
    {
        _ = await this.EnsureValidAccessTokenAsync(forceReconsent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists models available to the signed-in ChatGPT subscription account.</summary>
    public async Task<IReadOnlyList<ChatGptModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var token = await this.EnsureValidAccessTokenAsync(forceReconsent: false, cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Resource}/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await this._httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GET /v1/models failed with HTTP {(int)response.StatusCode}: {body}");
        }

        using var doc = JsonDocument.Parse(body);
        var result = new List<ChatGptModelInfo>();
        if (doc.RootElement.TryGetProperty("models", out var modelsElement) && modelsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in modelsElement.EnumerateArray())
            {
                var visibility = item.TryGetProperty("visibility", out var v) ? v.GetString() : null;
                if (!string.Equals(visibility, "list", StringComparison.Ordinal))
                {
                    continue;
                }

                var slug = item.TryGetProperty("slug", out var s) ? s.GetString() : null;
                var displayName = item.TryGetProperty("display_name", out var d) ? d.GetString() : slug;
                if (!string.IsNullOrWhiteSpace(slug))
                {
                    result.Add(new ChatGptModelInfo(slug, displayName ?? slug));
                }
            }
        }

        return result;
    }

    /// <summary>Revokes the refresh token remotely and clears local tokens while keeping the client registration.</summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await this._tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = this.LoadState();
            if (state is null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(state.RefreshToken) && !string.IsNullOrEmpty(state.ClientId))
            {
                var discovery = await this.GetDiscoveryAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(discovery.RevocationEndpoint))
                {
                    using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["token"] = state.RefreshToken,
                        ["token_type_hint"] = "refresh_token",
                        ["client_id"] = state.ClientId,
                    });
                    using var response = await this._httpClient.PostAsync(new Uri(discovery.RevocationEndpoint), form, cancellationToken).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        Console.Error.WriteLine($"Warning: Remote revocation returned HTTP {(int)response.StatusCode}. You can also disconnect this app in ChatGPT Settings.");
                    }
                }
            }

            // Retain ClientId, Subject, and Email so signing back in reuses the same OpenAI client registration.
            state = state with
            {
                AccessToken = null,
                RefreshToken = null,
                IdToken = null,
                ExpiresAt = null,
                Scopes = [],
            };
            this.SaveState(state);
        }
        finally
        {
            this._tokenLock.Release();
        }
    }

    /// <summary>Deletes all cached registration and credential files so the next run registers from scratch.</summary>
    public void ResetLocalState()
    {
        this._state = null;
        if (File.Exists(this._credentialsPath))
        {
            File.Delete(this._credentialsPath);
        }
    }

    public void Dispose()
    {
        this._tokenLock.Dispose();
        this._httpClient.Dispose();
    }

    private async Task<(string AccessToken, DateTimeOffset ExpiresAt)> EnsureValidAccessTokenAsync(
        bool forceReconsent,
        CancellationToken cancellationToken)
    {
        // Serialize token refresh and sign-in: SIWC refresh tokens are single-use rotating tokens,
        // so concurrent callers must never race with the same refresh token.
        await this._tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = this.LoadState();

            if (!forceReconsent &&
                state is { AccessToken: not null, ExpiresAt: not null } &&
                state.Scopes.Contains(PlanUsageScope, StringComparer.Ordinal) &&
                state.ExpiresAt.Value - RefreshMargin > DateTimeOffset.UtcNow)
            {
                return (state.AccessToken, state.ExpiresAt.Value);
            }

            if (!forceReconsent && state is { ClientId: not null, RefreshToken: not null })
            {
                var refreshed = await this.TryRefreshAsync(state, cancellationToken).ConfigureAwait(false);
                if (refreshed is { AccessToken: not null, ExpiresAt: not null } &&
                    refreshed.Scopes.Contains(PlanUsageScope, StringComparer.Ordinal))
                {
                    return (refreshed.AccessToken, refreshed.ExpiresAt.Value);
                }
            }

            var signedIn = await this.AuthorizeInteractivelyAsync(state, forceReconsent, cancellationToken).ConfigureAwait(false);
            if (!signedIn.Scopes.Contains(PlanUsageScope, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Signed in as {signedIn.Email ?? signedIn.Subject}, but ChatGPT plan usage permission ('{PlanUsageScope}') was not granted. " +
                    "Re-run with --reconsent to grant plan usage.");
            }

            return (signedIn.AccessToken!, signedIn.ExpiresAt!.Value);
        }
        finally
        {
            this._tokenLock.Release();
        }
    }

    private async Task<StoredState> AuthorizeInteractivelyAsync(
        StoredState? previous,
        bool forceReconsent,
        CancellationToken cancellationToken)
    {
        var discovery = await this.GetDiscoveryAsync(cancellationToken).ConfigureAwait(false);
        var hostId = this.LoadOrCreateHostId();

        var stateValue = CreateRandomBase64Url(32);
        var nonce = CreateRandomBase64Url(32);
        var codeVerifier = CreateRandomBase64Url(32);
        var codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

        // Bind a raw TCP loopback listener on 127.0.0.1 instead of HttpListener so this works on Windows
        // without requiring elevated URLACL registrations.
        using var listener = new TcpListener(IPAddress.Loopback, this._options.RedirectPort);
        listener.Start();
        var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var redirectUri = $"http://127.0.0.1:{boundPort}{CallbackPath}";

        var query = new List<KeyValuePair<string, string>>
        {
            new("client_id", previous?.ClientId ?? DynamicClientId),
            new("response_type", "code"),
            new("redirect_uri", redirectUri),
            new("scope", RequestedScopes),
            new("resource", Resource),
            new("state", stateValue),
            new("nonce", nonce),
            new("code_challenge_method", "S256"),
            new("code_challenge", codeChallenge),
        };

        if (this._options.SendHostId)
        {
            query.Add(new("ext_agent_host_id", hostId));
        }

        if (string.IsNullOrEmpty(previous?.ClientId))
        {
            query.Add(new("agent_name_hint", this._options.AppName));
        }

        if (!string.IsNullOrEmpty(previous?.Email))
        {
            query.Add(new("login_hint", previous.Email));
        }

        if (forceReconsent)
        {
            query.Add(new("prompt", "consent"));
        }

        var authUrl = $"{discovery.AuthorizationEndpoint}?{BuildQueryString(query)}";
        Console.WriteLine($"Opening browser for Sign in with ChatGPT (callback: {redirectUri})...");
        Console.WriteLine($"If the browser does not open automatically, visit:\n{authUrl}\n");

        this.LaunchBrowser(authUrl);

        var callback = await WaitForCallbackAsync(listener, boundPort, stateValue, previous?.ClientId, cancellationToken).ConfigureAwait(false);

        // Persist the issued client_id before exchanging the one-time authorization code so that
        // if code exchange fails, the next attempt reuses the same registration instead of creating a duplicate.
        var pendingState = (previous ?? new StoredState()) with { ClientId = callback.ClientId, HostId = hostId };
        this.SaveState(pendingState);

        var tokenPayload = await this.PostTokenRequestAsync(
            discovery.TokenEndpoint,
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = callback.ClientId,
                ["code"] = callback.Code,
                ["code_verifier"] = codeVerifier,
                ["redirect_uri"] = redirectUri,
                ["resource"] = Resource,
            },
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(tokenPayload.IdToken))
        {
            throw new InvalidOperationException("ChatGPT did not return an id_token.");
        }

        var identity = await this.VerifyIdTokenAsync(tokenPayload.IdToken, callback.ClientId, nonce, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(previous?.Subject) && !string.Equals(previous.Subject, identity.Subject, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Sign-in returned a different ChatGPT account than the saved profile. Run with --reset to register a different account.");
        }

        var scopes = ParseScopes(tokenPayload.Scope);
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(tokenPayload.ExpiresIn);
        var updated = new StoredState
        {
            ClientId = callback.ClientId,
            HostId = hostId,
            Subject = identity.Subject,
            Email = identity.Email,
            AccessToken = tokenPayload.AccessToken,
            RefreshToken = tokenPayload.RefreshToken,
            IdToken = tokenPayload.IdToken,
            ExpiresAt = expiresAt,
            Scopes = scopes,
            SavedAt = DateTimeOffset.UtcNow,
        };

        this.SaveState(updated);
        return updated;
    }

    private async Task<StoredState?> TryRefreshAsync(StoredState previous, CancellationToken cancellationToken)
    {
        var discovery = await this.GetDiscoveryAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tokenPayload = await this.PostTokenRequestAsync(
                discovery.TokenEndpoint,
                new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = previous.ClientId!,
                    ["refresh_token"] = previous.RefreshToken!,
                    ["resource"] = Resource,
                },
                cancellationToken).ConfigureAwait(false);

            var subject = previous.Subject;
            var email = previous.Email;
            if (!string.IsNullOrWhiteSpace(tokenPayload.IdToken))
            {
                var identity = await this.VerifyIdTokenAsync(tokenPayload.IdToken, previous.ClientId!, expectedNonce: null, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(previous.Subject) && !string.Equals(previous.Subject, identity.Subject, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Refreshed ChatGPT identity did not match the saved profile.");
                }

                subject = identity.Subject;
                email = identity.Email ?? email;
            }

            var scopes = string.IsNullOrWhiteSpace(tokenPayload.Scope) ? previous.Scopes : ParseScopes(tokenPayload.Scope);
            var updated = previous with
            {
                Subject = subject,
                Email = email,
                AccessToken = tokenPayload.AccessToken,
                RefreshToken = tokenPayload.RefreshToken ?? previous.RefreshToken,
                IdToken = tokenPayload.IdToken ?? previous.IdToken,
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(tokenPayload.ExpiresIn),
                Scopes = scopes,
                SavedAt = DateTimeOffset.UtcNow,
            };

            this.SaveState(updated);
            return updated;
        }
        catch (TokenEndpointException ex) when (IsTerminalRefreshError(ex.ErrorCode))
        {
            Console.WriteLine($"Saved refresh token is no longer usable ({ex.ErrorCode}); starting interactive sign-in...");
            var cleared = previous with { AccessToken = null, RefreshToken = null, ExpiresAt = null };
            this.SaveState(cleared);
            return null;
        }
    }

    private async Task<OidcDiscoveryDocument> GetDiscoveryAsync(CancellationToken cancellationToken)
    {
        if (this._discovery is not null)
        {
            return this._discovery;
        }

        using var response = await this._httpClient.GetAsync(new Uri($"{Issuer}/.well-known/openid-configuration"), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var doc = JsonSerializer.Deserialize<OidcDiscoveryDocument>(json, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize OpenID Connect discovery document.");

        if (!string.Equals(doc.Issuer, Issuer, StringComparison.Ordinal) ||
            !HasExpectedOrigin(doc.AuthorizationEndpoint, Issuer) ||
            !HasExpectedOrigin(doc.TokenEndpoint, Issuer) ||
            !HasExpectedOrigin(doc.JwksUri, Issuer) ||
            (doc.RevocationEndpoint is not null && !HasExpectedOrigin(doc.RevocationEndpoint, Issuer)))
        {
            throw new InvalidOperationException("OpenID Connect discovery endpoints did not match the expected OpenAI issuer origin.");
        }

        this._discovery = doc;
        return doc;
    }

    private async Task<(string Subject, string? Email)> VerifyIdTokenAsync(
        string idToken,
        string expectedClientId,
        string? expectedNonce,
        CancellationToken cancellationToken)
    {
        var discovery = await this.GetDiscoveryAsync(cancellationToken).ConfigureAwait(false);
        var jwks = await this.GetJwksAsync(discovery.JwksUri, forceRefresh: false, cancellationToken).ConfigureAwait(false);

        var result = await ValidateWithKeysAsync(idToken, expectedClientId, jwks).ConfigureAwait(false);
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            // Refresh JWKS once on key rotation before failing verification.
            jwks = await this.GetJwksAsync(discovery.JwksUri, forceRefresh: true, cancellationToken).ConfigureAwait(false);
            result = await ValidateWithKeysAsync(idToken, expectedClientId, jwks).ConfigureAwait(false);
        }

        if (!result.IsValid)
        {
            throw new InvalidOperationException($"ChatGPT ID token validation failed: {result.Exception?.Message}", result.Exception);
        }

        var jwt = (JsonWebToken)result.SecurityToken;
        if (string.IsNullOrWhiteSpace(jwt.Subject))
        {
            throw new InvalidOperationException("ChatGPT ID token is missing required 'sub' claim.");
        }

        if (expectedNonce is not null)
        {
            var actualNonce = jwt.TryGetPayloadValue<string>("nonce", out var n) ? n : null;
            if (!string.Equals(actualNonce, expectedNonce, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("ChatGPT ID token nonce mismatch.");
            }
        }

        if (jwt.TryGetPayloadValue<string>("azp", out var azp) && !string.Equals(azp, expectedClientId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ChatGPT ID token 'azp' claim does not match the issued client_id.");
        }

        var email = jwt.TryGetPayloadValue<string>("email", out var e) ? e : null;
        return (jwt.Subject, email);

        static async Task<TokenValidationResult> ValidateWithKeysAsync(string token, string audience, JsonWebKeySet keys)
        {
            var handler = new JsonWebTokenHandler();
            var parameters = new TokenValidationParameters
            {
                ValidIssuer = Issuer,
                ValidAudience = audience,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                IssuerSigningKeys = keys.GetSigningKeys(),
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateIssuerSigningKey = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(5),
            };
            return await handler.ValidateTokenAsync(token, parameters).ConfigureAwait(false);
        }
    }

    private async Task<JsonWebKeySet> GetJwksAsync(string jwksUri, bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && this._jwks is not null)
        {
            return this._jwks;
        }

        using var response = await this._httpClient.GetAsync(new Uri(jwksUri), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        this._jwks = new JsonWebKeySet(json);
        return this._jwks;
    }

    private async Task<TokenResponse> PostTokenRequestAsync(
        string tokenEndpoint,
        Dictionary<string, string> formFields,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(formFields),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await this._httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? errorCode = null;
            string? errorDescription = null;
            try
            {
                using var errDoc = JsonDocument.Parse(body);
                if (errDoc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
                {
                    errorCode = errProp.GetString();
                }

                if (errDoc.RootElement.TryGetProperty("error_description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
                {
                    errorDescription = descProp.GetString();
                }
            }
            catch (JsonException)
            {
                // Keep raw body below when error payload is not JSON.
            }

            throw new TokenEndpointException(
                (int)response.StatusCode,
                errorCode,
                errorDescription ?? body);
        }

        var tokenResponse = JsonSerializer.Deserialize<TokenResponse>(body, JsonOptions)
            ?? throw new InvalidOperationException("Token endpoint returned an empty response.");

        if (string.IsNullOrWhiteSpace(tokenResponse.AccessToken) ||
            !string.Equals(tokenResponse.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            tokenResponse.ExpiresIn <= 0)
        {
            throw new InvalidOperationException("Token endpoint returned incomplete OAuth credentials.");
        }

        return tokenResponse;
    }

    private static async Task<(string Code, string ClientId)> WaitForCallbackAsync(
        TcpListener listener,
        int port,
        string expectedState,
        string? savedClientId,
        CancellationToken cancellationToken)
    {
        var expectedHost = $"127.0.0.1:{port}";
        var expectedStateBytes = Encoding.UTF8.GetBytes(expectedState);

        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            client.ReceiveTimeout = 10_000;
            client.SendTimeout = 10_000;

            await using var stream = client.GetStream();
            var requestText = await ReadHttpRequestHeadersAsync(stream, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(requestText))
            {
                continue;
            }

            var lines = requestText.Split("\r\n", StringSplitOptions.None);
            var requestLineParts = lines[0].Split(' ');
            if (requestLineParts.Length < 2)
            {
                await WriteHttpResponseAsync(stream, 400, "text/plain", "Bad Request", cancellationToken).ConfigureAwait(false);
                continue;
            }

            var method = requestLineParts[0];
            var rawTarget = requestLineParts[1];
            string? hostHeader = null;
            for (var i = 1; i < lines.Length && lines[i].Length > 0; i++)
            {
                var sep = lines[i].IndexOf(':');
                if (sep > 0 && lines[i][..sep].Trim().Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    hostHeader = lines[i][(sep + 1)..].Trim();
                }
            }

            if (!string.Equals(method, "GET", StringComparison.Ordinal) ||
                !string.Equals(hostHeader, expectedHost, StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate($"http://{expectedHost}{rawTarget}", UriKind.Absolute, out var requestUri) ||
                !string.Equals(requestUri.AbsolutePath, CallbackPath, StringComparison.Ordinal))
            {
                await WriteHttpResponseAsync(stream, 404, "text/plain", "Not Found", cancellationToken).ConfigureAwait(false);
                continue;
            }

            var queryParams = ParseQueryParameters(requestUri.Query);
            if (!queryParams.TryGetValue("state", out var stateValues) ||
                stateValues.Count != 1 ||
                !FixedTimeEqualsUtf8(stateValues[0], expectedStateBytes))
            {
                // Ignore unrelated loopback probes without consuming the pending browser sign-in.
                await WriteHttpResponseAsync(stream, 400, "text/plain", "Invalid sign-in state.", cancellationToken).ConfigureAwait(false);
                continue;
            }

            const string Html = """
                <!doctype html>
                <html lang="en">
                <meta charset="utf-8">
                <title>Return to your app</title>
                <style>body{font:17px system-ui;max-width:32rem;margin:18vh auto;padding:24px;color:#202123}h1{font-size:26px}</style>
                <h1>Return to your app</h1>
                <p>The app is finishing your ChatGPT connection. You can close this tab.</p>
                <script>history.replaceState(null, "", "/auth/complete");</script>
                </html>
                """;
            await WriteHttpResponseAsync(stream, 200, "text/html; charset=utf-8", Html, cancellationToken).ConfigureAwait(false);

            if (queryParams.TryGetValue("error", out var errorValues) && errorValues.Count > 0)
            {
                var desc = queryParams.TryGetValue("error_description", out var descValues) ? descValues.FirstOrDefault() : null;
                throw new InvalidOperationException($"ChatGPT sign-in returned error '{errorValues[0]}'{(desc is null ? string.Empty : $": {desc}")}.");
            }

            var code = queryParams.TryGetValue("code", out var codeValues) && codeValues.Count == 1 ? codeValues[0] : null;
            var returnedClientId = queryParams.TryGetValue("client_id", out var clientIdValues) && clientIdValues.Count == 1
                ? clientIdValues[0]
                : null;
            var resolvedClientId = returnedClientId ?? savedClientId;

            if (string.IsNullOrEmpty(code) ||
                string.IsNullOrEmpty(resolvedClientId) ||
                !ClientIdPattern.IsMatch(resolvedClientId) ||
                string.Equals(resolvedClientId, DynamicClientId, StringComparison.Ordinal) ||
                (savedClientId is not null && returnedClientId is not null && !string.Equals(savedClientId, returnedClientId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("ChatGPT did not complete dynamic client registration cleanly.");
            }

            return (code, resolvedClientId);
        }
    }

    private static async Task<string> ReadHttpRequestHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var sb = new StringBuilder();
        while (sb.Length < 32_768)
        {
            var bytesRead = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                break;
            }

            sb.Append(Encoding.ASCII.GetString(buffer, 0, bytesRead));
            if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        return sb.ToString();
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string contentType,
        string body,
        CancellationToken cancellationToken)
    {
        var reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            _ => "Error",
        };
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private void LaunchBrowser(string url)
    {
        if (this._options.OpenBrowser is not null)
        {
            this._options.OpenBrowser(url);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not launch browser automatically ({ex.Message}). Open the URL printed above manually.");
        }
    }

    private string LoadOrCreateHostId()
    {
        Directory.CreateDirectory(this._options.StorageDirectory);
        if (File.Exists(this._hostPath))
        {
            var saved = JsonSerializer.Deserialize<HostRecord>(File.ReadAllText(this._hostPath), JsonOptions);
            if (!string.IsNullOrWhiteSpace(saved?.ExtAgentHostId))
            {
                return saved.ExtAgentHostId;
            }
        }

        var hostId = $"urn:uuid:{Guid.NewGuid():D}";
        WriteAtomic(this._hostPath, JsonSerializer.Serialize(new HostRecord { ExtAgentHostId = hostId }, JsonOptions));
        return hostId;
    }

    private StoredState? LoadState()
    {
        if (this._state is not null)
        {
            return this._state;
        }

        if (!File.Exists(this._credentialsPath))
        {
            return null;
        }

        this._state = JsonSerializer.Deserialize<StoredState>(File.ReadAllText(this._credentialsPath), JsonOptions);
        return this._state;
    }

    private void SaveState(StoredState state)
    {
        Directory.CreateDirectory(this._options.StorageDirectory);
        this._state = state;
        WriteAtomic(this._credentialsPath, JsonSerializer.Serialize(state, JsonOptions));
    }

    private static void WriteAtomic(string path, string content)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempPath, path, overwrite: true);
    }

    private static bool HasExpectedOrigin(string? url, string expectedOrigin) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
        string.Equals(parsed.GetLeftPart(UriPartial.Authority), expectedOrigin, StringComparison.OrdinalIgnoreCase);

    private static bool IsTerminalRefreshError(string? code) => code is
        "invalid_grant" or
        "invalid_refresh_token" or
        "token_expired" or
        "refresh_token_expired" or
        "refresh_token_invalidated" or
        "refresh_token_reused";

    private static string CreateRandomBase64Url(int byteCount) =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(byteCount));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool FixedTimeEqualsUtf8(string candidate, byte[] expectedBytes)
    {
        var candidateBytes = Encoding.UTF8.GetBytes(candidate);
        return candidateBytes.Length == expectedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(candidateBytes, expectedBytes);
    }

    private static string BuildQueryString(IEnumerable<KeyValuePair<string, string>> parameters) =>
        string.Join("&", parameters.Select(kvp => $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));

    private static Dictionary<string, List<string>> ParseQueryParameters(string query)
    {
        var dict = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
        {
            return dict;
        }

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((idx >= 0 ? pair[..idx] : pair).Replace('+', ' '));
            var value = idx >= 0 ? Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' ')) : string.Empty;
            if (!dict.TryGetValue(key, out var list))
            {
                list = [];
                dict[key] = list;
            }

            list.Add(value);
        }

        return dict;
    }

    private static string[] ParseScopes(string? scopeString) =>
        string.IsNullOrWhiteSpace(scopeString)
            ? []
            : scopeString.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private sealed record HostRecord
    {
        public string ExtAgentHostId { get; init; } = string.Empty;
    }

    private sealed record StoredState
    {
        public string? ClientId { get; init; }
        public string? HostId { get; init; }
        public string? Subject { get; init; }
        public string? Email { get; init; }
        public string? AccessToken { get; init; }
        public string? RefreshToken { get; init; }
        public string? IdToken { get; init; }
        public DateTimeOffset? ExpiresAt { get; init; }
        public string[] Scopes { get; init; } = [];
        public DateTimeOffset? SavedAt { get; init; }
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized by System.Text.Json.")]
    private sealed record OidcDiscoveryDocument
    {
        public string Issuer { get; init; } = string.Empty;
        public string AuthorizationEndpoint { get; init; } = string.Empty;
        public string TokenEndpoint { get; init; } = string.Empty;
        public string JwksUri { get; init; } = string.Empty;
        public string? RevocationEndpoint { get; init; }
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized by System.Text.Json.")]
    private sealed record TokenResponse
    {
        public string AccessToken { get; init; } = string.Empty;
        public string? RefreshToken { get; init; }
        public string? IdToken { get; init; }
        public string TokenType { get; init; } = string.Empty;
        public int ExpiresIn { get; init; }
        public string? Scope { get; init; }
    }

    private sealed class TokenEndpointException(int statusCode, string? errorCode, string message)
        : InvalidOperationException($"Token endpoint failed (HTTP {statusCode}, error={errorCode ?? "unknown"}): {message}")
    {
        public string? ErrorCode { get; } = errorCode;
    }
}

internal sealed record ChatGptModelInfo(string Slug, string DisplayName);
