using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AxmolHub.Core;

public enum ProviderBalanceKind { Currency, KeyLimit, QuotaWindows }
public enum ProviderBalanceSeverity { Normal, Warning, Exhausted, Error }

public sealed record ProviderBalanceCurrencyItem(string Currency, decimal Total, decimal? Granted = null, decimal? ToppedUp = null);
public sealed record ProviderBalanceQuotaBucket(string Id, string Window, double RemainingFraction, DateTimeOffset? ResetTime);
public sealed record ProviderBalanceQuotaGroup(string Name, IReadOnlyList<ProviderBalanceQuotaBucket> Buckets);

/// <summary>
/// Read-only balance or quota snapshot fetched for a single provider. Never persisted into <c>providers.json</c>.
/// </summary>
public sealed record ProviderBalanceSnapshot(
    string ProviderId,
    ProviderBalanceKind Kind,
    DateTimeOffset CheckedAt,
    bool IsError = false,
    bool IsTimeout = false,
    bool CurrencyAvailable = true,
    string? Error = null,
    IReadOnlyList<ProviderBalanceCurrencyItem>? Currencies = null,
    decimal? KeyUsed = null,
    decimal? KeyLimit = null,
    decimal? KeyDailyUsed = null,
    string KeyCurrency = "USD",
    IReadOnlyList<ProviderBalanceQuotaGroup>? QuotaGroups = null)
{
    public IReadOnlyList<ProviderBalanceCurrencyItem> Currencies { get; init; } = Currencies ?? [];
    public IReadOnlyList<ProviderBalanceQuotaGroup> QuotaGroups { get; init; } = QuotaGroups ?? [];

    public ProviderBalanceSeverity Severity => SeverityForModel(null);

    public bool IsAvailable => !IsError && Severity != ProviderBalanceSeverity.Exhausted;

    public static ProviderBalanceKind KindFor(string? type) => type switch
    {
        AiProviderBalance.AntigravityCli => ProviderBalanceKind.QuotaWindows,
        AiProviderBalance.OpenRouterKey => ProviderBalanceKind.KeyLimit,
        _ => ProviderBalanceKind.Currency,
    };

    public static ProviderBalanceSnapshot CreateError(
        string providerId, ProviderBalanceKind kind, string error, DateTimeOffset checkedAt, bool isTimeout = false)
        => new(providerId, kind, checkedAt, IsError: true, IsTimeout: isTimeout, CurrencyAvailable: false, Error: error);

    /// <summary>
    /// Selects the quota group matching <paramref name="modelName"/> (for providers such as Antigravity
    /// where Gemini and third-party Claude/GPT models share separate quota pools).
    /// </summary>
    public ProviderBalanceQuotaGroup? SelectQuotaGroupForModel(string? modelName)
    {
        if (QuotaGroups.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(modelName)) return QuotaGroups[0];

        var lower = modelName.Trim().ToLowerInvariant();
        if (ContainsAny(lower, "claude", "gpt", "opus", "sonnet", "haiku", "o1", "o3", "o4"))
        {
            var match = QuotaGroups.FirstOrDefault(g =>
                ContainsAny(g.Name.ToLowerInvariant(), "claude", "gpt", "3p")
                || g.Buckets.Any(b => b.Id.Contains("3p", StringComparison.OrdinalIgnoreCase)));
            if (match is not null) return match;
        }
        if (ContainsAny(lower, "gemini", "orchestrator"))
        {
            var match = QuotaGroups.FirstOrDefault(g =>
                g.Name.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.Id.Contains("gemini", StringComparison.OrdinalIgnoreCase)));
            if (match is not null) return match;
        }
        return QuotaGroups[0];
    }

    public ProviderBalanceSeverity SeverityForModel(string? modelName)
    {
        if (IsError) return ProviderBalanceSeverity.Error;

        switch (Kind)
        {
            case ProviderBalanceKind.QuotaWindows:
                if (!string.IsNullOrWhiteSpace(modelName))
                {
                    var group = SelectQuotaGroupForModel(modelName);
                    if (group is null || group.Buckets.Count == 0) return ProviderBalanceSeverity.Exhausted;
                    return BucketSeverity(group.Buckets.Min(b => b.RemainingFraction));
                }
                var availableGroups = QuotaGroups
                    .Where(g => g.Buckets.Count > 0 && g.Buckets.All(b => b.RemainingFraction > 0.0001))
                    .ToList();
                if (availableGroups.Count == 0) return ProviderBalanceSeverity.Exhausted;
                return availableGroups.All(g => g.Buckets.Min(b => b.RemainingFraction) <= 0.20)
                    ? ProviderBalanceSeverity.Warning
                    : ProviderBalanceSeverity.Normal;

            case ProviderBalanceKind.Currency:
                if (!CurrencyAvailable) return ProviderBalanceSeverity.Exhausted;
                var availableCurrencies = Currencies.Where(c => c.Total > 0m).ToList();
                if (availableCurrencies.Count == 0) return ProviderBalanceSeverity.Exhausted;
                return availableCurrencies.All(c => c.Total < 1m)
                    ? ProviderBalanceSeverity.Warning
                    : ProviderBalanceSeverity.Normal;

            case ProviderBalanceKind.KeyLimit:
                if (KeyLimit is > 0m && KeyUsed is { } used)
                {
                    if (used >= KeyLimit.Value) return ProviderBalanceSeverity.Exhausted;
                    if (used / KeyLimit.Value >= 0.90m) return ProviderBalanceSeverity.Warning;
                }
                return ProviderBalanceSeverity.Normal;

            default:
                return ProviderBalanceSeverity.Normal;
        }
    }

    private static ProviderBalanceSeverity BucketSeverity(double minFraction)
        => minFraction <= 0.0001 ? ProviderBalanceSeverity.Exhausted
            : minFraction <= 0.20 ? ProviderBalanceSeverity.Warning
            : ProviderBalanceSeverity.Normal;

    private static bool ContainsAny(string haystack, params string[] needles)
        => needles.Any(n => haystack.Contains(n, StringComparison.Ordinal));
}

