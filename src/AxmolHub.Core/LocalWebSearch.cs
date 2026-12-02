using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AxmolHub.Core;

public sealed record LocalSearchHit(string Title, string Url, string Snippet,
    string? Site = null, string? Date = null, int? Authority = null, double? Relevance = null);

public enum SearchFailureKind { None, RateLimited, QuotaExhausted, AccessDenied, TransientError }

public sealed record SearchProviderOutcome(
    bool Succeeded,
    IReadOnlyList<LocalSearchHit> Hits,
    SearchFailureKind FailureKind = SearchFailureKind.None,
    string? ErrorSummary = null,
    TimeSpan? RetryAfter = null,
    int? HttpStatus = null);

public interface ISearchProvider
{
    string Id { get; }
    string DisplayName { get; }
    Task<SearchProviderOutcome> SearchAsync(
        WebBridge web, string query, string? originalQuestion, int maxResults, string? apiKey,
        CancellationToken cancellationToken);
}

public sealed record WebSearchProviderInfo(string Id, string DisplayName, string SecretId);

/// <summary>Single source of truth for local web search provider ids and failover order.</summary>
public static class WebSearchProviders
{
    public const string Auto = "auto";
    public const string Tavily = "tavily";
    public const string Exa = "exa";
    public const string TinyFish = "tinyfish";
    public const string Parallel = "parallel";

    public static IReadOnlyList<WebSearchProviderInfo> All { get; } =
    [
        new(Tavily, "Tavily", "web-search-" + Tavily),
        new(Exa, "Exa", "web-search-" + Exa),
        new(TinyFish, "TinyFish", "web-search-" + TinyFish),
        new(Parallel, "Parallel", "web-search-" + Parallel),
    ];

    public static string Normalize(string? value)
        => Find(value)?.Id ?? Auto;

