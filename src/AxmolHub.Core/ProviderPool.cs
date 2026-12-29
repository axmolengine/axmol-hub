using System.Text.Json;

namespace AxmolHub.Core;

public static class ProviderPoolStrategies
{
    public const string Priority = "priority";
    public const string Latency = "latency";

    public static string Normalize(string? strategy)
        => string.Equals(strategy?.Trim(), Latency, StringComparison.OrdinalIgnoreCase)
            ? Latency
            : Priority;
}

public static class ProviderPoolModes
{
    public const string On = "on";
    public const string Off = "off";

    public static string? Normalize(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return null;
        var trimmed = mode.Trim();
        if (string.Equals(trimmed, On, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return On;
        }
        if (string.Equals(trimmed, Off, StringComparison.OrdinalIgnoreCase))
        {
            return Off;
        }
        return null;
    }
}

/// <summary>
/// Normalizes model identifiers so that the same underlying model offered by different providers
/// (for example <c>deepseek/deepseek-v4.1-flash-1214</c> and <c>deepseek-v4.1-flash-1214</c>)
/// matches for same-model failover while preserving each provider's native wire model name.
/// </summary>
public static class ModelIdMatcher
{
    public static string CanonicalId(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return "";
        var trimmed = modelName.Trim();
        var slash = trimmed.LastIndexOf('/');
        if (slash >= 0 && slash < trimmed.Length - 1)
        {
            trimmed = trimmed[(slash + 1)..];
        }
        return trimmed.ToLowerInvariant();
    }

    public static bool Matches(string? left, string? right)
    {
        var a = CanonicalId(left);
        var b = CanonicalId(right);
        return a.Length > 0 && string.Equals(a, b, StringComparison.Ordinal);
    }

    public static string DisplayName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        var trimmed = rawName.Trim();
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : trimmed;
    }
}

public sealed record ProviderPoolCandidate(
    ModelProvider Provider,
    string ModelName,
    double? TtftEwmaMs = null,
    bool IsCoolingDown = false,
    TimeSpan? CooldownRemaining = null,
    string? LastFailureReason = null,
    double? TokensPerSecondEwma = null);

public sealed record ProviderPoolResolution(
    string CanonicalId,
    IReadOnlyList<ProviderPoolCandidate> Candidates,
    int AvailableCount,
    int TotalCount,
    bool HasFailover);

public sealed record ProviderPoolMemberStatus(
    ModelProvider Provider,
    double? TtftEwmaMs,
    bool IsCoolingDown,
    TimeSpan? CooldownRemaining,
    string? LastFailureReason,
    double? TokensPerSecondEwma = null);

public sealed record ProviderPoolCoverageGroup(
    string CanonicalId,
    string DisplayName,
    IReadOnlyList<ProviderPoolCandidate> Candidates,
    int AvailableCount,
    int TotalCount);

