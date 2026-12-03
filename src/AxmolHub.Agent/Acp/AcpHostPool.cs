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
    private const int MaxWarmIdleHosts = 4;

    private readonly record struct HostKey(string ProviderId, string Command, string WorkspaceRoot, string EngineRoot, string ConversationId);

    internal sealed class HostSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Retired { get; set; }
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
                    string.IsNullOrEmpty(normalizedEngine) ? null : normalizedEngine).ConfigureAwait(false);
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

    /// <summary>Disposes any cached ACP subprocesses belonging to <paramref name="providerId"/>.</summary>
    public async Task EvictProviderAsync(string providerId)
    {
        if (_disposed != 0) return;
        foreach (var pair in _slots)
        {
            if (!string.Equals(pair.Key.ProviderId, providerId, StringComparison.Ordinal)) continue;
            var slot = pair.Value;
            try { if (!await slot.Gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)) continue; }
            catch { continue; }
            try
            {
                await RetireSlotAsync(pair.Key, slot).ConfigureAwait(false);
            }
            finally
            {
                slot.Gate.Release();
            }
        }
    }

    private async Task EvictIdleAsync()
    {
        var cutoff = DateTimeOffset.UtcNow - IdleLifetime;
        var kept = 0;
        // MCP hosts are conversation-scoped. Bound warm idle processes while leaving active turns alone.
        foreach (var pair in _slots.ToArray().OrderByDescending(p => p.Value.Host?.LastUsedAt))
        {
            var slot = pair.Value;
            if (!slot.Gate.Wait(0)) continue;
            try
            {
                if (slot.Retired) continue;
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
        if (string.IsNullOrWhiteSpace(workingDirectory)) return Environment.CurrentDirectory;
        try { return Path.GetFullPath(workingDirectory); }
        catch { return workingDirectory; }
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
                    if (_recycle || !host.IsAlive)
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
