using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AxmolHub.Core;

namespace AxmolHub.Agent;

/// <summary>Raised when a Google OAuth session expires (e.g. 7-day reconnect) or is revoked.</summary>
public sealed class GoogleOAuthReauthenticationException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>
/// Loopback OAuth 2.0 + PKCE (with optional RFC 9449 DPoP) sign-in, refresh, and revocation flow for Google.
/// </summary>
public sealed class GoogleOAuthLogin(HttpClient http, Action<string> openBrowser, TimeSpan? timeout = null)
{
    public const string DefaultRevocationEndpoint = "https://oauth2.googleapis.com/revoke";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public async Task<GoogleOAuthTokens> SignInAsync(
        AiProviderOAuth oauth,
        CancellationToken cancellationToken = default)
    {
        if (!GoogleOAuthFeature.IsEnabled || GoogleOAuthFeature.ClientId is not { Length: > 0 } clientId)
            throw new InvalidOperationException("Google OAuth is not enabled in this build.");
        if (!AiProviderOAuth.IsSafeEndpoint(oauth.AuthorizationUrl) || !AiProviderOAuth.IsSafeEndpoint(oauth.TokenUrl))
            throw new InvalidOperationException("Google OAuth endpoints are not configured.");

        var scope = oauth.Scope;
        var clientSecret = GoogleOAuthFeature.ClientSecret;
        var useDpop = oauth.UseDpop;
        var dpopKey = useDpop ? OAuthDpop.CreatePrivateKeyJson() : null;

        var verifier = OAuthPkce.NewCodeVerifier();
        var challenge = OAuthPkce.CodeChallenge(verifier);
        var state = OAuthPkce.NewState();

        var port = LoopbackCallback.FreePort();
        var redirectUri = $"http://127.0.0.1:{port}/callback";

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var authUrl = BuildAuthorizationUrl(oauth.AuthorizationUrl!, clientId, redirectUri, scope, challenge, state);
        string code;
        try
        {
            openBrowser(authUrl);
            code = await WaitForCodeAsync(listener, state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            listener.Stop();
        }
        return await ExchangeCodeAsync(
            http,
            new Uri(oauth.TokenUrl!, UriKind.Absolute),
            clientId,
            clientSecret,
            code,
            verifier,
            redirectUri,
            dpopKey,
            cancellationToken).ConfigureAwait(false);
    }

    public static string BuildAuthorizationUrl(
        string authorizationEndpoint,
        string clientId,
        string redirectUri,
        string scope,
        string codeChallenge,
        string state)
    {
        var query = new List<string>
        {
            "response_type=code",
            "client_id=" + Uri.EscapeDataString(clientId),
            "redirect_uri=" + Uri.EscapeDataString(redirectUri),
            "scope=" + Uri.EscapeDataString(scope),
            "code_challenge=" + Uri.EscapeDataString(codeChallenge),
            "code_challenge_method=S256",
            "state=" + Uri.EscapeDataString(state),
            "access_type=offline",
            "prompt=consent",
        };
        var separator = authorizationEndpoint.Contains('?') ? "&" : "?";
        return authorizationEndpoint + separator + string.Join("&", query);
    }

    private static Task<GoogleOAuthTokens> ExchangeCodeAsync(
        HttpClient http,
        Uri tokenEndpoint,
        string clientId,
        string? clientSecret,
        string code,
        string codeVerifier,
        string redirectUri,
        string? dpopPrivateKeyJson,
        CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
            form["client_secret"] = clientSecret;

        return SendTokenRequestAsync(http, tokenEndpoint, form, dpopPrivateKeyJson, previous: null, cancellationToken);
    }

    public static Task<GoogleOAuthTokens> RefreshAsync(
        HttpClient http,
        Uri tokenEndpoint,
        string clientId,
        string? clientSecret,
        GoogleOAuthTokens previous,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(previous.RefreshToken))
            throw new GoogleOAuthReauthenticationException("Google OAuth session cannot be refreshed. Sign in again.");

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = previous.RefreshToken,
            ["client_id"] = clientId,
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
            form["client_secret"] = clientSecret;

        return SendTokenRequestAsync(http, tokenEndpoint, form, previous.DpopPrivateKeyJson, previous, cancellationToken);
    }

