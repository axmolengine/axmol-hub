using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AxmolHub.Agent;
using AxmolHub.Core;
using static AxmolHub.ChatWorkspace;

namespace AxmolHub;

internal sealed partial class ChatExecutionCoordinator
{
    private readonly ProviderPoolRouter _providerPoolRouter = new();
    private readonly object _poolMetricsSaveGate = new();

    private void LoadProviderPoolMetrics()
    {
        if (string.IsNullOrWhiteSpace(_dataRoot)) return;
        var loaded = ProviderPoolMetricsStore.Load(ProviderPoolMetricsStore.PathFor(_dataRoot));
        if (loaded.Count > 0) _providerPoolRouter.ImportMetrics(loaded);
    }

    private void SaveProviderPoolMetrics()
    {
        if (string.IsNullOrWhiteSpace(_dataRoot)) return;
        var path = ProviderPoolMetricsStore.PathFor(_dataRoot);
        lock (_poolMetricsSaveGate)
        {
            var snapshot = _providerPoolRouter.ExportMetrics();
            ProviderPoolMetricsStore.Save(path, snapshot);
        }
    }

    /// <summary>
    /// Raised when Provider Pool automatically fails over from one provider to another
    /// before any visible output has been emitted: (conversationId, fromProvider, toProvider, reason).
    /// </summary>
    internal Action<string, string, string, string>? ProviderPoolSwitched;

    internal void RaiseProviderPoolSwitched(string conversationId, string fromProvider, string toProvider, string reason)
        => RaiseOnUi(() => ProviderPoolSwitched?.Invoke(conversationId, fromProvider, toProvider, reason));

    internal IReadOnlyList<string> ProviderPoolIds
        => ProviderPoolRouter.NormalizePoolIds(PreferencesProvider?.Invoke()?.ProviderPoolIds, Providers.Providers);

    internal bool IsInProviderPool(string providerId)
        => !string.IsNullOrWhiteSpace(providerId)
           && ProviderPoolIds.Contains(providerId, StringComparer.Ordinal);