    public static WebSearchProviderInfo? Find(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : All.FirstOrDefault(p => p.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Optional BYOK API keys for local search providers, stored only in <see cref="ISecretStore"/>.</summary>
public sealed class WebSearchCredentials(ISecretStore? secrets)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public string? ReadApiKey(string providerId)
    {
        if (secrets is null || WebSearchProviders.Find(providerId) is not { } info) return null;
        lock (_gate)
        {
            if (_cache.TryGetValue(info.Id, out var cached)) return cached;
            string? raw;
            try { raw = secrets.Read(info.SecretId); }
            catch (Exception ex) when (ex is SecretStoreException or IOException or UnauthorizedAccessException) { raw = null; }
            return _cache[info.Id] = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }
    }

    public bool HasApiKey(string providerId) => ReadApiKey(providerId) is not null;

    public void SaveApiKey(string providerId, string? apiKey)
    {
        var info = WebSearchProviders.Find(providerId)
            ?? throw new ArgumentException($"Unknown local web search provider '{providerId}'.", nameof(providerId));
        var trimmed = (apiKey ?? "").Trim();
        if (trimmed.Length == 0) { DeleteApiKey(info.Id); return; }
        if (secrets is null) throw new InvalidOperationException("No secret store is available on this platform.");
        lock (_gate) { secrets.Write(info.SecretId, trimmed); _cache[info.Id] = trimmed; }
    }

    public void DeleteApiKey(string providerId)
    {
        if (WebSearchProviders.Find(providerId) is not { } info) return;
        lock (_gate) { secrets?.Delete(info.SecretId); _cache[info.Id] = null; }
    }

    public IReadOnlyList<string> SensitiveValues()
        => WebSearchProviders.All.Select(p => ReadApiKey(p.Id)).Where(k => k is { Length: > 0 }).ToArray()!;
}

public sealed record LocalWebSearchHost(
    Func<string> SelectedProvider,
    Func<string, string?> ResolveApiKey,
    LocalWebSearchRouter Router);

/// <summary>Failure-aware cooldown and failover router for local <see cref="ISearchProvider"/> backends.</summary>
public sealed class LocalWebSearchRouter(
    IReadOnlyList<ISearchProvider>? providers = null,
    Func<DateTimeOffset>? clock = null)
{
    private static readonly TimeSpan FailoverTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(16);
    private sealed record Cooldown(DateTimeOffset Until, int Streak, string Reason);

    private readonly IReadOnlyList<ISearchProvider> _providers =
        providers is { Count: > 0 }
            ? providers
            : [new TavilySearchProvider(), new ExaSearchProvider(), new TinyFishSearchProvider(), new ParallelSearchProvider()];
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, Cooldown> _cooldowns = new(StringComparer.OrdinalIgnoreCase);

    public void ResetCooldown(string? providerId = null)
    {
        if (string.IsNullOrWhiteSpace(providerId)) _cooldowns.Clear();
        else _cooldowns.TryRemove(providerId.Trim(), out _);
    }

    public bool IsInCooldown(string providerId) => TryGetCooldown(providerId, _clock(), out _);

    public async Task<string> SearchAsync(
        WebBridge web, string query, string? originalQuestion, string? selectedProvider,
        Func<string, string?>? resolveApiKey, Func<string, string> redact, HubLog? log,
        CancellationToken cancellationToken, Action<string>? onProviderUsed = null)
    {
        var mode = WebSearchProviders.Normalize(selectedProvider);
        if (mode != WebSearchProviders.Auto)
        {
            var chosen = _providers.FirstOrDefault(p => p.Id.Equals(mode, StringComparison.OrdinalIgnoreCase));
            if (chosen is null)
                return $"Refused: local web search provider '{mode}' is not available." + LocalWebSearch.RetryHint;

            onProviderUsed?.Invoke(chosen.DisplayName);
            var outcome = await RunAttemptAsync(chosen, web, query, originalQuestion,
                resolveApiKey?.Invoke(chosen.Id), FinalTimeout, cancellationToken).ConfigureAwait(false);
            if (outcome.Succeeded) { _cooldowns.TryRemove(chosen.Id, out _); return FormatHits(outcome.Hits); }
            RecordFailure(chosen.Id, outcome, _clock());
            return FormatExplicitFailure(chosen, outcome);
        }

        var now = _clock();
        var ordered = _providers
            .Select((p, index) => (Provider: p, ApiKey: NormalizeKey(resolveApiKey?.Invoke(p.Id)), Index: index))
            .OrderByDescending(e => e.ApiKey is not null).ThenBy(e => e.Index);

        var eligible = new List<(ISearchProvider Provider, string? ApiKey)>();
        var notes = new List<string>();
        foreach (var entry in ordered)
        {
            if (TryGetCooldown(entry.Provider.Id, now, out var cd))
                notes.Add($"{entry.Provider.DisplayName} (cooldown {FormatSpan(cd.Until - now)}: {cd.Reason})");
            else
                eligible.Add((entry.Provider, entry.ApiKey));
        }

        if (eligible.Count == 0)
            return "Refused: all local web search providers are temporarily unavailable — "
                   + string.Join("; ", notes)
                   + ". Configure a personal API key in Settings → Tool permissions to raise limits."
                   + LocalWebSearch.RetryHint;

        for (var i = 0; i < eligible.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (provider, apiKey) = eligible[i];
            var hasNext = i + 1 < eligible.Count;
            var outcome = await RunAttemptAsync(provider, web, query, originalQuestion, apiKey,
                hasNext ? FailoverTimeout : FinalTimeout, cancellationToken).ConfigureAwait(false);
            if (outcome.Succeeded)
            {
                _cooldowns.TryRemove(provider.Id, out _);
                onProviderUsed?.Invoke(provider.DisplayName);
                return FormatHits(outcome.Hits);
            }

            var failedAt = _clock();
            var cd = RecordFailure(provider.Id, outcome, failedAt);
            var summary = outcome.ErrorSummary ?? outcome.FailureKind.ToString();
            notes.Add($"{provider.DisplayName}: {summary}");
            var failoverNote = hasNext
                ? $"cooling down {FormatSpan(cd.Until - failedAt)} and failing over to {eligible[i + 1].Provider.DisplayName}"
                : "no fallback providers left";
            log?.Write(redact($"Local web search: {provider.DisplayName} failed ({summary}); {failoverNote}"));
        }

        var quotaHint = notes.Any(n => n.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || n.Contains("432", StringComparison.Ordinal) || n.Contains("402", StringComparison.Ordinal)
            || n.Contains("429", StringComparison.Ordinal) || n.Contains("rate", StringComparison.OrdinalIgnoreCase))
            ? " Configure a personal API key in Settings → Tool permissions to raise limits." : "";
        return $"Refused: local web search failed across all available providers ({string.Join("; ", notes)})."
               + quotaHint + LocalWebSearch.RetryHint;
    }

    private static async Task<SearchProviderOutcome> RunAttemptAsync(
        ISearchProvider provider, WebBridge web, string query, string? originalQuestion,
        string? apiKey, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await provider.SearchAsync(web, query, originalQuestion, LocalWebSearch.MaxResults,
                apiKey, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return new(false, [], SearchFailureKind.TransientError, $"timed out after {(int)timeout.TotalSeconds}s");
        }
    }

    private Cooldown RecordFailure(string providerId, SearchProviderOutcome outcome, DateTimeOffset now)
    {
        var streak = (_cooldowns.TryGetValue(providerId, out var prev) ? prev.Streak : 0) + 1;
        var scale = 1 << Math.Min(streak - 1, 3);
        var duration = outcome.FailureKind switch
        {
            SearchFailureKind.RateLimited => outcome.RetryAfter is { } hinted
                ? Clamp(hinted, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(15))
                : Clamp(TimeSpan.FromMinutes(2 * scale), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(15)),
            SearchFailureKind.QuotaExhausted => TimeSpan.FromMinutes(30),
            SearchFailureKind.AccessDenied => TimeSpan.FromMinutes(15),
            _ => Clamp(TimeSpan.FromSeconds(60 * scale), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5)),
        };
        return _cooldowns[providerId] = new(now + duration, streak, outcome.ErrorSummary ?? outcome.FailureKind.ToString());
    }

    private bool TryGetCooldown(string providerId, DateTimeOffset now, out Cooldown cooldown)
    {
        if (_cooldowns.TryGetValue(providerId, out cooldown!) && now < cooldown.Until) return true;
        _cooldowns.TryRemove(providerId, out _);
        cooldown = null!;
        return false;
    }

    private static string FormatHits(IReadOnlyList<LocalSearchHit> hits)
        => hits.Count == 0 ? "No web search results were found." : LocalWebSearch.Format(hits);

    private static string FormatExplicitFailure(ISearchProvider provider, SearchProviderOutcome outcome)
    {
        var hint = outcome.FailureKind switch
        {
            SearchFailureKind.QuotaExhausted or SearchFailureKind.RateLimited =>
                $" Add a {provider.DisplayName} API key or switch to Auto in Settings → Tool permissions.",
            SearchFailureKind.AccessDenied when outcome.HttpStatus == 401 =>
                $" Check the configured {provider.DisplayName} API key in Settings → Tool permissions.",
            SearchFailureKind.AccessDenied => " Switch to Auto or another provider in Settings → Tool permissions.",
            _ => "",
        };
        return $"Refused: {provider.DisplayName} search failed ({outcome.ErrorSummary ?? outcome.FailureKind.ToString()})."
               + hint + LocalWebSearch.RetryHint;
    }

    private static string? NormalizeKey(string? key) => string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    private static TimeSpan Clamp(TimeSpan v, TimeSpan min, TimeSpan max) => v < min ? min : v > max ? max : v;
    private static string FormatSpan(TimeSpan span)
        => span.TotalMinutes >= 1 ? $"{Math.Ceiling(span.TotalMinutes):0}m" : $"{Math.Ceiling(Math.Max(span.TotalSeconds, 0)):0}s";
}

/// <summary>Structured multi-provider local web search over bounded HTTPS POST endpoints (Tavily, Exa, TinyFish, Parallel).</summary>
public static class LocalWebSearch
{
    public const int MaxResults = 8;
    public const int MaxResponseBytes = 1024 * 1024;
    public const int MaxSnippetCharacters = 1200;
    internal const string RetryHint = " Say you could not search; do not retry immediately.";