    public static async Task<bool> RevokeAsync(
        HttpClient http,
        GoogleOAuthTokens tokens,
        CancellationToken cancellationToken = default)
    {
        var token = !string.IsNullOrWhiteSpace(tokens.RefreshToken) ? tokens.RefreshToken : tokens.AccessToken;
        if (string.IsNullOrWhiteSpace(token)) return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, DefaultRevocationEndpoint)
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("token", token)]),
            };
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            return false;
        }
    }

    private static async Task<GoogleOAuthTokens> SendTokenRequestAsync(
        HttpClient http,
        Uri tokenEndpoint,
        Dictionary<string, string> form,
        string? dpopPrivateKeyJson,
        GoogleOAuthTokens? previous,
        CancellationToken cancellationToken)
    {
        // Google's token endpoint derives the authorization-code exchange DPoP jti from SHA-256(code);
        // refresh requests use a fresh random jti per attempt.
        string? derivedJti = !string.IsNullOrWhiteSpace(dpopPrivateKeyJson)
            && form.TryGetValue("code", out var authCode)
            && !string.IsNullOrWhiteSpace(authCode)
                ? OAuthPkce.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(authCode)))
                : null;

        string? nonce = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form),
            };
            if (!string.IsNullOrWhiteSpace(dpopPrivateKeyJson))
            {
                var proof = OAuthDpop.CreateProof(dpopPrivateKeyJson, "POST", tokenEndpoint, nonce: nonce, jti: derivedJti);
                request.Headers.TryAddWithoutValidation("DPoP", proof);
            }

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var (oauthError, oauthDescription) = ReadOAuthError(body);
                if (attempt == 0
                    && !string.IsNullOrWhiteSpace(dpopPrivateKeyJson)
                    && response.Headers.TryGetValues("DPoP-Nonce", out var nonces)
                    && nonces.FirstOrDefault() is { Length: > 0 } serverNonce
                    && string.Equals(oauthError, "use_dpop_nonce", StringComparison.OrdinalIgnoreCase))
                {
                    nonce = serverNonce;
                    continue;
                }

                if (string.Equals(oauthError, "invalid_grant", StringComparison.OrdinalIgnoreCase)
                    || (previous is not null && string.Equals(oauthError, "invalid_dpop_proof", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new GoogleOAuthReauthenticationException(
                        "Google OAuth authorization expired or was revoked. Please sign in again.");
                }

                var detail = "";
                if (!string.IsNullOrWhiteSpace(oauthError))
                {
                    detail = $": {oauthError}";
                    if (!string.IsNullOrWhiteSpace(oauthDescription))
                    {
                        var clean = oauthDescription.Replace('\r', ' ').Replace('\n', ' ').Trim();
                        if (clean.Length > 160) clean = clean[..160];
                        detail += $" - {clean}";
                    }
                }
                throw new InvalidOperationException($"Google OAuth token exchange failed (HTTP {(int)response.StatusCode}{detail}).");
            }

            return ParseTokenResponse(body, dpopPrivateKeyJson, previous);
        }

        throw new InvalidOperationException("Google OAuth token exchange failed after DPoP nonce retry.");
    }

    private static (string? Error, string? Description) ReadOAuthError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var desc = root.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            return (error, desc);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    internal static GoogleOAuthTokens ParseTokenResponse(
        string json,
        string? dpopPrivateKeyJson,
        GoogleOAuthTokens? previous)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new InvalidOperationException("Google OAuth token response did not include an access_token.");

        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        if (string.IsNullOrWhiteSpace(refreshToken))
            refreshToken = previous?.RefreshToken;

        var expiresIn = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var seconds) && seconds > 0
            ? seconds
            : 3600;
        var scope = root.TryGetProperty("scope", out var sc) ? sc.GetString() : previous?.Scope;
        var tokenType = root.TryGetProperty("token_type", out var tt) && tt.GetString() is { Length: > 0 } rawType
            ? rawType
            : (!string.IsNullOrWhiteSpace(dpopPrivateKeyJson) ? "DPoP" : "Bearer");

        var (email, subject) = TryReadIdTokenClaims(root.TryGetProperty("id_token", out var idt) ? idt.GetString() : null);
        return new GoogleOAuthTokens(
            AccessToken: accessToken,
            RefreshToken: refreshToken,
            ExpiresAt: DateTimeOffset.UtcNow.AddSeconds(expiresIn),
            Email: email ?? previous?.Email,
            Subject: subject ?? previous?.Subject,
            Scope: scope,
            DpopPrivateKeyJson: dpopPrivateKeyJson,
            TokenType: tokenType);
    }

    private static (string? Email, string? Subject) TryReadIdTokenClaims(string? idToken)
    {
        if (string.IsNullOrWhiteSpace(idToken)) return (null, null);
        var parts = idToken.Split('.');
        if (parts.Length < 2) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(OAuthPkce.FromBase64Url(parts[1]));
            var email = doc.RootElement.TryGetProperty("email", out var em) ? em.GetString() : null;
            var sub = doc.RootElement.TryGetProperty("sub", out var su) ? su.GetString() : null;
            return (email, sub);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return (null, null);
        }
    }

    private async Task<string> WaitForCodeAsync(HttpListener listener, string expectedState, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + _timeout;
        while (true)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("The sign-in was not completed in time.");

            var context = await LoopbackCallback.AcceptAsync(listener, remaining, cancellationToken).ConfigureAwait(false);
            var url = context.Request.Url;
            if (context.Request.HttpMethod != "GET" || url is null || !string.Equals(url.AbsolutePath, "/callback", StringComparison.Ordinal))
            {
                await LoopbackCallback.AnswerAsync(context.Response, 404, "Not found.").ConfigureAwait(false);
                continue;
            }

            var outcome = BrowserKeyOAuthFlow.ReadCallback(url.Query, expectedState);
            switch (outcome.State)
            {
                case CallbackState.StateMismatch:
                    await LoopbackCallback.AnswerAsync(context.Response, 400, "State mismatch. Please retry sign-in from Axmol Hub.").ConfigureAwait(false);
                    continue;
                case CallbackState.Declined:
                    await LoopbackCallback.AnswerAsync(context.Response, 400, $"Google sign-in declined ({outcome.Error}).").ConfigureAwait(false);
                    throw new InvalidOperationException($"Google sign-in was declined ({outcome.Error}).");
                case CallbackState.NoCode:
                    await LoopbackCallback.AnswerAsync(context.Response, 400, "Missing authorization code.").ConfigureAwait(false);
                    throw new InvalidOperationException("Google OAuth callback did not include an authorization code.");
                default:
                    await LoopbackCallback.AnswerAsync(context.Response, 200, "Google sign-in received. You can return to Axmol Hub.").ConfigureAwait(false);
                    return outcome.Code!;
            }
        }
    }
}