    internal bool AddToProviderPool(string providerId)
    {
        var provider = Providers.Providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));
        if (provider is null) return false;

        return UpdatePreferences(preferences =>
        {
            var current = ProviderPoolRouter.NormalizePoolIds(preferences.ProviderPoolIds, Providers.Providers);
            if (current.Any(id => string.Equals(id, providerId, StringComparison.Ordinal))) return false;
            current.Add(providerId);
            preferences.ProviderPoolIds = current;
            return true;
        });
    }

    internal bool RemoveFromProviderPool(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return false;

        return UpdatePreferences(preferences =>
        {
            var current = ProviderPoolRouter.NormalizePoolIds(preferences.ProviderPoolIds, Providers.Providers);
            if (current.RemoveAll(id => string.Equals(id, providerId, StringComparison.Ordinal)) == 0) return false;
            preferences.ProviderPoolIds = current;
            return true;
        });
    }

    internal bool MoveInProviderPool(string providerId, int delta)
    {
        if (string.IsNullOrWhiteSpace(providerId) || delta == 0) return false;

        return UpdatePreferences(preferences =>
        {
            var current = ProviderPoolRouter.NormalizePoolIds(preferences.ProviderPoolIds, Providers.Providers);
            var index = current.FindIndex(id => string.Equals(id, providerId, StringComparison.Ordinal));
            if (index < 0) return false;

            var target = Math.Clamp(index + delta, 0, current.Count - 1);
            if (target == index) return false;

            current.RemoveAt(index);
            current.Insert(target, providerId);
            preferences.ProviderPoolIds = current;
            return true;
        });
    }

    internal string ProviderPoolStrategy
        => ProviderPoolStrategies.Normalize(PreferencesProvider?.Invoke()?.ProviderPoolStrategy);

    internal bool SetProviderPoolStrategy(string strategy)
    {
        var normalized = ProviderPoolStrategies.Normalize(strategy);
        return UpdatePreferences(preferences =>
        {
            if (string.Equals(ProviderPoolStrategies.Normalize(preferences.ProviderPoolStrategy), normalized, StringComparison.Ordinal))
                return false;
            preferences.ProviderPoolStrategy = normalized;
            return true;
        });
    }

    internal bool DefaultProviderPoolEnabled
        => PreferencesProvider?.Invoke()?.DefaultProviderPoolEnabled ?? false;

    internal bool SetDefaultProviderPoolEnabled(bool enabled)
        => UpdatePreferences(preferences =>
        {
            if (preferences.DefaultProviderPoolEnabled == enabled) return false;
            preferences.DefaultProviderPoolEnabled = enabled;
            return true;
        });

    internal bool IsProviderPoolEnabledFor(string conversationId)
        => ResolvePoolToggle(Sessions.Registry.Peek(conversationId)?.ProviderPoolMode);

    internal bool ActiveProviderPoolEnabled
        => Sessions.Active is { } session
            ? ResolvePoolToggle(Sessions.Registry.Peek(session.Id)?.ProviderPoolMode ?? session.ProviderPoolMode)
            : ResolvePoolToggle(Sessions.SelectedProviderPoolMode);

    private bool ResolvePoolToggle(string? rawMode)
        => ProviderPoolModes.Normalize(rawMode) switch
        {
            ProviderPoolModes.On => true,
            ProviderPoolModes.Off => false,
            _ => DefaultProviderPoolEnabled,
        };

    internal bool SetProviderPoolEnabled(string conversationId, bool enabled)
    {
        var mode = enabled ? ProviderPoolModes.On : ProviderPoolModes.Off;
        if (!Sessions.Registry.TryUpdate(conversationId, conversation => conversation.ProviderPoolMode = mode))
            return false;
        Changed?.Invoke();
        return true;
    }

    internal bool SelectProviderPoolEnabled(bool enabled)
    {
        if (Sessions.Active is { } session) return SetProviderPoolEnabled(session.Id, enabled);
        Sessions.SelectedProviderPoolMode = enabled ? ProviderPoolModes.On : ProviderPoolModes.Off;
        Changed?.Invoke();
        return true;
    }

    internal void ResetProviderPoolCooldowns()
    {
        _providerPoolRouter.ResetCooldowns();
        Changed?.Invoke();
    }

    internal IReadOnlyList<ProviderPoolMemberStatus> ProviderPoolMemberStatuses
        => _providerPoolRouter.GetMemberStatuses(Providers.Providers, ProviderPoolIds);

    internal IReadOnlyList<ProviderPoolCoverageGroup> ProviderPoolCoverage
        => _providerPoolRouter.SummarizeCoverage(Providers.Providers, ProviderPoolIds, ProviderPoolStrategy);

    /// <summary>
    /// Resolves pool candidates for the given model choice. Only choices whose selected provider is
    /// itself a member of the pool participate in pooled routing — explicitly selecting a non-pool
    /// provider stays direct so the user's choice is never silently hijacked.
    /// </summary>
    internal ProviderPoolResolution ResolveProviderPoolForModel(ChatModelOption? choice)
    {
        if (choice is null || !IsInProviderPool(choice.Provider.Id))
            return new ProviderPoolResolution("", [], 0, 0, false);

        return _providerPoolRouter.ResolveCandidates(
            choice.ModelName,
            Providers.Providers,
            ProviderPoolIds,
            ProviderPoolStrategy);
    }

    internal ProviderPoolResolution ResolveProviderPoolForActive()
        => ResolveProviderPoolForModel(Sessions.Active is { } session
            ? Providers.ModelFor(session.Id)
            : Providers.SelectedChatModel);

    internal ProviderPoolResolution ResolveProviderPoolFor(string conversationId)
        => ResolveProviderPoolForModel(Providers.ModelFor(conversationId));

    internal ProviderPoolResolution ResolveProviderPoolFor(string? providerId, string? modelName)
        => ResolveProviderPoolForModel(Providers.FindChatModel(providerId, modelName));

    private IReadOnlyList<ProviderPoolCandidate> ResolvePoolCandidatesForRun(
        string conversationId, ChatRequest primaryRequest, bool excludeAcp = false)
    {
        if (!IsProviderPoolEnabledFor(conversationId) || !IsInProviderPool(primaryRequest.Provider.Id))
        {
            return [];
        }

        var candidates = _providerPoolRouter.ResolveCandidates(
            primaryRequest.ModelName,
            Providers.Providers,
            ProviderPoolIds,
            ProviderPoolStrategy).Candidates;

        return excludeAcp
            ? candidates.Where(c => !c.Provider.IsAcp).ToArray()
            : candidates;
    }

    /// <summary>
    /// Streams a segment with Provider Pool routing and pre-output failover when enabled.
    /// While another pool candidate remains, the current attempt fast-fails without transport retries
    /// so 429/5xx switches immediately; only the final candidate uses the normal retry budget.
    /// </summary>
    private async Task<ChatRequest> StreamWithProviderPoolAsync(
        ChatRequest initialRequest,
        ConversationRun run,
        ConversationRun paintTarget,
        bool mayRecover,
        ParallelMemberContext? parallel)
    {
        Task<ChatRequest?> PrepareCandidateRequestAsync(ProviderPoolCandidate candidate)
            => ReadOnUiAsync(() => PrepareRequest(
                run.ConversationId,
                parallel is not null ? 0 : run.SteerCount,
                memberOverride: parallel?.Member,
                historyOverride: parallel?.SnapshotHistory,
                modelOverride: new ChatModelOption(candidate.Provider, candidate.ModelName)));

        var request = initialRequest;
        IReadOnlyList<ProviderPoolCandidate> candidates = [];
        if (mayRecover && IsProviderPoolEnabledFor(run.ConversationId))
        {
            candidates = await ReadOnUiAsync(() =>
                ResolvePoolCandidatesForRun(run.ConversationId, request, excludeAcp: parallel is not null))
                .ConfigureAwait(false);
            if (candidates.Count > 0
                && (!string.Equals(candidates[0].Provider.Id, request.Provider.Id, StringComparison.Ordinal)
                    || !string.Equals(candidates[0].ModelName, request.ModelName, StringComparison.OrdinalIgnoreCase)))
            {
                if (await PrepareCandidateRequestAsync(candidates[0]).ConfigureAwait(false) is { } routed)
                {
                    request = routed;
                }
            }
        }

        run.SetRequestSelection(request.Provider.Name + " · " + request.ModelName,
            request.Reasoning ?? ChatReasoningEfforts.Default);
        if (parallel is not null) SchedulePaint(paintTarget);

        var attempts = candidates.Count > 0 ? candidates.Count : 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var hasNextCandidate = candidates.Count > 0 && attempt + 1 < attempts;
            var speedProbe = new PoolSpeedProbe();
            try
            {
                await foreach (var chunk in StreamAsync(request, run, parallel?.Sink,
                        fastFailForPool: hasNextCandidate, speedProbe: speedProbe)
                    .ConfigureAwait(false))
                {
                    speedProbe.NoteToken(chunk.Length);
                    run.AppendText(chunk);
                    SchedulePaint(paintTarget);
                }

                if (!run.StopRequested
                    && run.Phase != RunPhase.AwaitingApproval
                    && (run.LiveText.Length > 0 || run.LiveReasoning.Length > 0 || run.SegmentToolCalls > 0))
                {
                    var pureGeneration = run.SegmentToolCalls == 0;
                    var ttftMs = pureGeneration ? speedProbe.FirstTokenMs : null;
                    var tokensPerSecond = pureGeneration ? speedProbe.TokensPerSecond : null;
                    _providerPoolRouter.RecordSuccess(
                        request.Provider.Id,
                        ttftMs: ttftMs,
                        tokensPerSecond: tokensPerSecond);
                    if (ttftMs.HasValue || tokensPerSecond.HasValue)
                    {
                        SaveProviderPoolMetrics();
                    }
                }
                return request;
            }
            catch (Exception ex) when (candidates.Count > 0
                && !run.StopRequested
                && run.Phase != RunPhase.AwaitingApproval
                && ExtractFailoverCooldown(ex, run, request.Provider.IsAcp) is { } failover)
            {
                _providerPoolRouter.RecordFailure(request.Provider.Id, failover.Cooldown, failover.Reason);
                var exposed = run.LiveText.Length > 0 || run.LiveReasoning.Length > 0 || run.SegmentToolCalls > 0;
                if (exposed || !hasNextCandidate)
                {
                    RaiseOnUi(() => Changed?.Invoke());
                    throw;
                }

                // Clear any stale retry-wait indicator, reset retry budget, and rearm fired idle deadline.
                run.EndRetryWait();
                run.RequestRetriesUsed = 0;
                if (run.DeadlineFired) run.RearmDeadlineForFailover();

                var next = candidates[attempt + 1];
                var previousName = request.Provider.Name;
                Audit(run.ConversationId,
                    $"Provider Pool failover: {previousName} -> {next.Provider.Name} ({failover.Reason}, cooldown {failover.Cooldown.TotalSeconds:0}s)");
                RaiseProviderPoolSwitched(run.ConversationId, previousName, next.Provider.Name, failover.Reason);

                var nextRequest = await PrepareCandidateRequestAsync(next).ConfigureAwait(false);
                if (nextRequest is null) throw;

                request = nextRequest.Value;
                run.SetRequestSelection(request.Provider.Name + " · " + request.ModelName,
                    request.Reasoning ?? ChatReasoningEfforts.Default);
                if (parallel is not null) SchedulePaint(paintTarget);
            }
        }

        return request;
    }

    private static (TimeSpan Cooldown, string Reason)? ExtractFailoverCooldown(
        Exception exception, ConversationRun run, bool isAcp)
    {
        if (exception is OperationCanceledException && !run.StopRequested && run.DeadlineFired)
            return (TimeSpan.FromSeconds(45), "timeout");

        if (exception is ProviderCooldownException cooldownEx)
            return (cooldownEx.Delay > TimeSpan.Zero ? cooldownEx.Delay : TimeSpan.FromSeconds(60), "cooldown");

        if (exception is RequestRetryException retryEx)
        {
            if (retryEx.Partial) return null;
            return retryEx.InnerException is not null
                   && ProviderFailure.FailoverCooldown(retryEx.InnerException) is { } inner
                ? inner
                : (TimeSpan.FromSeconds(45), "retry-exhausted");
        }

        if (isAcp && (exception is FileNotFoundException
            || (exception is InvalidOperationException
                && (exception.Message.Contains("Failed to launch ACP CLI", StringComparison.OrdinalIgnoreCase)
                    || exception.Message.Contains("not configured for ACP", StringComparison.OrdinalIgnoreCase)))))
        {
            return (TimeSpan.FromMinutes(5), "ACP launch");
        }

        return ProviderFailure.FailoverCooldown(exception);
    }

    private sealed class PoolSpeedProbe
    {
        private readonly long _startTicks = Stopwatch.GetTimestamp();
        private long _firstTokenTicks;
        private long _lastTokenTicks;
        private int _reportedOutputTokens;
        private int _estimatedChars;

        internal void NoteToken(int chars = 0)
        {
            var now = Stopwatch.GetTimestamp();
            Interlocked.CompareExchange(ref _firstTokenTicks, now, 0);
            Volatile.Write(ref _lastTokenTicks, now);
            if (chars > 0) Interlocked.Add(ref _estimatedChars, chars);
        }

        internal void NoteUsage(int outputTokens)
        {
            if (outputTokens > 0) Volatile.Write(ref _reportedOutputTokens, outputTokens);
        }

        internal double? FirstTokenMs
        {
            get
            {
                var first = Volatile.Read(ref _firstTokenTicks);
                return first == 0 ? null : Stopwatch.GetElapsedTime(_startTicks, first).TotalMilliseconds;
            }
        }

        internal double? TokensPerSecond
        {
            get
            {
                var first = Volatile.Read(ref _firstTokenTicks);
                if (first == 0) return null;
                var last = Volatile.Read(ref _lastTokenTicks);
                var genSeconds = Stopwatch.GetElapsedTime(first, last).TotalSeconds;
                if (genSeconds < 0.12) return null;
                var reported = Volatile.Read(ref _reportedOutputTokens);
                var tokens = reported > 0 ? reported : Volatile.Read(ref _estimatedChars) / 3.8;
                if (tokens < 12.0) return null;
                var tps = tokens / genSeconds;
                return tps is >= 0.5 and <= 2000.0 ? tps : null;
            }
        }
    }
}