    private static readonly Regex HorizontalSpaces = new(@"[ \t\u00a0]+", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex ExcessiveBlankLines = new(@"\n{3,}", RegexOptions.None, TimeSpan.FromSeconds(1));

    public static async Task<string> SearchAsync(
        WebBridge web, string query, string? originalQuestion, LocalWebSearchHost? host,
        IReadOnlyList<string> sensitiveValues, HubLog? log, CancellationToken cancellationToken,
        Action<string>? onProviderUsed = null)
    {
        var preparedSecrets = SecretRedaction.Prepare(sensitiveValues);
        string Redact(string text) => TextEol.ToLf(SecretRedaction.RedactPrepared(text, preparedSecrets));

        if (web.Post is null)
            return "Refused: this build has no HTTPS POST search host, so nothing can be sent." + RetryHint;

        var router = host?.Router ?? new LocalWebSearchRouter();
        var selected = host?.SelectedProvider?.Invoke() ?? WebSearchProviders.Auto;
        var result = await router.SearchAsync(
            web, query, originalQuestion, selected, host?.ResolveApiKey, Redact, log, cancellationToken,
            onProviderUsed)
            .ConfigureAwait(false);
        return Redact(result);
    }

    internal static async Task<(SearchProviderOutcome? Failure, string? Body, string? ContentType)> SendPostAsync(
        WebBridge web, string providerName, PostRequest request, CancellationToken cancellationToken)
    {
        if (web.Post is null)
            return (new(false, [], SearchFailureKind.TransientError, $"{providerName} requires an HTTPS POST host"), null, null);
        try
        {
            var response = await web.Post(request, cancellationToken).ConfigureAwait(false);
            using var bodyStream = response.Body;
            if (response.RedirectLocation is not null)
                return (new(false, [], SearchFailureKind.TransientError,
                    $"HTTP {response.Status} redirect (not followed)", HttpStatus: response.Status), null, null);

            var payload = await WebFetch.ReadBoundedAsync(bodyStream, request.MaxBytes, cancellationToken).ConfigureAwait(false);
            var (body, _) = WebFetch.Decode(payload, response.ContentType);
            if (response.Status is < 200 or >= 300)
            {
                var (kind, summary) = response.Status switch
                {
                    429 => (SearchFailureKind.RateLimited, "HTTP 429 rate limited"),
                    432 => (SearchFailureKind.QuotaExhausted, "HTTP 432 quota exhausted"),
                    402 => (SearchFailureKind.QuotaExhausted, "HTTP 402 payment/quota required"),
                    401 => (SearchFailureKind.AccessDenied, "HTTP 401 unauthorized"),
                    403 => (SearchFailureKind.AccessDenied, "HTTP 403 forbidden"),
                    _ => (SearchFailureKind.TransientError, $"HTTP {response.Status}"),
                };
                return (new(false, [], kind, summary, response.RetryAfter, response.Status), null, null);
            }
            return (null, body, response.ContentType);
        }
        catch (OperationCanceledException) { throw; }
        catch (InvalidDataException)
        {
            return (new(false, [], SearchFailureKind.TransientError, $"response exceeded {request.MaxBytes / 1024} KiB limit"), null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException
                                   or UriFormatException or NotSupportedException or ArgumentException)
        {
            return (new(false, [], SearchFailureKind.TransientError, ex.Message), null, null);
        }
    }

    /// <summary>The SearchWeb output template shared with DeepSeek and local AI search providers.</summary>
    public static string Format(IEnumerable<LocalSearchHit> hits)
    {
        var output = new StringBuilder();
        foreach (var hit in hits)
        {
            output.Append("- ").Append(hit.Title).Append("\n  URL: ").Append(hit.Url);
            if (!string.IsNullOrWhiteSpace(hit.Site)) output.Append("\n  Site: ").Append(hit.Site);
            if (!string.IsNullOrWhiteSpace(hit.Date)) output.Append("\n  Date: ").Append(hit.Date);
            if (!string.IsNullOrWhiteSpace(hit.Snippet)) output.Append("\n  Summary: ").Append(hit.Snippet);
            if (hit.Authority is { } authority && hit.Relevance is { } bothRel)
                output.Append("\n  Authority: ").Append(authority).Append("; relevance: ")
                    .Append(bothRel.ToString("0.##", CultureInfo.InvariantCulture));
            else if (hit.Relevance is { } relevance)
                output.Append("\n  Relevance: ").Append(relevance.ToString("0.##", CultureInfo.InvariantCulture));
            else if (hit.Authority is { } onlyAuthority)
                output.Append("\n  Authority: ").Append(onlyAuthority);
            output.Append('\n');
        }
        return TextEol.ToLf(output.ToString());
    }

    public static bool IsResultUrl(string value)
        => value.Length <= 2048 && !value.Any(char.IsControl)
           && Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    internal static string? SiteFromUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : null;

    internal static string? NormalizeDate(string? value)
        => string.IsNullOrWhiteSpace(value)
           || value.Equals("N/A", StringComparison.OrdinalIgnoreCase)
           || value.Equals("None", StringComparison.OrdinalIgnoreCase)
           || value.Equals("null", StringComparison.OrdinalIgnoreCase)
            ? null : value.Trim();

    internal static string NormalizeTitle(string? title, string fallbackUrl)
    {
        var cleaned = HorizontalSpaces.Replace(TextEol.ToLf(title ?? "").Replace('\n', ' '), " ").Trim();
        return cleaned.Length == 0 ? fallbackUrl : cleaned.Length <= 200 ? cleaned : cleaned[..200] + "…";
    }

    internal static string NormalizeSnippet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = TextEol.ToLf(text).Split('\n')
            .Select(line => HorizontalSpaces.Replace(line, " ").Trim());
        var squeezed = ExcessiveBlankLines.Replace(string.Join('\n', lines), "\n\n").Trim();
        return squeezed.Length <= MaxSnippetCharacters ? squeezed : squeezed[..MaxSnippetCharacters] + "…";
    }
}
