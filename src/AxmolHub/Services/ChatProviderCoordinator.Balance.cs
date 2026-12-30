using System.Text.Json;
using AxmolHub.Agent.Acp;
using AxmolHub.Core;

namespace AxmolHub;

internal sealed partial class ChatProviderCoordinator
{
    private static readonly TimeSpan BalanceCacheTtl = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan BalanceQueryTimeout = TimeSpan.FromSeconds(45);

    // Balance queries never share _modelListHttp so offline catalog checks stay strictly isolated.
    private static readonly HttpClient BalanceHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = BalanceQueryTimeout,
    };

    private readonly object _balanceGate = new();
    private readonly Dictionary<string, ProviderBalanceSnapshot> _balanceCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<ProviderBalanceSnapshot?>> _balanceInFlight = new(StringComparer.Ordinal);

    /// <summary>Raised on the UI thread whenever a provider's cached balance/quota state changes.</summary>
    internal event Action<string>? ProviderBalanceChanged;

    /// <summary>Disables automatic network/CLI balance checks while an injected model-list transport is active.</summary>
    internal bool ShouldAutoFetchBalance => _modelListHttp is null;

    internal bool CanQueryProviderBalance(ModelProvider? provider)
        => TryGetQueryableBalance(provider, out _);

    private static bool TryGetQueryableBalance(ModelProvider? provider, out AiProviderBalance balance)
    {
        if (provider?.Balance is { IsKnown: true } declared
            && (declared.Type == AiProviderBalance.AntigravityCli
                ? provider.IsAcp
                  && !provider.AcpPromptAuthFailed
                  && provider.AcpStatus?.State is not (AcpProbeStates.MissingCli or AcpProbeStates.AuthRequired)
                  && AcpProcessHost.ResolveExecutable(provider.EffectiveAcpCommand) is not null
                : provider.IsCallReady && provider.Credential?.HasSecret == true))
        {
            balance = declared;
            return true;
        }
        balance = null!;
        return false;
    }

    internal ProviderBalanceSnapshot? PeekProviderBalance(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        lock (_balanceGate) return _balanceCache.GetValueOrDefault(providerId);
    }

    internal bool IsRefreshingProviderBalance(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return false;
        lock (_balanceGate) return _balanceInFlight.ContainsKey(providerId);
    }

    internal void InvalidateProviderBalance(string? providerId = null)
    {
        List<string> notifyIds;
        lock (_balanceGate)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                notifyIds = [.. _balanceCache.Keys];
                _balanceCache.Clear();
            }
            else
            {
                notifyIds = _balanceCache.Remove(providerId) ? [providerId] : [];
            }
        }
        foreach (var id in notifyIds) RaiseBalanceChanged(id);
    }

    internal Task<ProviderBalanceSnapshot?> FetchProviderBalanceAsync(string providerId, bool force = false)
    {
        var provider = _providerList.FirstOrDefault(p => p.Id == providerId);
        if (provider is null || !TryGetQueryableBalance(provider, out var balance))
            return Task.FromResult<ProviderBalanceSnapshot?>(null);

        Task<ProviderBalanceSnapshot?> task;
        lock (_balanceGate)
        {
            if (!force && _balanceCache.TryGetValue(providerId, out var cached)
                && !cached.IsError && DateTimeOffset.UtcNow - cached.CheckedAt < BalanceCacheTtl)
                return Task.FromResult<ProviderBalanceSnapshot?>(cached);

            if (_balanceInFlight.TryGetValue(providerId, out var existing))
                return existing;

            task = RunBalanceFetchAsync(provider, balance, provider.Credential, provider.BaseUrl, provider.EffectiveAcpCommand);
            if (!task.IsCompleted) _balanceInFlight[providerId] = task;
        }
        RaiseBalanceChanged(providerId);
        return task;
    }

    private async Task<ProviderBalanceSnapshot?> RunBalanceFetchAsync(
        ModelProvider provider, AiProviderBalance balance, ProviderCredential? credential,
        string baseUrl, string acpCommand)
    {
        var kind = ProviderBalanceSnapshot.KindFor(balance.Type);
        ProviderBalanceSnapshot? result = null;
        try
        {
            if (balance.Type == AiProviderBalance.AntigravityCli)
            {
                var (ok, stdout, error, timedOut) = await AcpProcessHost.RunOneShotCommandAsync(
                    provider, ["-p", "/usage", "--output-format", "json"], BalanceQueryTimeout);
                result = ok
                    ? ProviderBalanceParser.ParseAntigravityUsage(provider.Id, stdout, DateTimeOffset.UtcNow)
                    : ProviderBalanceSnapshot.CreateError(provider.Id, kind, error, DateTimeOffset.UtcNow, timedOut);
            }
            else
            {
                result = await ProviderBalanceFetcher.FetchHttpAsync(BalanceHttp, provider);
            }
        }
        catch (JsonException) { result = ProviderBalanceSnapshot.CreateError(provider.Id, kind, "Invalid usage response JSON.", DateTimeOffset.UtcNow); }
        catch (Exception ex) { result = ProviderBalanceSnapshot.CreateError(provider.Id, kind, ex.Message, DateTimeOffset.UtcNow); }
        finally
        {
            // Resumes on the UI thread (no ConfigureAwait(false)), matching RefreshModelsAsync.
            var stale = !_providerList.Contains(provider)
                        || !ReferenceEquals(provider.Credential, credential)
                        || !string.Equals(provider.BaseUrl, baseUrl, StringComparison.Ordinal)
                        || !string.Equals(provider.EffectiveAcpCommand, acpCommand, StringComparison.Ordinal);
            lock (_balanceGate)
            {
                _balanceInFlight.Remove(provider.Id);
                if (stale)
                {
                    result = null;
                }
                else if (result is not null
                         && (!result.IsError
                             || !_balanceCache.TryGetValue(provider.Id, out var existing)
                             || existing.IsError))
                {
                    // Preserve the previous successful snapshot when a refresh fails so all views keep showing the last known balance.
                    _balanceCache[provider.Id] = result;
                }
            }
            RaiseBalanceChanged(provider.Id);
        }
        return result;
    }

    private void RaiseBalanceChanged(string providerId)
    {
        if (ProviderBalanceChanged is null) return;
        Execution?.RaiseOnUi(() => ProviderBalanceChanged?.Invoke(providerId));
    }
}