/// <summary>
/// Shared UI text formatting for Provider Pool views (SettingsPage and ChatPanel) so availability badges,
/// cooldown labels, TTFT metrics, and provider overflow summaries stay consistent across surfaces.
/// </summary>
internal static class ProviderPoolDisplay
{
    internal static string AvailabilityBadge(int availableCount, int totalCount)
        => availableCount == totalCount
            ? string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ModelPickerBadgeAvailable"), totalCount)
            : string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ModelPickerBadgePartial"), availableCount, totalCount);

    internal static Border BuildAvailabilityBadge(int availableCount, int totalCount, double fontSize, Thickness padding)
    {
        var degraded = availableCount < totalCount;
        var label = new TextBlock
        {
            Text = AvailabilityBadge(availableCount, totalCount),
            FontSize = fontSize,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Bind(TextBlock.ForegroundProperty,
            new DynamicResourceExtension(degraded ? "Hub.WarningText" : "Hub.GitBadgeHeadForeground"));
        var badge = new Border
        {
            CornerRadius = new CornerRadius(999),
            BorderThickness = new Thickness(1),
            Padding = padding,
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        badge.Bind(Border.BackgroundProperty,
            new DynamicResourceExtension(degraded ? "Hub.SurfaceHover" : "Hub.GitBadgeHeadBackground"));
        badge.Bind(Border.BorderBrushProperty,
            new DynamicResourceExtension(degraded ? "Hub.Border" : "Hub.GitBadgeHeadBorder"));
        return badge;
    }

    internal static string CooldownLabel(TimeSpan remaining)
        => string.Format(CultureInfo.CurrentCulture, HubStrings.Get("SettingsProviderPoolStatusCooldown"),
            Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds)));

