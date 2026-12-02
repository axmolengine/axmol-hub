using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AxmolHub.Core;

/// <summary>
/// Shared zero-dependency MCP JSON-RPC 2.0 over HTTP helper (supports both <c>application/json</c> and
/// <c>text/event-stream</c> SSE frames). Used by Exa and future MCP-backed search providers.
/// </summary>
internal static class McpSearchTransport
{
    public const string AcceptHeader = "application/json, text/event-stream";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string BuildToolCallBody(string toolName, object arguments)
        => JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = toolName, arguments },
        }, Json);

    public static (bool Ok, string Text, SearchFailureKind FailureKind, string? Error) ExtractToolText(
        string? contentType, string body)
    {
        var trimmed = (body ?? "").Trim();
        if (trimmed.Length == 0) return (false, "", SearchFailureKind.TransientError, "empty MCP response");

        var isSse = (contentType ?? "").Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("event:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

        var jsonPayload = isSse ? ExtractSseJson(trimmed) : trimmed;
        if (string.IsNullOrWhiteSpace(jsonPayload))
            return (false, "", SearchFailureKind.TransientError, "SSE stream contained no JSON-RPC payload");

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (false, "", SearchFailureKind.TransientError, "MCP response was not a JSON object");

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var msg = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() : "MCP JSON-RPC error";
                return (false, "", ClassifyMessage(msg), msg);
            }

            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                return (false, "", SearchFailureKind.TransientError, "MCP response omitted result");

            var text = result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                ? string.Join('\n', content.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.Object
                        && (!item.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String
                            || string.Equals(t.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                        && item.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetProperty("text").GetString())
                    .Where(s => !string.IsNullOrEmpty(s)))
                : "";

            if (result.TryGetProperty("isError", out var err) && err.ValueKind == JsonValueKind.True)
            {
                var detail = string.IsNullOrWhiteSpace(text) ? "MCP tool returned isError=true" : text;
                return (false, text, ClassifyMessage(detail), detail);
            }
            return (true, text, SearchFailureKind.None, null);
        }
        catch (JsonException ex)
        {
            return (false, "", SearchFailureKind.TransientError, $"invalid MCP JSON ({ex.Message})");
        }
    }

    public static SearchFailureKind ClassifyMessage(string? message)
    {
        var text = (message ?? "").ToLowerInvariant();
        if (text.Contains("429") || text.Contains("rate limit") || text.Contains("too many requests"))
            return SearchFailureKind.RateLimited;
        if (text.Contains("432") || text.Contains("402") || text.Contains("quota")
            || text.Contains("credit") || text.Contains("limit exceeded") || text.Contains("payment required"))
            return SearchFailureKind.QuotaExhausted;
        if (text.Contains("401") || text.Contains("403") || text.Contains("unauthorized")
            || text.Contains("forbidden") || text.Contains("invalid api key") || text.Contains("access denied"))
            return SearchFailureKind.AccessDenied;
        return SearchFailureKind.TransientError;
    }

    private static string? ExtractSseJson(string sse)
    {
        string? best = null;
        var frame = new StringBuilder();
        void Flush()
        {
            if (frame.Length == 0) return;
            var candidate = frame.ToString().Trim();
            frame.Clear();
            if (candidate.StartsWith('{')
                && (candidate.Contains("\"result\"", StringComparison.Ordinal)
                    || candidate.Contains("\"error\"", StringComparison.Ordinal) || best is null))
                best = candidate;
        }
        foreach (var raw in TextEol.ToLf(sse).Split('\n'))
        {
            if (raw.Length == 0) { Flush(); continue; }
            if (!raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var data = raw[5..];
            if (data.StartsWith(' ')) data = data[1..];
            if (frame.Length > 0) frame.Append('\n');
            frame.Append(data);
        }
        Flush();
        return best;
    }
}

/// <summary>Tavily REST search provider (keyless via <c>X-Tavily-Access-Mode: keyless</c> or BYOK Bearer).</summary>
public sealed class TavilySearchProvider : ISearchProvider
{
    public static readonly Uri Endpoint = new("https://api.tavily.com/search", UriKind.Absolute);
    public string Id => WebSearchProviders.Tavily;
    public string DisplayName => "Tavily";