public sealed record ProviderPoolMetricSnapshot(
    double? TtftMs,
    double? TokensPerSecond,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Thread-safe runtime router for Provider Pool: tracks per-provider throughput (tok/s) and TTFT EWMA
/// plus temporary failover cooldowns, resolves same-model candidates in priority or speed order, and
/// aggregates cross-provider model coverage.
/// </summary>
public sealed class ProviderPoolRouter
{
    private const double EwmaAlpha = 0.3;
    public static readonly TimeSpan DefaultMetricTtl = TimeSpan.FromDays(7);

    private sealed class MemberState
    {
        public double? TtftMs;
        public double? TokensPerSecond;
        public DateTimeOffset? UpdatedAt;
        public DateTimeOffset? CooldownUntil;
        public string? LastFailureReason;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, MemberState> _states = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;

    public ProviderPoolRouter(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static bool IsPoolEligible(ModelProvider provider)
        => !provider.IsAcp && !string.Equals(provider.Protocol, ModelProtocols.Acp, StringComparison.OrdinalIgnoreCase);

    public static bool IsRoutable(ModelProvider provider)
        => provider.Enabled && provider.IsCallReady && IsPoolEligible(provider);

    public static IEnumerable<string> UsableModelNames(ModelProvider provider)
    {
        var yielded = false;
        foreach (var model in provider.Models)
        {
            if (model.Enabled && !string.IsNullOrWhiteSpace(model.Name))
            {
                yielded = true;
                yield return model.Name;
            }
        }
        if (!yielded && !string.IsNullOrWhiteSpace(provider.Model))
        {
            yield return provider.Model;
        }
    }

    public static int UsableModelCount(ModelProvider provider)
    {
        var count = 0;
        foreach (var _ in UsableModelNames(provider))
        {
            count++;
        }
        return count;
    }

    public static List<string> NormalizePoolIds(
        IEnumerable<string>? ids,
        IReadOnlyList<ModelProvider>? providers = null)
    {
        var result = new List<string>();
        if (ids is null) return result;

        var providerMap = providers is not null ? IndexProviders(providers) : null;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in ids)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !seen.Add(trimmed)) continue;
            if (providerMap is not null)
            {
                if (!providerMap.TryGetValue(trimmed, out var provider) || !IsPoolEligible(provider))
                {
                    continue;
                }
            }
            result.Add(trimmed);
        }
        return result;
    }

    public void RecordSuccess(string providerId, double? ttftMs = null, double? tokensPerSecond = null)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        lock (_gate)
        {
            if (!_states.TryGetValue(providerId, out var state))
            {
                state = new MemberState();
                _states[providerId] = state;
            }
            var updated = false;
            if (ttftMs is { } ttftSample && !double.IsNaN(ttftSample) && !double.IsInfinity(ttftSample))
            {
                var clamped = Math.Max(1.0, ttftSample);
                state.TtftMs = state.TtftMs is { } existing
                    ? existing * (1.0 - EwmaAlpha) + clamped * EwmaAlpha
                    : clamped;
                updated = true;
            }
            if (tokensPerSecond is { } tpsSample && !double.IsNaN(tpsSample) && !double.IsInfinity(tpsSample) && tpsSample > 0)
            {
                var clamped = Math.Clamp(tpsSample, 0.5, 2000.0);
                state.TokensPerSecond = state.TokensPerSecond is { } existing
                    ? existing * (1.0 - EwmaAlpha) + clamped * EwmaAlpha
                    : clamped;
                updated = true;
            }
            if (updated)
            {
                state.UpdatedAt = _clock();
            }
            state.CooldownUntil = null;
            state.LastFailureReason = null;
        }
    }

    public Dictionary<string, ProviderPoolMetricSnapshot> ExportMetrics(TimeSpan? maxAge = null)
    {
        var ttl = maxAge ?? DefaultMetricTtl;
        var now = _clock();
        var result = new Dictionary<string, ProviderPoolMetricSnapshot>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var (providerId, state) in _states)
            {
                if (state.TtftMs is null && state.TokensPerSecond is null) continue;
                var updatedAt = state.UpdatedAt ?? now;
                if (ttl > TimeSpan.Zero && now - updatedAt > ttl) continue;
                result[providerId] = new ProviderPoolMetricSnapshot(state.TtftMs, state.TokensPerSecond, updatedAt);
            }
        }
        return result;
    }

    public void ImportMetrics(IReadOnlyDictionary<string, ProviderPoolMetricSnapshot>? snapshots, TimeSpan? maxAge = null)
    {
        if (snapshots is null || snapshots.Count == 0) return;
        var ttl = maxAge ?? DefaultMetricTtl;
        var now = _clock();
        lock (_gate)
        {
            foreach (var (rawId, snapshot) in snapshots)
            {
                var providerId = rawId?.Trim();
                if (string.IsNullOrEmpty(providerId) || snapshot is null) continue;
                if (ttl > TimeSpan.Zero && now - snapshot.UpdatedAt > ttl) continue;

                double? ttft = snapshot.TtftMs is { } t && !double.IsNaN(t) && !double.IsInfinity(t) && t > 0
                    ? Math.Max(1.0, t)
                    : null;
                double? tps = snapshot.TokensPerSecond is { } s && !double.IsNaN(s) && !double.IsInfinity(s) && s > 0
                    ? Math.Clamp(s, 0.5, 2000.0)
                    : null;
                if (ttft is null && tps is null) continue;

                if (!_states.TryGetValue(providerId, out var state))
                {
                    state = new MemberState();
                    _states[providerId] = state;
                }
                state.TtftMs = ttft;
                state.TokensPerSecond = tps;
                state.UpdatedAt = snapshot.UpdatedAt;
            }
        }
    }

    public void RecordFailure(string providerId, TimeSpan cooldown, string reason)
    {
        if (string.IsNullOrWhiteSpace(providerId) || cooldown <= TimeSpan.Zero) return;
        var until = _clock() + cooldown;
        lock (_gate)
        {
            if (!_states.TryGetValue(providerId, out var state))
            {
                state = new MemberState();
                _states[providerId] = state;
            }
            if (state.CooldownUntil is null || until > state.CooldownUntil.Value)
            {
                state.CooldownUntil = until;
                state.LastFailureReason = reason;
            }
        }
    }

    public void ResetCooldowns(string? providerId = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                foreach (var state in _states.Values)
                {
                    state.CooldownUntil = null;
                    state.LastFailureReason = null;
                }
            }
            else if (_states.TryGetValue(providerId, out var state))
            {
                state.CooldownUntil = null;
                state.LastFailureReason = null;
            }
        }
    }

    public IReadOnlyList<ProviderPoolMemberStatus> GetMemberStatuses(
        IReadOnlyList<ModelProvider> providers,
        IReadOnlyList<string> poolIds)
    {
        var providerById = IndexProviders(providers);

        var now = _clock();
        var list = new List<ProviderPoolMemberStatus>(poolIds.Count);
        lock (_gate)
        {
            foreach (var id in poolIds)
            {
                if (!providerById.TryGetValue(id, out var provider) || !IsPoolEligible(provider))
                {
                    continue;
                }

                _states.TryGetValue(id, out var state);
                var coolingDown = state?.CooldownUntil is { } until && until > now;
                var remaining = coolingDown ? state!.CooldownUntil!.Value - now : (TimeSpan?)null;
                list.Add(new ProviderPoolMemberStatus(
                    provider,
                    state?.TtftMs,
                    coolingDown,
                    remaining,
                    coolingDown ? state?.LastFailureReason : null,
                    state?.TokensPerSecond));
            }
        }
        return list;
    }

    public ProviderPoolResolution ResolveCandidates(
        string? modelName,
        IReadOnlyList<ModelProvider> providers,
        IReadOnlyList<string> poolIds,
        string? strategy)
    {
        var canonical = ModelIdMatcher.CanonicalId(modelName);
        if (canonical.Length == 0 || poolIds.Count == 0 || providers.Count == 0)
            return new ProviderPoolResolution(canonical, [], 0, 0, false);

        return ResolveCandidatesCore(canonical, IndexProviders(providers), poolIds, strategy);
    }

    private ProviderPoolResolution ResolveCandidatesCore(
        string canonical,
        Dictionary<string, ModelProvider> providerById,
        IReadOnlyList<string> poolIds,
        string? strategy)
    {
        var now = _clock();
        var items = new List<(ProviderPoolCandidate Candidate, int OrderIndex)>();
        var orderIndex = 0;

        lock (_gate)
        {
            foreach (var poolId in poolIds)
            {
                if (!providerById.TryGetValue(poolId, out var provider) || !IsRoutable(provider))
                {
                    continue;
                }

                var matchedModel = FindMatchingModel(provider, canonical);
                if (matchedModel is null) continue;

                _states.TryGetValue(provider.Id, out var state);
                var coolingDown = state?.CooldownUntil is { } until && until > now;
                var remaining = coolingDown ? state!.CooldownUntil!.Value - now : (TimeSpan?)null;
                var candidate = new ProviderPoolCandidate(
                    provider,
                    matchedModel,
                    state?.TtftMs,
                    coolingDown,
                    remaining,
                    coolingDown ? state?.LastFailureReason : null,
                    state?.TokensPerSecond);
                items.Add((candidate, orderIndex++));
            }
        }

        if (items.Count == 0)
        {
            return new ProviderPoolResolution(canonical, [], 0, 0, false);
        }

        var normalizedStrategy = ProviderPoolStrategies.Normalize(strategy);
        IEnumerable<(ProviderPoolCandidate Candidate, int OrderIndex)> ordered =
            normalizedStrategy == ProviderPoolStrategies.Latency
                ? items.OrderBy(i => i.Candidate.IsCoolingDown ? 1 : 0)
                       .ThenBy(i => i.Candidate.TokensPerSecondEwma.HasValue ? 0 : (i.Candidate.TtftEwmaMs.HasValue ? 1 : 2))
                       .ThenByDescending(i => i.Candidate.TokensPerSecondEwma ?? 0.0)
                       .ThenBy(i => i.Candidate.TtftEwmaMs ?? double.MaxValue)
                       .ThenBy(i => i.OrderIndex)
                : items.OrderBy(i => i.Candidate.IsCoolingDown ? 1 : 0)
                       .ThenBy(i => i.OrderIndex);

        var candidates = ordered.Select(i => i.Candidate).ToArray();
        var availableCount = candidates.Count(c => !c.IsCoolingDown);
        return new ProviderPoolResolution(
            canonical,
            candidates,
            availableCount,
            candidates.Length,
            candidates.Length >= 2);
    }

    public IReadOnlyList<ProviderPoolCoverageGroup> SummarizeCoverage(
        IReadOnlyList<ModelProvider> providers,
        IReadOnlyList<string> poolIds,
        string? strategy,
        int minProviders = 2)
    {
        if (poolIds.Count == 0 || providers.Count == 0) return [];

        var providerById = IndexProviders(providers);

        var modelDisplayNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var modelCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var poolId in poolIds)
        {
            if (!providerById.TryGetValue(poolId, out var provider) || !IsRoutable(provider))
            {
                continue;
            }

            var seenForProvider = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawModel in UsableModelNames(provider))
            {
                var canonical = ModelIdMatcher.CanonicalId(rawModel);
                if (canonical.Length == 0 || !seenForProvider.Add(canonical)) continue;

                modelCounts[canonical] = modelCounts.GetValueOrDefault(canonical) + 1;
                if (!modelDisplayNames.TryGetValue(canonical, out var existing))
                {
                    modelDisplayNames[canonical] = ModelIdMatcher.DisplayName(rawModel);
                }
                else if (existing.Contains('/') && !rawModel.Contains('/'))
                {
                    modelDisplayNames[canonical] = rawModel.Trim();
                }
            }
        }

        var groups = new List<ProviderPoolCoverageGroup>();
        foreach (var (canonical, count) in modelCounts)
        {
            if (count < minProviders) continue;
            var resolved = ResolveCandidatesCore(canonical, providerById, poolIds, strategy);
            if (resolved.TotalCount < minProviders) continue;
            groups.Add(new ProviderPoolCoverageGroup(
                canonical,
                modelDisplayNames[canonical],
                resolved.Candidates,
                resolved.AvailableCount,
                resolved.TotalCount));
        }

        return groups
            .OrderByDescending(g => g.TotalCount)
            .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static Dictionary<string, ModelProvider> IndexProviders(IReadOnlyList<ModelProvider> providers)
    {
        var map = new Dictionary<string, ModelProvider>(providers.Count, StringComparer.Ordinal);
        foreach (var provider in providers)
            map[provider.Id] = provider;
        return map;
    }

    private static string? FindMatchingModel(ModelProvider provider, string canonicalTarget)
    {
        string? fallback = null;
        foreach (var rawName in UsableModelNames(provider))
        {
            if (!string.Equals(ModelIdMatcher.CanonicalId(rawName), canonicalTarget, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(rawName.Trim(), canonicalTarget, StringComparison.OrdinalIgnoreCase))
            {
                return rawName;
            }
            fallback ??= rawName;
        }
        return fallback;
    }
}

public static class ProviderPoolMetricsStore
{
    public const string FileName = "provider-pool-metrics.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string PathFor(string dataRoot) => Path.Combine(dataRoot, FileName);

    public static Dictionary<string, ProviderPoolMetricSnapshot> Load(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return [];
            return JsonSerializer.Deserialize<Dictionary<string, ProviderPoolMetricSnapshot>>(File.ReadAllText(path))
                   ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void Save(string path, IReadOnlyDictionary<string, ProviderPoolMetricSnapshot> metrics)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string? temp = null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(metrics, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // Best-effort telemetry cache; never fail chat execution on disk I/O errors.
            if (temp is not null)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
    }
}