    internal static string FormatDuration(double ms)
        => ms >= 1000.0
            ? string.Format(CultureInfo.CurrentCulture, "{0:0.0}s", ms / 1000.0)
            : string.Format(CultureInfo.CurrentCulture, "{0}ms", (int)Math.Round(ms));

    internal static string SpeedLabel(double? tokensPerSecond, double? ttftMs)
    {
        var speed = tokensPerSecond is { } tps
            ? string.Format(CultureInfo.CurrentCulture, HubStrings.Get("SettingsProviderPoolStatusSpeed"), (int)Math.Round(tps))
            : null;
        var ttft = ttftMs is { } ms
            ? string.Format(CultureInfo.CurrentCulture, HubStrings.Get("SettingsProviderPoolStatusTtft"), FormatDuration(ms))
            : null;
        return (speed, ttft) switch
        {
            (not null, not null) => $"{speed} · {ttft}",
            (not null, null) => speed,
            (null, not null) => ttft,
            _ => "",
        };
    }

    internal static string ModelCountLabel(int count)
        => string.Format(CultureInfo.CurrentCulture, HubStrings.Get("SettingsProviderPoolModelCount"), count);

    internal static string ProviderPreview(IReadOnlyList<ProviderPoolCandidate> candidates)
    {
        if (candidates.Count <= 3)
            return string.Join(" · ", candidates.Select(c => c.Provider.Name));

        var firstTwo = $"{candidates[0].Provider.Name} · {candidates[1].Provider.Name}";
        return string.Format(CultureInfo.CurrentCulture,
            HubStrings.Get("ModelPickerProvidersOverflow"), firstTwo, candidates.Count);
    }

    internal static string CoverageTooltip(ProviderPoolCoverageGroup group)
    {
        var lines = new List<string>(group.Candidates.Count + 1) { group.DisplayName };
        for (var i = 0; i < group.Candidates.Count; i++)
        {
            var c = group.Candidates[i];
            var metric = SpeedLabel(c.TokensPerSecondEwma, c.TtftEwmaMs);
            var status = c.IsCoolingDown && c.CooldownRemaining is { } rem
                ? CooldownLabel(rem)
                : metric.Length > 0
                    ? metric
                    : HubStrings.Get("SettingsProviderPoolStatusHealthy");
            lines.Add($"{i + 1}. {c.Provider.Name} ({c.ModelName}) — {status}");
        }
        return string.Join("\n", lines);
    }
}