/// <summary>Thread-safe token accessor that refreshes and persists Google OAuth tokens in <see cref="ISecretStore"/>.</summary>
public sealed class GoogleOAuthTokenSession(
    ModelProvider provider,
    ProviderCredential credential,
    ISecretStore secrets,
    HttpClient? http = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<GoogleOAuthTokens> GetAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        GoogleOAuthTokens current;
        string snapshot;
        lock (credential)
        {
            EnsureSelected();
            (current, snapshot) = ReadCurrent();
        }
        if (!forceRefresh && !current.IsExpired(DateTimeOffset.UtcNow))
            return current;

        var observed = snapshot;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (credential)
            {
                EnsureSelected();
                (current, snapshot) = ReadCurrent();
            }
            if ((!forceRefresh || !string.Equals(snapshot, observed, StringComparison.Ordinal))
                && !current.IsExpired(DateTimeOffset.UtcNow))
                return current;

            GoogleOAuthTokens refreshed;
            try
            {
                refreshed = await RefreshViaHttpAsync(provider, current, http, cancellationToken).ConfigureAwait(false);
            }
            catch (GoogleOAuthReauthenticationException)
            {
                lock (credential)
                {
                    EnsureSelected();
                    if (string.Equals(credential.Secret, snapshot, StringComparison.Ordinal)
                        && string.Equals(secrets.ReadPersisted(credential.Id), snapshot, StringComparison.Ordinal))
                    {
                        secrets.Delete(credential.Id);
                        credential.Secret = null;
                    }
                }
                throw;
            }
            var encoded = refreshed.Encode();
            lock (credential)
            {
                EnsureSelected();
                if (!string.Equals(credential.Secret, snapshot, StringComparison.Ordinal))
                    throw new InvalidOperationException("The Google OAuth credential changed during refresh. Retry the request.");
                secrets.Write(credential.Id, encoded);
                credential.Secret = encoded;
            }
            return refreshed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EnsureSelected()
    {
        if (!ReferenceEquals(provider.Credential, credential)
            || !string.Equals(credential.AuthKind, GoogleOAuthTokens.AuthKind, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The Google OAuth credential changed. Retry the request.");
        }
    }

    private (GoogleOAuthTokens Tokens, string Snapshot) ReadCurrent()
    {
        if (credential.Secret is null)
            credential.Secret = secrets.Read(credential.Id);
        var secret = credential.Secret;
        if (string.IsNullOrWhiteSpace(secret))
            throw new GoogleOAuthReauthenticationException("Google OAuth credential is missing. Sign in again.");
        return (GoogleOAuthTokens.Decode(secret), secret);
    }

    private static async Task<GoogleOAuthTokens> RefreshViaHttpAsync(
        ModelProvider provider,
        GoogleOAuthTokens previous,
        HttpClient? injectedHttp,
        CancellationToken cancellationToken)
    {
        if (GoogleOAuthFeature.ClientId is not { Length: > 0 } clientId)
            throw new InvalidOperationException("Google OAuth client ID is not configured.");
        var tokenUrl = provider.OAuth?.TokenUrl;
        if (!AiProviderOAuth.IsSafeEndpoint(tokenUrl))
            throw new InvalidOperationException("Google OAuth token endpoint is not configured.");

        using var owned = injectedHttp is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) }
            : null;
        return await GoogleOAuthLogin.RefreshAsync(
            injectedHttp ?? owned!,
            new Uri(tokenUrl!, UriKind.Absolute),
            clientId,
            GoogleOAuthFeature.ClientSecret,
            previous,
            cancellationToken).ConfigureAwait(false);
    }
}
