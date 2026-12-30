using System.Collections.Concurrent;
using AxmolHub.Core;

namespace AxmolHub.Agent.Acp;

/// <summary>
/// Maintains warm <see cref="AcpProcessHost"/> instances keyed by provider, command, workspace and, when using
/// the MCP bridge, conversation. This keeps live workspace grants isolated while avoiding repeated CLI startup.
/// </summary>
public sealed class AcpHostPool : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProbeIdleLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProbeCacheLifetime = TimeSpan.FromMinutes(10);
    private const int MaxWarmIdleHosts = 4;
    private const string ProbeSlotConversationId = "__acp_probe__";

    private readonly record struct HostKey(string ProviderId, string Command, string WorkspaceRoot, string EngineRoot, string ConversationId);
    private sealed record CachedProbe(string Command, AiProviderAcp Acp, AcpProbeStatus Status, ModelCapabilityBatch Batch, DateTimeOffset ObservedAt);

    internal sealed class HostSlot
    {
        private volatile bool _retired;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Retired { get => _retired; set => _retired = value; }
        public AcpProcessHost? Host { get; set; }
        public AcpWorkspaceMcp? WorkspaceMcp { get; set; }
        public bool HasWorkspaceMap { get; set; }
        public string? LastContext { get; set; }
        public AcpSessionInfo? ActiveSession { get; set; }
        public AcpSessionMode? KnownMode { get; set; }
        public string? KnownThoughtLevelConfigId { get; set; }
        public HashSet<string> PlanningSessionIds { get; } = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<HostKey, HostSlot> _slots = new();
    private readonly ConcurrentDictionary<string, CachedProbe> _probeCache = new(StringComparer.Ordinal);
    private int _disposed;
    private readonly Timer _maintenance;
    private int _sweeping;

    public AcpHostPool()
    {
        _maintenance = new Timer(state => { _ = SweepAsync(); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private async Task SweepAsync()
    {
        if (_disposed != 0 || Interlocked.Exchange(ref _sweeping, 1) != 0) return;
        try { await EvictIdleAsync().ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"ACP idle cleanup: {ex.Message}"); }
        finally { Volatile.Write(ref _sweeping, 0); }
    }

    public async Task<AcpLease> AcquireAsync(
        ModelProvider provider,
        string workingDirectory,
        CancellationToken cancellationToken,
        string? engineRoot = null,
        string? conversationId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!provider.IsAcp || provider.Acp is not { IsUsable: true } acp)
            throw new InvalidOperationException($"Provider '{provider.Name}' is not configured for ACP.");

        await EvictIdleAsync().ConfigureAwait(false);

        var command = provider.EffectiveAcpCommand;
        var normalizedCwd = NormalizeCwd(workingDirectory);
        var normalizedEngine = string.IsNullOrWhiteSpace(engineRoot) ? "" : NormalizeCwd(engineRoot);
        var key = new HostKey(provider.Id, command, normalizedCwd, normalizedEngine, conversationId ?? "");
        HostSlot slot;
        while (true)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            slot = _slots.GetOrAdd(key, _ => new HostSlot());
            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!slot.Retired) break;
            slot.Gate.Release();
        }
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (slot.Host is null || !slot.Host.IsAlive)
            {
                await ResetSlotAsync(slot).ConfigureAwait(false);

                slot.Host = await AcpProcessHost.StartAsync(
                    command,
                    acp.Args,
                    normalizedCwd,
                    enableFsCapabilities: true,
                    cancellationToken,
                    string.IsNullOrEmpty(normalizedEngine) ? null : normalizedEngine,
                    acp.Env).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
            }

            if (!string.IsNullOrWhiteSpace(conversationId))
                slot.WorkspaceMcp ??= new AcpWorkspaceMcp(conversationId);
            slot.Host.LastUsedAt = DateTimeOffset.UtcNow;
            return new AcpLease(slot);
        }
        catch
        {
            try
            {
                if (_disposed != 0) await RetireSlotAsync(key, slot).ConfigureAwait(false);
            }
            finally { slot.Gate.Release(); }
            throw;
        }
    }

    /// <summary>
    /// Probes an ACP provider by returning a fresh cached result when available, otherwise reusing an idle
    /// warm host in this pool or starting and retaining a warm control host instead of spawning and killing
    /// a disposable subprocess on every settings check.
    /// </summary>
    public async Task<ModelCapabilityBatch> ProbeAsync(
        ModelProvider provider,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var (acp, command, resolved, prepError) = await AcpProcessHost.TryPrepareAcpAsync(
            provider, includeInstallHint: true, cancellationToken).ConfigureAwait(false);
        if (acp is null)
        {
            _probeCache.TryRemove(provider.Id, out _);
            return ModelCapabilityBatch.Unreachable(prepError!);
        }

        var authHint = $"'{command}' is not signed in yet. Use browser sign-in below or run '{command}' in a terminal.";
        if (!forceRefresh
            && _probeCache.TryGetValue(provider.Id, out var cached)
            && string.Equals(cached.Command, command, StringComparison.Ordinal)
            && AiProviderAcp.ConfigEquals(cached.Acp, acp)
            && DateTimeOffset.UtcNow - cached.ObservedAt < ProbeCacheLifetime)
        {
            if (provider.AcpStatus is { State: AcpProbeStates.AuthRequired, AuthFailedOnPrompt: true } priorAuth)
                return ModelCapabilityBatch.Unreachable(priorAuth.Message ?? authHint);
            if (provider.AcpStatus is null)
                AcpProcessHost.RecordProbeStatus(provider, command, cached.Status, cancellationToken);
            return cached.Batch;
        }

        try
        {
            await EvictIdleAsync().ConfigureAwait(false);
            var probeCwd = NormalizeCwd(AcpProcessHost.ResolveWorkingDirectory());

            // Prefer reusing an existing idle warm host for this provider+command (probe slot first, then any idle
            // workspace slot) so we neither spawn duplicate CLIs nor kill a young process mid-startup.
            var probeKey = new HostKey(provider.Id, command, probeCwd, "", ProbeSlotConversationId);
            HostSlot? reusedSlot = null;
            if (_slots.TryGetValue(probeKey, out var probeSlot) && probeSlot.Gate.Wait(0))
            {
                if (!probeSlot.Retired && probeSlot.Host is { IsAlive: true })
                    reusedSlot = probeSlot;
                else
                    probeSlot.Gate.Release();
            }
            if (reusedSlot is null)
            {
                foreach (var pair in _slots)
                {
                    if (pair.Key == probeKey
                        || !string.Equals(pair.Key.ProviderId, provider.Id, StringComparison.Ordinal)
                        || !string.Equals(pair.Key.Command, command, StringComparison.Ordinal))
                        continue;
                    var candidate = pair.Value;
                    if (!candidate.Gate.Wait(0)) continue;
                    if (!candidate.Retired && candidate.ActiveSession is null && candidate.Host is { IsAlive: true })
                    {
                        reusedSlot = candidate;
                        break;
                    }
                    candidate.Gate.Release();
                }
            }

            if (reusedSlot is not null)
            {
                try
                {
                    return await RunProbeOnSlotAsync(reusedSlot, provider, acp, command, probeCwd, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is AcpProcessExitedException or IOException)
                {
                    // Idle warm host died before/during session/new; fall through to start a fresh probe host.
                }
                finally
                {
                    reusedSlot.Gate.Release();
                }
            }

            // No idle warm host exists yet: acquire/create the dedicated warm probe slot and keep it alive in the pool.
            HostSlot slot;
            while (true)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                slot = _slots.GetOrAdd(probeKey, _ => new HostSlot());
                await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!slot.Retired) break;
                slot.Gate.Release();
            }
            try
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                if (slot.Host is null || !slot.Host.IsAlive)
                {
                    await ResetSlotAsync(slot).ConfigureAwait(false);
                    slot.Host = await AcpProcessHost.StartResolvedAsync(
                        resolved!,
                        acp.Args,
                        probeCwd,
                        enableFsCapabilities: false,
                        cancellationToken,
                        extraEnv: acp.Env).ConfigureAwait(false);
                    ObjectDisposedException.ThrowIf(_disposed != 0, this);
                }

                return await RunProbeOnSlotAsync(slot, provider, acp, command, probeCwd, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (_disposed != 0)
                    await RetireSlotAsync(probeKey, slot).ConfigureAwait(false);
                slot.Gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ModelCapabilityBatch.Unreachable("ACP agent check was cancelled.");
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            _probeCache.TryRemove(provider.Id, out _);
            var err = $"ACP CLI '{command}' failed to start: {ex.Message}";
            AcpProcessHost.RecordProbeStatus(provider, command, new AcpProbeStatus(AcpProbeStates.Error, err), cancellationToken);
            return ModelCapabilityBatch.Unreachable(err);
        }
    }

    private async Task<ModelCapabilityBatch> RunProbeOnSlotAsync(
        HostSlot slot,
        ModelProvider provider,
        AiProviderAcp acp,
        string command,
        string probeCwd,
        CancellationToken cancellationToken)
    {
        var host = slot.Host!;
        host.LastUsedAt = DateTimeOffset.UtcNow;
        try
        {
            var batch = await AcpProcessHost.ProbeOnHostAsync(host, provider, command, probeCwd, cancellationToken)
                .ConfigureAwait(false);
            host.LastUsedAt = DateTimeOffset.UtcNow;
            if (!host.IsAlive)
                await ResetSlotAsync(slot).ConfigureAwait(false);

            if (batch.Reachable && provider.AcpStatus is { State: AcpProbeStates.Ready } status)
                _probeCache[provider.Id] = new CachedProbe(command, acp.Clone(), status, batch, DateTimeOffset.UtcNow);
            else
                _probeCache.TryRemove(provider.Id, out _);
            return batch;
        }
        catch
        {
            _probeCache.TryRemove(provider.Id, out _);
            if (slot.Host is { IsAlive: false })
                await ResetSlotAsync(slot).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Invalidates any cached probe result for <paramref name="providerId"/> without killing active hosts.</summary>
    public void InvalidateProbeCache(string providerId) => _probeCache.TryRemove(providerId, out _);

    /// <summary>Disposes any cached ACP subprocesses and probe metadata belonging to <paramref name="providerId"/>.</summary>
    public async Task EvictProviderAsync(string providerId)
    {
        _probeCache.TryRemove(providerId, out _);
        if (_disposed != 0) return;
        var targets = _slots
            .Where(pair => string.Equals(pair.Key.ProviderId, providerId, StringComparison.Ordinal))
            .ToArray();
        foreach (var pair in targets)
        {
            pair.Value.Retired = true;
            _slots.TryRemove(pair);
        }
        foreach (var pair in targets)
        {
            var slot = pair.Value;
            try { if (!await slot.Gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)) continue; }
            catch { continue; }
            try
            {
                await ResetSlotAsync(slot).ConfigureAwait(false);
            }
            finally
            {
                slot.Gate.Release();
            }
        }
    }

    private async Task EvictIdleAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var kept = 0;
        // Keep workspace hosts ahead of probe-only slots so Settings probes never displace active chat sessions.
        foreach (var pair in _slots.ToArray()
                     .OrderBy(p => p.Key.ConversationId == ProbeSlotConversationId ? 1 : 0)
                     .ThenByDescending(p => p.Value.Host?.LastUsedAt))
        {
            var slot = pair.Value;
            if (!slot.Gate.Wait(0)) continue;
            try
            {
                if (slot.Retired) continue;
                var cutoff = pair.Key.ConversationId == ProbeSlotConversationId ? now - ProbeIdleLifetime : now - IdleLifetime;
                if (slot.Host is not { } host || !host.IsAlive || host.LastUsedAt < cutoff || kept >= MaxWarmIdleHosts)
                    await RetireSlotAsync(pair.Key, slot).ConfigureAwait(false);
                else
                    kept++;
            }
            finally
            {
                slot.Gate.Release();
            }
        }
    }

    private static string NormalizeCwd(string workingDirectory)
    {
        var resolved = AcpProcessHost.ResolveWorkingDirectory(workingDirectory);
        try { return Path.GetFullPath(resolved); }
        catch { return resolved; }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _maintenance.Dispose();
        foreach (var pair in _slots)
        {
            var slot = pair.Value;
            if (slot.Gate.Wait(0))
                await RetireHeldSlotAsync(pair.Key, slot).ConfigureAwait(false);
            else
                _ = RetireWhenReleasedAsync(pair.Key, slot);
        }
    }

    // An active lease may be waiting for the UI thread during shutdown. Never release a gate we did not acquire.
    private async Task RetireWhenReleasedAsync(HostKey key, HostSlot slot)
    {
        await slot.Gate.WaitAsync().ConfigureAwait(false);
        await RetireHeldSlotAsync(key, slot).ConfigureAwait(false);
    }

    private async Task RetireHeldSlotAsync(HostKey key, HostSlot slot)
    {
        try { await RetireSlotAsync(key, slot).ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"ACP shutdown cleanup: {ex.Message}"); }
        finally { slot.Gate.Release(); }
    }

    private async Task RetireSlotAsync(HostKey key, HostSlot slot)
    {
        slot.Retired = true;
        _slots.TryRemove(new KeyValuePair<HostKey, HostSlot>(key, slot));
        await ResetSlotAsync(slot).ConfigureAwait(false);
    }

    private static async Task ResetSlotAsync(HostSlot slot)
    {
        slot.WorkspaceMcp?.Dispose();
        slot.WorkspaceMcp = null;
        slot.HasWorkspaceMap = false;
        slot.LastContext = null;
        if (slot.Host is not { } host) return;
        slot.Host = null;
        slot.ActiveSession = null;
        slot.KnownMode = null;
        slot.KnownThoughtLevelConfigId = null;
        slot.PlanningSessionIds.Clear();
        await host.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Exclusive turn-scoped lease on a warm <see cref="AcpProcessHost"/>.</summary>
    public sealed class AcpLease : IAsyncDisposable
    {
        private readonly HostSlot _slot;
        private int _released;
        private bool _recycle;

        internal AcpLease(HostSlot slot) => _slot = slot;

        public AcpProcessHost Host => _slot.Host!;

        public AcpSessionInfo? ActiveSession => _slot.ActiveSession;
        internal AcpWorkspaceMcp? WorkspaceMcp => _slot.WorkspaceMcp;
        internal bool HasWorkspaceMap { get => _slot.HasWorkspaceMap; set => _slot.HasWorkspaceMap = value; }
        internal string? LastContext { get => _slot.LastContext; set => _slot.LastContext = value; }

        internal AcpSessionInfo HydrateSession(AcpSessionInfo info, bool fromLoad)
        {
            if (info.Mode is { } parsedMode)
            {
                if (parsedMode.AgentId is null && _slot.KnownMode is { AgentId: { Length: > 0 } knownAgent } known
                    && known.ConfigId == parsedMode.ConfigId && known.PlanId == parsedMode.PlanId)
                {
                    parsedMode = new AcpSessionMode(parsedMode.ConfigId, parsedMode.PlanId, knownAgent, parsedMode.RestoreAfterPlan);
                    info = info with { Mode = parsedMode };
                }
                if (parsedMode.AgentId is not null || _slot.KnownMode is null)
                    _slot.KnownMode = parsedMode.Clone(restoreAfterPlan: false);
            }
            else if (fromLoad && _slot.KnownMode is { } knownMode)
            {
                info = info with { Mode = knownMode.Clone(_slot.PlanningSessionIds.Contains(info.SessionId)) };
            }

            if (info.ThoughtLevelConfigId is not null)
                _slot.KnownThoughtLevelConfigId = info.ThoughtLevelConfigId;
            else if (fromLoad && _slot.KnownThoughtLevelConfigId is { } knownEffort)
                info = info with { ThoughtLevelConfigId = knownEffort };

            _slot.HasWorkspaceMap = false;
            _slot.LastContext = null;
            _slot.ActiveSession = info;
            SyncPlanningState(info);
            return info;
        }

        internal void SyncPlanningState(AcpSessionInfo info)
        {
            if (info.Mode is not { } mode) return;
            if (mode.RestoreAfterPlan) _slot.PlanningSessionIds.Add(info.SessionId);
            else _slot.PlanningSessionIds.Remove(info.SessionId);
        }

        /// <summary>Marks the host for disposal when released (for example after a forced cancel or protocol desync).</summary>
        public void MarkForRecycle() => _recycle = true;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            try
            {
                _slot.WorkspaceMcp?.EndTurn();
                if (_slot.Host is { } host)
                {
                    host.Connection.OnNotification = null;
                    host.Connection.OnRequest = null;
                    host.LastUsedAt = DateTimeOffset.UtcNow;
                    if (_recycle || _slot.Retired || !host.IsAlive)
                        await ResetSlotAsync(_slot).ConfigureAwait(false);
                }
            }
            finally
            {
                _slot.Gate.Release();
            }
        }
    }
}
