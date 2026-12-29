using System.Net;

namespace AxmolHub.Core;

/// <summary>Reads an HTTPS payload with a deadline covering the headers and body, and a hard byte limit.</summary>
internal static class BoundedHttpsDownload
{
    internal static async Task<(byte[]? Bytes, string? Error)> FetchAsync(
        HttpClient client, string url, int maxBytes, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return (null, "URL must use HTTPS");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri)
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            request.Headers.UserAgent.ParseAdd(AxmolHubUserAgent.Value);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (null, "HTTP 404 (not found)");
            if (!response.IsSuccessStatusCode)
                return (null, $"HTTP {(int)response.StatusCode}");
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
                return (null, "redirected to non-HTTPS URL");
            if (response.Content.Headers.ContentLength > maxBytes)
                return (null, $"payload exceeds {maxBytes} byte cap");

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var bytes = await WebFetch.ReadBoundedAsync(stream, maxBytes, deadline.Token).ConfigureAwait(false);
            return (bytes, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "request timed out");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            return (null, ex.Message);
        }
    }
}