public static class ProviderBalanceParser
{
    public static ProviderBalanceSnapshot Parse(string balanceType, string providerId, string json, DateTimeOffset now)
        => balanceType switch
        {
            AiProviderBalance.OrcaRouter => ParseOrcaRouter(providerId, json, now),
            AiProviderBalance.DeepSeek => ParseDeepSeek(providerId, json, now),
            AiProviderBalance.OpenRouterKey => ParseOpenRouterKey(providerId, json, now),
            AiProviderBalance.AntigravityCli => ParseAntigravityUsage(providerId, json, now),
            _ => ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.Currency, "Unsupported balance provider.", now),
        };

    public static ProviderBalanceSnapshot ParseOrcaRouter(string providerId, string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var p = UnwrapData(doc.RootElement);
        if (p.ValueKind != JsonValueKind.Object)
            return ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.Currency, "Unexpected balance response.", now);

        var total = ReadDecimal(p, "total_balance") ?? ReadDecimal(p, "balance")
                    ?? ReadDecimal(p, "remaining_balance") ?? ReadDecimal(p, "credits");
        if (total is null)
            return ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.Currency, "Balance field missing.", now);

        var granted = ReadDecimal(p, "free_balance") ?? ReadDecimal(p, "granted_balance") ?? ReadDecimal(p, "promotional_balance");
        var toppedUp = ReadDecimal(p, "paid_balance") ?? ReadDecimal(p, "topped_up_balance");
        var currency = ReadString(p, "currency") is { Length: > 0 } c ? c.ToUpperInvariant() : "USD";
        var isAvailable = ReadBool(p, "is_available") ?? (total.Value > 0m);
        return new(providerId, ProviderBalanceKind.Currency, now, CurrencyAvailable: isAvailable,
            Currencies: [new(currency, total.Value, granted, toppedUp)]);
    }

    public static ProviderBalanceSnapshot ParseDeepSeek(string providerId, string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.Currency, "Unexpected balance response.", now);

        var items = new List<ProviderBalanceCurrencyItem>();
        if (root.TryGetProperty("balance_infos", out var infos) && infos.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in infos.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || ReadDecimal(e, "total_balance") is not { } total) continue;
                var currency = ReadString(e, "currency") is { Length: > 0 } c ? c.ToUpperInvariant() : "CNY";
                items.Add(new(currency, total, ReadDecimal(e, "granted_balance"), ReadDecimal(e, "topped_up_balance")));
            }
        }
        return items.Count == 0
            ? ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.Currency, "Balance field missing.", now)
            : new(providerId, ProviderBalanceKind.Currency, now, CurrencyAvailable: ReadBool(root, "is_available") ?? false, Currencies: items);
    }

    public static ProviderBalanceSnapshot ParseOpenRouterKey(string providerId, string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var p = UnwrapData(doc.RootElement);
        if (p.ValueKind != JsonValueKind.Object)
            return ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.KeyLimit, "Unexpected key response.", now);

        var limit = ReadDecimal(p, "limit");
        var remaining = ReadDecimal(p, "limit_remaining");
        var used = ReadDecimal(p, "usage") ?? (limit is not null && remaining is not null ? Math.Max(0m, limit.Value - remaining.Value) : null);
        return used is null
            ? ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.KeyLimit, "Usage field missing.", now)
            : new(providerId, ProviderBalanceKind.KeyLimit, now, KeyUsed: used.Value, KeyLimit: limit, KeyDailyUsed: ReadDecimal(p, "usage_daily"));
    }

    public static ProviderBalanceSnapshot ParseAntigravityUsage(string providerId, string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.QuotaWindows, "Unexpected usage response.", now);

        if (ReadString(root, "status") is { } status && !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            return ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.QuotaWindows, $"CLI returned status '{status}'.", now);

        if (!root.TryGetProperty("command", out var cmd) || cmd.ValueKind != JsonValueKind.Object
            || !cmd.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("groups", out var groupsEl) || groupsEl.ValueKind != JsonValueKind.Array)
            return ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.QuotaWindows, "Quota groups missing.", now);

        var groups = new List<ProviderBalanceQuotaGroup>();
        foreach (var g in groupsEl.EnumerateArray())
        {
            if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("buckets", out var bucketsEl) || bucketsEl.ValueKind != JsonValueKind.Array)
                continue;
            var buckets = new List<ProviderBalanceQuotaBucket>();
            foreach (var b in bucketsEl.EnumerateArray())
            {
                if (b.ValueKind != JsonValueKind.Object || ReadDouble(b, "remaining_fraction") is not { } fraction) continue;
                DateTimeOffset? resetTime = ReadString(b, "reset_time") is { Length: > 0 } raw
                    && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
                        ? dt : null;
                var window = ReadString(b, "window") is { Length: > 0 } w ? w : ReadString(b, "name") ?? "";
                buckets.Add(new(ReadString(b, "id") ?? "", window, Math.Clamp(fraction, 0.0, 1.0), resetTime));
            }
            if (buckets.Count > 0)
                groups.Add(new(ReadString(g, "name") ?? "", buckets));
        }

        return groups.Count == 0
            ? ProviderBalanceSnapshot.CreateError(providerId, ProviderBalanceKind.QuotaWindows, "Quota buckets missing.", now)
            : new(providerId, ProviderBalanceKind.QuotaWindows, now, QuotaGroups: groups);
    }

    private static JsonElement UnwrapData(JsonElement root)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            ? data : root;

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool? ReadBool(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;

    private static decimal? ReadDecimal(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p)
           && ((p.ValueKind == JsonValueKind.Number && p.TryGetDecimal(out var n))
               || (p.ValueKind == JsonValueKind.String && decimal.TryParse(p.GetString(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out n)))
            ? n : null;

    private static double? ReadDouble(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p)
           && ((p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var n))
               || (p.ValueKind == JsonValueKind.String && double.TryParse(p.GetString(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out n)))
            ? n : null;
}

public static class ProviderBalanceFetcher
{
    private const int MaxResponseBytes = 256 * 1024;

    public static Uri? BuildEndpointUri(ModelProvider provider)
    {
        if (provider.Balance is not { IsKnown: true, IsHttp: true } balance || !AiProviderEntry.IsUsableBaseUrl(provider.BaseUrl))
            return null;

        var baseUri = new Uri(provider.BaseUrl.Trim().TrimEnd('/'));
        var path = string.IsNullOrEmpty(balance.Path)
            ? balance.Type switch
            {
                AiProviderBalance.OrcaRouter => "/balance",
                AiProviderBalance.DeepSeek => "/user/balance",
                AiProviderBalance.OpenRouterKey => "/key",
                _ => null,
            }
            : balance.Path;
        if (string.IsNullOrEmpty(path)) return null;

        // DeepSeek serves /user/balance at the origin rather than under /v1.
        var prefix = balance.Type == AiProviderBalance.DeepSeek
            ? baseUri.GetLeftPart(UriPartial.Authority)
            : baseUri.AbsoluteUri;
        return Uri.TryCreate(prefix.TrimEnd('/') + path, UriKind.Absolute, out var uri) ? uri : null;
    }

    public static async Task<ProviderBalanceSnapshot> FetchHttpAsync(
        HttpClient client, ModelProvider provider, CancellationToken cancellationToken = default)
    {
        var kind = ProviderBalanceSnapshot.KindFor(provider.Balance?.Type);
        ProviderBalanceSnapshot Fail(string msg, bool timeout = false)
            => ProviderBalanceSnapshot.CreateError(provider.Id, kind, msg, DateTimeOffset.UtcNow, timeout);

        if (provider.Balance is not { IsKnown: true, IsHttp: true } balance) return Fail("Balance query not supported.");
        var secret = provider.Credential?.Secret;
        if (string.IsNullOrWhiteSpace(secret)) return Fail("Not authenticated.");
        if (BuildEndpointUri(provider) is not { } uri) return Fail("Invalid balance endpoint URL.");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ProviderStaticHeaders.ApplyTo(request, provider.Headers);

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return Fail($"HTTP {(int)response.StatusCode}");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var body = Encoding.UTF8.GetString(await WebFetch.ReadBoundedAsync(stream, MaxResponseBytes, cancellationToken).ConfigureAwait(false));
            return ProviderBalanceParser.Parse(balance.Type, provider.Id, body, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Fail("timeout", timeout: true); }
        catch (InvalidDataException ex) { return Fail(ex.Message); }
        catch (JsonException) { return Fail("Invalid balance response JSON."); }
        catch (HttpRequestException ex) { return Fail(ex.Message); }
    }
}
