using System.Net;
using System.Net.Http.Headers;
using AxmolHub.Core;

namespace AxmolHub.Agent;

/// <summary>
/// Outbound HTTP handler for Google OAuth Gemini requests: strips <c>x-goog-api-key</c>,
/// injects <c>Authorization: Bearer</c> (or <c>DPoP</c> + proof JWT), and retries once on
/// <c>DPoP-Nonce</c> challenges or expired access tokens (HTTP 401).
/// </summary>
public sealed class GoogleOAuthHttpHandler(
    Func<bool, CancellationToken, Task<GoogleOAuthTokens>> tokenProvider,
    HttpMessageHandler innerHandler,
    bool disposeInnerHandler = true) : DelegatingHandler(innerHandler)
{
    protected override void Dispose(bool disposing)
    {
        // Keep caller-owned transports alive when the HTTP client is disposed.
        if (disposeInnerHandler)
            base.Dispose(disposing);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var tokens = await tokenProvider(false, cancellationToken).ConfigureAwait(false);
        ApplyAuth(request, tokens, nonce: null);

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        string? serverNonce = TryReadNonce(response);

        // Handle RFC 9449 DPoP-Nonce challenge once if the server requests a fresh nonce.
        if (tokens.UsesDpop && serverNonce is { Length: > 0 })
        {
            response.Dispose();
            ApplyAuth(request, tokens, serverNonce);
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return response;
            if (TryReadNonce(response) is { Length: > 0 } updatedNonce)
                serverNonce = updatedNonce;
        }

        // Retry once with a forced token refresh when a refresh token is available.
        if (tokens.HasRefreshToken)
        {
            response.Dispose();
            tokens = await tokenProvider(true, cancellationToken).ConfigureAwait(false);
            ApplyAuth(request, tokens, nonce: serverNonce);
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized
                && tokens.UsesDpop
                && TryReadNonce(response) is { Length: > 0 } refreshNonce
                && !string.Equals(refreshNonce, serverNonce, StringComparison.Ordinal))
            {
                response.Dispose();
                ApplyAuth(request, tokens, nonce: refreshNonce);
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            return response;
        }

        return response;
    }

    private static string? TryReadNonce(HttpResponseMessage response)
        => response.Headers.TryGetValues("DPoP-Nonce", out var nonces)
           && nonces.FirstOrDefault() is { Length: > 0 } nonce
            ? nonce
            : null;

    private static void ApplyAuth(HttpRequestMessage request, GoogleOAuthTokens tokens, string? nonce)
    {
        request.Headers.Remove("x-goog-api-key");
        request.Headers.Remove("DPoP");

        if (tokens.UsesDpop && request.RequestUri is { } uri)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("DPoP", tokens.AccessToken);
            var proof = OAuthDpop.CreateProof(
                tokens.DpopPrivateKeyJson!,
                request.Method.Method,
                uri,
                accessToken: tokens.AccessToken,
                nonce: nonce);
            request.Headers.TryAddWithoutValidation("DPoP", proof);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        }
    }
}