    public async Task<SearchProviderOutcome> SearchAsync(
        WebBridge web, string query, string? originalQuestion, int maxResults, string? apiKey,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(apiKey)) headers["Authorization"] = "Bearer " + apiKey.Trim();
        else headers["X-Tavily-Access-Mode"] = "keyless";

        var bodyJson = JsonSerializer.Serialize(new
        {
            query,
            max_results = Math.Clamp(maxResults, 1, LocalWebSearch.MaxResults),
            search_depth = "basic",
        });
        var post = new PostRequest(Endpoint, bodyJson, "application/json", LocalWebSearch.MaxResponseBytes,
            Accept: "application/json", Headers: headers);
        var (failure, body, _) = await LocalWebSearch.SendPostAsync(web, DisplayName, post, cancellationToken)
            .ConfigureAwait(false);
        if (failure is not null) return failure;

        try
        {
            using var doc = JsonDocument.Parse(body!);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
            {
                var detail = root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString() : "Tavily response omitted results";
                return new(false, [], McpSearchTransport.ClassifyMessage(detail), detail);
            }

            var limit = Math.Clamp(maxResults, 1, LocalWebSearch.MaxResults);
            var hits = new List<LocalSearchHit>();
            foreach (var item in results.EnumerateArray())
            {
                if (hits.Count >= limit) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var url = ReadStr(item, "url");
                if (url is null || !LocalWebSearch.IsResultUrl(url)) continue;
                double? score = item.TryGetProperty("score", out var s) && s.TryGetDouble(out var v) ? v : null;
                hits.Add(new LocalSearchHit(
                    LocalWebSearch.NormalizeTitle(ReadStr(item, "title"), url),
                    url,
                    LocalWebSearch.NormalizeSnippet(ReadStr(item, "content")),
                    Site: LocalWebSearch.SiteFromUrl(url),
                    Date: LocalWebSearch.NormalizeDate(ReadStr(item, "published_date")),
                    Relevance: score));
            }
            return new(true, hits);
        }
        catch (JsonException ex)
        {
            return new(false, [], SearchFailureKind.TransientError, $"Tavily returned invalid JSON ({ex.Message})");
        }
    }

    private static string? ReadStr(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
}

