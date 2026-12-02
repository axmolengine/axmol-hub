using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// The app's side of <c>web_fetch</c> and local <c>web_search</c>: bounded HTTPS GET and POST with no redirect chased.
///
/// <para>This is the <b>only</b> place a <see cref="WebBridge"/> is built for a real request — the same property
/// <see cref="WindowsScreenCapture.Bridge"/> has, and for the same reason: "did this call actually leave the
/// machine?" stops having one answer the moment a second construction point exists.</para>
///
/// <para>Redirects are handed back rather than followed, which is the whole reason the client is configured with
/// <see cref="HttpClientHandler.AllowAutoRedirect"/> off. Following them inside <see cref="HttpClient"/> would resolve
/// the address before Core ever saw it, and the cross-scheme and private-address refusals in <see cref="WebFetch"/>
/// would then be policy over a request that already happened — the classic way a host check is walked past.</para>
/// </summary>
internal static class OutboundFetch
{
    /// <summary>Builds the bridge one request's scope carries. <paramref name="injected"/> follows the standing
    /// rule of the other two seams: an injected <see cref="HttpClient"/> is owned by whoever set it and is
    /// <b>never</b> disposed here, because disposing it would make the second fetch fail for a reason that has
    /// nothing to do with the network.</summary>
    public static WebBridge Bridge(HttpClient? injected, Func<bool> allowed)
        => new(
            allowed,
            (request, cancellation) => GetAsync(injected, request, cancellation),
            (request, cancellation) => PostAsync(injected, request, cancellation));

    private static Task<FetchResponse> GetAsync(
        HttpClient? injected, FetchRequest request, CancellationToken cancellation)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, request.Target);
        message.Headers.UserAgent.ParseAdd(AxmolHubUserAgent.Value);
        message.Headers.Accept.ParseAdd(
            "text/html,application/xhtml+xml,text/plain;q=0.9,application/json;q=0.8,application/xml;q=0.7,*/*;q=0.1");
        return SendBoundedAsync(injected, message, request.Target, request.MaxBytes, cancellation);
    }

    private static Task<FetchResponse> PostAsync(
        HttpClient? injected, PostRequest request, CancellationToken cancellation)
    {
        if (!WebFetch.IsAllowedTarget(request.Target))
            throw new InvalidOperationException(
                $"Outbound POST is only allowed to public HTTPS hosts (refused '{request.Target}').");

        var message = new HttpRequestMessage(HttpMethod.Post, request.Target);
        message.Headers.UserAgent.ParseAdd(AxmolHubUserAgent.Value);
        if (!string.IsNullOrWhiteSpace(request.Accept))
            message.Headers.TryAddWithoutValidation("Accept", request.Accept);
        if (request.Headers is not null)
        {
            foreach (var (name, value) in request.Headers)
                message.Headers.TryAddWithoutValidation(name, value);
        }
        message.Content = new StringContent(request.Body, Encoding.UTF8, request.ContentType);
        return SendBoundedAsync(injected, message, request.Target, request.MaxBytes, cancellation);
    }

    private static async Task<FetchResponse> SendBoundedAsync(
        HttpClient? injected,
        HttpRequestMessage message,
        Uri target,
        int maxBytes,
        CancellationToken cancellation)
    {
        using var ownedMessage = message;
        using var owned = injected is null ? CreateClient() : null;
        var client = injected ?? owned!;

        // ResponseHeadersRead, not ContentRead: the body is handed to Core as a stream and read under the same cap
        // it is checked against, so a two-gigabyte response is abandoned at the first chunk over the limit instead
        // of being buffered here and refused afterwards.
        using var response = await client.SendAsync(ownedMessage, HttpCompletionOption.ResponseHeadersRead, cancellation)
            .ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var type = response.Content.Headers.ContentType?.ToString();
        var retryAfter = ParseRetryAfter(response.Headers.RetryAfter);

        if (status is >= 300 and < 400 && response.Headers.Location is { } location)
            return new FetchResponse(status, type, Absolute(response.RequestMessage?.RequestUri ?? target, location),
                Stream.Null, retryAfter);

        // Read one byte beyond the request's cap so Core can detect an oversized body without trusting Content-Length.
        var copyLimit = maxBytes + 1;
        var buffer = new MemoryStream();
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            var chunk = new byte[81920];
            var total = 0;
            while (total < copyLimit)
            {
                var read = await source.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, copyLimit - total)),
                    cancellation).ConfigureAwait(false);
                if (read == 0) break;
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellation).ConfigureAwait(false);
                total += read;
            }
        }
        catch
        {
            buffer.Dispose();
            throw;
        }

        buffer.Position = 0;
        // The response is disposed on the way out and the bytes are already here, so nothing Core reads afterwards
        // depends on the socket still being open.
        return new FetchResponse(status, type, null, buffer, retryAfter);
    }

    private static TimeSpan? ParseRetryAfter(RetryConditionHeaderValue? header)
    {
        if (header is null) return null;
        if (header.Delta is { } delta && delta > TimeSpan.Zero) return delta;
        if (header.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero) return remaining;
        }
        return null;
    }

    /// <summary>A <c>Location</c> is allowed to be relative, and a relative one is not a decision anyone can check:
    /// resolved against the address that produced it, or dropped so the caller reads the response as the answer it
    /// is rather than following a string.</summary>
    private static Uri? Absolute(Uri baseUri, Uri location)
    {
        if (location.IsAbsoluteUri) return location;
        try
        {
            return new Uri(baseUri, location.OriginalString);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static HttpClient CreateClient()
        => new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            // Compressed bytes handed to a text reader are the one failure mode a page fetch has that looks like a
            // broken page: the UTF-8 check fails, the latin-1 fallback returns readable-looking garbage, and the
            // model quotes it back. Automatic decompression also adds the Accept-Encoding header, so the server
            // is not promised anything this client cannot unpack.
            AutomaticDecompression = DecompressionMethods.All,
        })
        { Timeout = WebFetch.Timeout + TimeSpan.FromSeconds(5) };
}