/// <summary>Exa MCP over HTTP search provider (<c>web_search_exa</c>, keyless or BYOK <c>x-api-key</c>).</summary>
public sealed class ExaSearchProvider : ISearchProvider
{
    public static readonly Uri Endpoint = new("https://mcp.exa.ai/mcp", UriKind.Absolute);
    private static readonly Regex NumberedTitle = new(@"^\d+\.\s+(?=Title:)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    public string Id => WebSearchProviders.Exa;
    public string DisplayName => "Exa";

    public async Task<SearchProviderOutcome> SearchAsync(
        WebBridge web, string query, string? originalQuestion, int maxResults, string? apiKey,
        CancellationToken cancellationToken)
    {
        var headers = string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-api-key"] = apiKey.Trim() };
        var bodyJson = McpSearchTransport.BuildToolCallBody("web_search_exa", new
        {
            query,
            numResults = Math.Clamp(maxResults, 1, LocalWebSearch.MaxResults),
        });
        var post = new PostRequest(Endpoint, bodyJson, "application/json", LocalWebSearch.MaxResponseBytes,
            Accept: McpSearchTransport.AcceptHeader, Headers: headers);
        var (failure, body, contentType) = await LocalWebSearch.SendPostAsync(web, DisplayName, post, cancellationToken)
            .ConfigureAwait(false);
        if (failure is not null) return failure;

        var mcp = McpSearchTransport.ExtractToolText(contentType, body!);
        if (!mcp.Ok) return new(false, [], mcp.FailureKind, $"Exa MCP failed ({mcp.Error})");
        return ParseText(mcp.Text, maxResults);
    }

    internal static SearchProviderOutcome ParseText(string text, int maxResults)
    {
        var normalized = TextEol.ToLf(text ?? "").Trim();
        if (normalized.Length == 0) return new(true, []);

        var lines = normalized.Split('\n');
        var limit = Math.Clamp(maxResults, 1, LocalWebSearch.MaxResults);
        var hits = new List<LocalSearchHit>();
        string? title = null, url = null, date = null;
        var inBody = false;
        var body = new StringBuilder();

        void Flush()
        {
            if (url is not null && LocalWebSearch.IsResultUrl(url) && hits.Count < limit)
                hits.Add(new(LocalWebSearch.NormalizeTitle(title, url), url,
                    LocalWebSearch.NormalizeSnippet(body.ToString()), LocalWebSearch.SiteFromUrl(url), date));
            title = url = date = null;
            inBody = false;
            body.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var stripped = NumberedTitle.Replace(lines[i].TrimStart(), "");
            // Require a nearby valid URL: header so prose lines starting with "Title:" do not split a hit.
            if (StartsField(stripped, "Title:", out var tVal) && HasNearbyUrl(lines, i))
            {
                Flush();
                title = tVal;
                continue;
            }
            if (title is null && url is null)
            {
                if (StartsField(stripped, "URL:", out var bare) && LocalWebSearch.IsResultUrl(bare)) url = bare;
                continue;
            }
            if (!inBody)
            {
                if (url is null && StartsField(stripped, "URL:", out var uVal)) { url = uVal; continue; }
                if (date is null && (StartsField(stripped, "Published:", out var dVal)
                                     || StartsField(stripped, "Published Date:", out dVal)))
                { date = LocalWebSearch.NormalizeDate(dVal); continue; }
                if (StartsField(stripped, "Author:", out _)) continue;
                if (StartsField(stripped, "Highlights:", out var first)
                    || StartsField(stripped, "Text:", out first)
                    || StartsField(stripped, "Summary:", out first))
                {
                    inBody = true;
                    if (first.Length > 0) body.Append(first);
                    continue;
                }
            }
            if (inBody) { if (body.Length > 0) body.Append('\n'); body.Append(lines[i]); }
        }
        Flush();

        if (hits.Count > 0) return new(true, hits);
        if (normalized.Contains("no results", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("0 results", StringComparison.OrdinalIgnoreCase))
            return new(true, []);
        return new(false, [], SearchFailureKind.TransientError, "Exa response could not be parsed as search results");
    }

    private static bool HasNearbyUrl(string[] lines, int titleIndex)
    {
        for (var offset = 1; offset <= 4 && titleIndex + offset < lines.Length; offset++)
        {
            var candidate = lines[titleIndex + offset].TrimStart();
            if (candidate.Length == 0) continue;
            if (StartsField(candidate, "URL:", out var u)) return LocalWebSearch.IsResultUrl(u);
            if (!candidate.StartsWith("Author:", StringComparison.OrdinalIgnoreCase)
                && !candidate.StartsWith("Published", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return false;
    }

    private static bool StartsField(string line, string prefix, out string value)
    {
        if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { value = line[prefix.Length..].Trim(); return true; }
        value = "";
        return false;
    }
}

/// <summary>TinyFish MCP over HTTP search provider (<c>search</c>, keyless via <c>X-TinyFish-Access-Mode: keyless</c>
/// or BYOK <c>X-API-Key</c>).</summary>
public sealed class TinyFishSearchProvider : ISearchProvider
{
    public static readonly Uri Endpoint = new("https://agent.tinyfish.ai/mcp", UriKind.Absolute);
    public string Id => WebSearchProviders.TinyFish;
    public string DisplayName => "TinyFish";

    public async Task<SearchProviderOutcome> SearchAsync(
        WebBridge web, string query, string? originalQuestion, int maxResults, string? apiKey,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(apiKey)) headers["X-API-Key"] = apiKey.Trim();
        else headers["X-TinyFish-Access-Mode"] = "keyless";

        var bodyJson = McpSearchTransport.BuildToolCallBody("search", new
        {
            query,
            purpose = string.IsNullOrWhiteSpace(originalQuestion) ? null : originalQuestion.Trim(),
        });
        var post = new PostRequest(Endpoint, bodyJson, "application/json", LocalWebSearch.MaxResponseBytes,
            Accept: McpSearchTransport.AcceptHeader, Headers: headers);
        var (failure, body, contentType) = await LocalWebSearch.SendPostAsync(web, DisplayName, post, cancellationToken)
            .ConfigureAwait(false);
        if (failure is not null) return failure;

        var mcp = McpSearchTransport.ExtractToolText(contentType, body!);
        if (!mcp.Ok) return new(false, [], mcp.FailureKind, $"TinyFish MCP failed ({mcp.Error})");
        return ParseJsonResults(mcp.Text, maxResults, DisplayName, item =>
        {
            var url = ReadJsonStr(item, "url");
            if (url is null || !LocalWebSearch.IsResultUrl(url)) return null;
            return new LocalSearchHit(
                LocalWebSearch.NormalizeTitle(ReadJsonStr(item, "title"), url),
                url,
                LocalWebSearch.NormalizeSnippet(ReadJsonStr(item, "snippet") ?? ReadJsonStr(item, "content")),
                Site: ReadJsonStr(item, "site_name") ?? LocalWebSearch.SiteFromUrl(url),
                Date: LocalWebSearch.NormalizeDate(ReadJsonStr(item, "date") ?? ReadJsonStr(item, "published_date")));
        });
    }

    internal static SearchProviderOutcome ParseJsonResults(
        string json, int maxResults, string providerName, Func<JsonElement, LocalSearchHit?> mapHit)
    {
        var trimmed = (json ?? "").Trim();
        if (trimmed.Length == 0) return new(true, []);
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
                return new(false, [], SearchFailureKind.TransientError, $"{providerName} response omitted results");

            var limit = Math.Clamp(maxResults, 1, LocalWebSearch.MaxResults);
            var hits = new List<LocalSearchHit>();
            foreach (var item in results.EnumerateArray())
            {
                if (hits.Count >= limit) break;
                if (item.ValueKind == JsonValueKind.Object && mapHit(item) is { } hit) hits.Add(hit);
            }
            return new(true, hits);
        }
        catch (JsonException ex)
        {
            return new(false, [], SearchFailureKind.TransientError, $"{providerName} returned invalid JSON ({ex.Message})");
        }
    }

    internal static string? ReadJsonStr(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
}

/// <summary>Parallel MCP over HTTP search provider (<c>web_search</c>, keyless or BYOK <c>x-api-key</c>).</summary>
public sealed class ParallelSearchProvider : ISearchProvider
{
    public static readonly Uri Endpoint = new("https://search.parallel.ai/mcp", UriKind.Absolute);
    public string Id => WebSearchProviders.Parallel;
    public string DisplayName => "Parallel";

    public async Task<SearchProviderOutcome> SearchAsync(
        WebBridge web, string query, string? originalQuestion, int maxResults, string? apiKey,
        CancellationToken cancellationToken)
    {
        var headers = string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-api-key"] = apiKey.Trim() };

        var bodyJson = McpSearchTransport.BuildToolCallBody("web_search", new
        {
            objective = string.IsNullOrWhiteSpace(originalQuestion) ? query : originalQuestion.Trim(),
            search_queries = new[] { query },
        });
        var post = new PostRequest(Endpoint, bodyJson, "application/json", LocalWebSearch.MaxResponseBytes,
            Accept: McpSearchTransport.AcceptHeader, Headers: headers);
        var (failure, body, contentType) = await LocalWebSearch.SendPostAsync(web, DisplayName, post, cancellationToken)
            .ConfigureAwait(false);
        if (failure is not null) return failure;

        var mcp = McpSearchTransport.ExtractToolText(contentType, body!);
        if (!mcp.Ok) return new(false, [], mcp.FailureKind, $"Parallel MCP failed ({mcp.Error})");
        return TinyFishSearchProvider.ParseJsonResults(mcp.Text, maxResults, DisplayName, item =>
        {
            var url = TinyFishSearchProvider.ReadJsonStr(item, "url");
            if (url is null || !LocalWebSearch.IsResultUrl(url)) return null;
            var excerpt = item.TryGetProperty("excerpts", out var ex) && ex.ValueKind == JsonValueKind.Array
                ? string.Join("\n\n", ex.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString())
                    .Where(s => !string.IsNullOrWhiteSpace(s)))
                : TinyFishSearchProvider.ReadJsonStr(item, "snippet") ?? "";
            return new LocalSearchHit(
                LocalWebSearch.NormalizeTitle(TinyFishSearchProvider.ReadJsonStr(item, "title"), url),
                url,
                LocalWebSearch.NormalizeSnippet(excerpt),
                Site: LocalWebSearch.SiteFromUrl(url),
                Date: LocalWebSearch.NormalizeDate(TinyFishSearchProvider.ReadJsonStr(item, "publish_date")));
        });
    }
}
