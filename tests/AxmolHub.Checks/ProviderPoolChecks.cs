using System.Net.Http;
using AxmolHub.Agent;
using AxmolHub.Core;

internal static class ProviderPoolChecks
{
    internal static Task RunAsync()
    {
        CheckModelIdNormalization();
        CheckPriorityAndCooldownRouting();
        CheckLatencyEwmaRouting();
        CheckAcpEligibilityAndRouting();
        CheckCoverageAggregation();
        CheckFailoverClassification();
        CheckPreferencesAndConversationRoundTrip();
        CheckMetricsPersistenceRoundTripAndExpiry();
        Console.WriteLine("Provider Pool checks passed.");
        return Task.CompletedTask;
    }

    private static ModelProvider MakeProvider(string id, string name, string[] models, bool enabled = true, string? protocol = null)
    {
        var provider = new ModelProvider
        {
            Id = id,
            Name = name,
            IsCustom = true,
            Enabled = enabled,
            Protocol = protocol ?? ModelProtocols.Chat,
            BaseUrl = "https://example.invalid/v1",
            Models = models.Select(m => new ProviderModel { Name = m, Enabled = true }).ToList(),
        };
        if (models.Length > 0)
        {
            provider.Model = models[0];
        }
        return provider;
    }

    private static void CheckModelIdNormalization()
    {
        if (ModelIdMatcher.CanonicalId("  deepseek/deepseek-v4.1-flash-1214 ") != "deepseek-v4.1-flash-1214")
            throw new Exception("CanonicalId failed to strip vendor prefix and normalize case/whitespace.");

        if (ModelIdMatcher.CanonicalId("OpenAI/GPT-6.3-Astra") != "gpt-6.3-astra")
            throw new Exception("CanonicalId failed to lowercase and strip vendor prefix.");

        if (!ModelIdMatcher.Matches("deepseek-v4.1-flash-1214", "deepseek/deepseek-v4.1-flash-1214"))
            throw new Exception("ModelIdMatcher.Matches should match prefixed and unprefixed same-model IDs.");

        if (ModelIdMatcher.Matches("deepseek-v4.1-flash-1214", "deepseek-v4.1-pro"))
            throw new Exception("ModelIdMatcher.Matches must never match different models.");
    }

    private static void CheckPriorityAndCooldownRouting()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var router = new ProviderPoolRouter(() => now);

        var p1 = MakeProvider("p1", "Xiaomi MiMo", ["mimo-v2.6-flash"]);
        var p2 = MakeProvider("p2", "zhongkey", ["xiaomi/mimo-v2.6-flash", "gpt-6.3-astra"]);
        var p3 = MakeProvider("p3", "OrcaRouter", ["mimo-v2.6-flash"]);
        var providers = new[] { p1, p2, p3 };
        var poolIds = new[] { "p1", "p2", "p3" };

        var res = router.ResolveCandidates("mimo-v2.6-flash", providers, poolIds, ProviderPoolStrategies.Priority);
        if (res.TotalCount != 3 || res.AvailableCount != 3)
            throw new Exception($"Expected 3/3 available candidates, got {res.AvailableCount}/{res.TotalCount}.");
        if (res.Candidates[0].Provider.Id != "p1" || res.Candidates[1].Provider.Id != "p2" || res.Candidates[2].Provider.Id != "p3")
            throw new Exception("Priority order was not preserved.");
        if (res.Candidates[1].ModelName != "xiaomi/mimo-v2.6-flash")
            throw new Exception("Candidate wire ModelName should preserve provider's own native model name.");

        // Put p1 on 60s cooldown -> p2 should become first, p1 moves to tail as cooling down.
        router.RecordFailure("p1", TimeSpan.FromSeconds(60), "HTTP 429");
        var resAfterFail = router.ResolveCandidates("mimo-v2.6-flash", providers, poolIds, ProviderPoolStrategies.Priority);
        if (resAfterFail.AvailableCount != 2 || resAfterFail.TotalCount != 3)
            throw new Exception($"Expected 2/3 available after cooldown, got {resAfterFail.AvailableCount}/{resAfterFail.TotalCount}.");
        if (resAfterFail.Candidates[0].Provider.Id != "p2" || resAfterFail.Candidates[2].Provider.Id != "p1" || !resAfterFail.Candidates[2].IsCoolingDown)
            throw new Exception("Cooling-down provider was not demoted to the tail.");

        // Reset cooldowns restores p1 to the front.
        router.ResetCooldowns();
        var resAfterReset = router.ResolveCandidates("mimo-v2.6-flash", providers, poolIds, ProviderPoolStrategies.Priority);
        if (resAfterReset.AvailableCount != 3 || resAfterReset.Candidates[0].Provider.Id != "p1")
            throw new Exception("ResetCooldowns did not restore provider health.");

        // Advancing clock past cooldown also auto-recovers.
        router.RecordFailure("p1", TimeSpan.FromSeconds(30), "timeout");
        now = now.AddSeconds(31);
        var resAfterExpiry = router.ResolveCandidates("mimo-v2.6-flash", providers, poolIds, ProviderPoolStrategies.Priority);
        if (resAfterExpiry.AvailableCount != 3 || resAfterExpiry.Candidates[0].Provider.Id != "p1")
            throw new Exception("Expired cooldown did not auto-recover.");
    }

    private static void CheckLatencyEwmaRouting()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var router = new ProviderPoolRouter(() => now);

        var p1 = MakeProvider("p1", "SlowOne", ["deepseek-v4.1-flash"]);
        var p2 = MakeProvider("p2", "FastOne", ["deepseek-v4.1-flash"]);
        var p3 = MakeProvider("p3", "TtftOnlyOne", ["deepseek-v4.1-flash"]);
        var p4 = MakeProvider("p4", "UntestedOne", ["deepseek-v4.1-flash"]);
        var providers = new[] { p1, p2, p3, p4 };
        var poolIds = new[] { "p1", "p2", "p3", "p4" };

        router.RecordSuccess("p1", ttftMs: 500, tokensPerSecond: 35);
        router.RecordSuccess("p2", ttftMs: 300, tokensPerSecond: 100);
        // Second sample for p2: EWMA = 0.3 * 80 + 0.7 * 100 = 94 tok/s; TTFT EWMA = 0.3 * 400 + 0.7 * 300 = 330ms
        router.RecordSuccess("p2", ttftMs: 400, tokensPerSecond: 80);
        router.RecordSuccess("p3", ttftMs: 250, tokensPerSecond: null);

        var res = router.ResolveCandidates("deepseek-v4.1-flash", providers, poolIds, ProviderPoolStrategies.Latency);
        if (res.Candidates[0].Provider.Id != "p2")
            throw new Exception($"Speed routing should pick highest tok/s provider p2 first, got {res.Candidates[0].Provider.Id}.");
        if (res.Candidates[1].Provider.Id != "p1")
            throw new Exception($"Speed routing should place slower tok/s provider p1 second, got {res.Candidates[1].Provider.Id}.");
        if (res.Candidates[2].Provider.Id != "p3")
            throw new Exception($"TTFT-only provider p3 should follow tok/s-measured providers, got {res.Candidates[2].Provider.Id}.");
        if (res.Candidates[3].Provider.Id != "p4")
            throw new Exception($"Untested provider p4 should be last, got {res.Candidates[3].Provider.Id}.");
        if (res.Candidates[0].TokensPerSecondEwma is not { } tps || Math.Abs(tps - 94.0) > 0.1)
            throw new Exception($"tok/s EWMA mismatch: expected ~94, got {res.Candidates[0].TokensPerSecondEwma}.");
        if (res.Candidates[0].TtftEwmaMs is not { } ewma || Math.Abs(ewma - 330.0) > 0.1)
            throw new Exception($"TTFT EWMA mismatch: expected ~330ms, got {res.Candidates[0].TtftEwmaMs}.");
    }

    private static void CheckAcpEligibilityAndRouting()
    {
        var normal = MakeProvider("p1", "Normal", ["gemini-4-neon"]);
        var acp = MakeProvider("p-acp", "Antigravity CLI", ["gemini-4-neon"], protocol: ModelProtocols.Acp);
        var disabled = MakeProvider("p-off", "Disabled", ["gemini-4-neon"], enabled: false);

        if (!ProviderPoolRouter.IsRoutable(normal) || !ProviderPoolRouter.IsRoutable(acp) || ProviderPoolRouter.IsRoutable(disabled))
            throw new Exception("Enabled HTTP and ACP providers should be routable while disabled providers are not.");

        var normalized = ProviderPoolRouter.NormalizePoolIds(["p-acp", "p1", "p1", "missing", "p-off"], [normal, acp, disabled]);
        if (normalized.Count != 3 || normalized[0] != "p-acp" || normalized[1] != "p1" || normalized[2] != "p-off")
            throw new Exception($"NormalizePoolIds should deduplicate and retain ACP/HTTP providers; got [{string.Join(", ", normalized)}].");

        var router = new ProviderPoolRouter();
        var res = router.ResolveCandidates("gemini-4-neon", [normal, acp, disabled], normalized, ProviderPoolStrategies.Priority);
        if (res.TotalCount != 2 || res.Candidates[0].Provider.Id != "p-acp" || res.Candidates[1].Provider.Id != "p1")
            throw new Exception("Expected ACP and HTTP providers to resolve together while excluding disabled providers.");
    }

    private static void CheckCoverageAggregation()
    {
        var router = new ProviderPoolRouter();
        var p1 = MakeProvider("p1", "P1", ["mimo-v2.6-flash", "only-p1"]);
        var p2 = MakeProvider("p2", "P2", ["xiaomi/mimo-v2.6-flash", "gpt-6.3-astra"]);
        var p3 = MakeProvider("p3", "P3", ["mimo-v2.6-flash", "openai/gpt-6.3-astra"]);
        var p4 = MakeProvider("p4", "P4", ["mimo-v2.6-flash"]);
        var providers = new[] { p1, p2, p3, p4 };
        var poolIds = new[] { "p1", "p2", "p3", "p4" };

        var coverage = router.SummarizeCoverage(providers, poolIds, ProviderPoolStrategies.Priority);
        if (coverage.Count != 2)
            throw new Exception($"Expected 2 multi-provider models in coverage, got {coverage.Count}.");
        // Ordered by candidate count desc: mimo-v2.6-flash (4) then gpt-6.3-astra (2)
        if (coverage[0].CanonicalId != "mimo-v2.6-flash" || coverage[0].TotalCount != 4)
            throw new Exception($"Expected mimo-v2.6-flash with 4 providers first, got {coverage[0].CanonicalId} ({coverage[0].TotalCount}).");
        if (coverage[1].CanonicalId != "gpt-6.3-astra" || coverage[1].TotalCount != 2)
            throw new Exception($"Expected gpt-6.3-astra with 2 providers second, got {coverage[1].CanonicalId} ({coverage[1].TotalCount}).");
    }

    private static void CheckFailoverClassification()
    {
        var rateLimited = new ProviderResponseException("HTTP 429 Too many requests", errorCode: "429", retryDelay: TimeSpan.FromSeconds(15), errorType: "rate_limit_error");
        var rl = ProviderFailure.FailoverCooldown(rateLimited);
        if (rl is null || rl.Value.Cooldown != TimeSpan.FromSeconds(15))
            throw new Exception("429 RateLimited should trigger failover with Retry-After delay.");

        var auth = new ProviderResponseException("HTTP 401 Invalid API key", errorCode: "401", errorType: "authentication_error");
        if (ProviderFailure.FailoverCooldown(auth) is null)
            throw new Exception("401 AuthenticationFailed should trigger failover.");

        var server = new HttpRequestException("Service unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
        if (ProviderFailure.FailoverCooldown(server) is null)
            throw new Exception("503 ServerError should trigger failover.");

        var badReq = new ProviderResponseException("HTTP 400 Invalid parameter", errorCode: "invalid_request_error", errorType: "invalid_request_error");
        if (ProviderFailure.FailoverCooldown(badReq) is not null)
            throw new Exception("400 InvalidRequest must NOT trigger failover.");

        if (ProviderFailure.FailoverCooldown(new OperationCanceledException()) is not null)
            throw new Exception("OperationCanceledException must NOT trigger failover.");

        if (ProviderFailure.FailoverCooldown(new TimeoutException("timed out")) is null)
            throw new Exception("TimeoutException should trigger failover.");

        if (ProviderFailure.FailoverCooldown(new HttpRequestException("dns failed")) is null)
            throw new Exception("HttpRequestException should trigger failover.");

        var acpQuota = new AxmolHub.Agent.Acp.AcpRpcException(-32000, "Usage limit has been reached for this billing period");
        if (ProviderFailure.FailoverCooldown(acpQuota) is not { Reason: "ACP quota" })
            throw new Exception("ACP quota exhaustion should trigger failover.");

        var acpAuth = new AxmolHub.Agent.Acp.AcpRpcException(-32000, "Authentication required: please sign in");
        if (ProviderFailure.FailoverCooldown(acpAuth) is not { Reason: "ACP auth" })
            throw new Exception("ACP auth failure should trigger failover.");

        var acpRateLimit = new AxmolHub.Agent.Acp.AcpRpcException(-32000, "HTTP 429 Too many requests");
        if (ProviderFailure.FailoverCooldown(acpRateLimit) is not { Reason: "ACP 429" })
            throw new Exception("ACP 429 rate limit should trigger failover.");

        var acpRefusal = new AxmolHub.Agent.Acp.AcpRpcException(-32000, "Read refused (outside workspace): /etc/auth_quota_429.txt");
        if (ProviderFailure.FailoverCooldown(acpRefusal) is not null)
            throw new Exception("Local ACP workspace refusal must NOT trigger failover even with auth/quota/429 in path.");

        var acpExited = new AxmolHub.Agent.Acp.AcpProcessExitedException("ACP process exited", exitCode: 1, stderrTail: "quota exceeded");
        if (ProviderFailure.FailoverCooldown(acpExited) is not { Reason: "ACP quota" })
            throw new Exception("ACP process exit with quota stderr should trigger failover.");

        var retryExhausted429 = new RequestRetryException(rateLimited, retries: 5, waited: TimeSpan.FromSeconds(135), partial: false);
        if (ProviderFailure.FailoverCooldown(retryExhausted429) is not { Cooldown.TotalSeconds: 15 })
            throw new Exception("Exhausted RequestRetryException should inherit inner provider cooldown.");

        var retryPartialServer = new RequestRetryException(server, retries: 0, waited: TimeSpan.Zero, partial: true);
        if (ProviderFailure.FailoverCooldown(retryPartialServer) is not { Reason: "HTTP 503" })
            throw new Exception("Partial RequestRetryException should still report provider cooldown.");

        var retryUnknown = new RequestRetryException(new InvalidOperationException("unknown"), retries: 2, waited: TimeSpan.FromSeconds(15), partial: false);
        if (ProviderFailure.FailoverCooldown(retryUnknown) is not { Reason: "retry-exhausted" })
            throw new Exception("RequestRetryException with unclassified inner exception should fall back to retry-exhausted cooldown.");

        var spendingCap = new Google.GenAI.ClientError(
            "Your project has exceeded its monthly spending cap. Please go to AI Studio at https://aistudio.google.com/spend to manage your project spend cap.",
            429, "RESOURCE_EXHAUSTED");
        if (ProviderFailure.FailoverCooldown(spendingCap) is not { Reason: "quota", Cooldown.TotalMinutes: 5 })
            throw new Exception("Google AI Studio monthly spending cap 429 should enter 5m quota cooldown.");
    }

    private static void CheckPreferencesAndConversationRoundTrip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "axmol-hub-pool-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new PreferencesStore(Path.Combine(tempDir, "preferences.json"));
            var prefs = new HubPreferences
            {
                ProviderPoolIds = ["p1", "p2", "p1", "  "],
                ProviderPoolStrategy = "LATENCY",
                DefaultProviderPoolEnabled = true,
            };
            store.Save(prefs);

            var loaded = store.Load();
            if (loaded.ProviderPoolIds.Count != 2 || loaded.ProviderPoolIds[0] != "p1" || loaded.ProviderPoolIds[1] != "p2")
                throw new Exception("PreferencesStore did not round-trip/normalize ProviderPoolIds.");
            if (loaded.ProviderPoolStrategy != ProviderPoolStrategies.Latency)
                throw new Exception("PreferencesStore did not normalize ProviderPoolStrategy.");
            if (!loaded.DefaultProviderPoolEnabled)
                throw new Exception("PreferencesStore did not round-trip DefaultProviderPoolEnabled.");

            if (ProviderPoolModes.Normalize("ON") != ProviderPoolModes.On
                || ProviderPoolModes.Normalize("off") != ProviderPoolModes.Off
                || ProviderPoolModes.Normalize("unknown") is not null)
                throw new Exception("ProviderPoolModes.Normalize failed.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void CheckMetricsPersistenceRoundTripAndExpiry()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "axmol-hub-pool-metrics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var router = new ProviderPoolRouter(() => now);
            var p1 = MakeProvider("p1", "Fast", ["gpt-6.3-astra"]);
            var p2 = MakeProvider("p2", "ShortReply", ["gpt-6.3-astra"]);
            var p3 = MakeProvider("p3", "Cooling", ["gpt-6.3-astra"]);
            var providers = new[] { p1, p2, p3 };
            var poolIds = new[] { "p1", "p2", "p3" };

            router.RecordSuccess("p1", ttftMs: 420, tokensPerSecond: 95.5);
            router.RecordFailure("p1", TimeSpan.FromMinutes(2), "rate_limit");
            router.RecordSuccess("p2", ttftMs: 1350, tokensPerSecond: null);
            router.RecordFailure("p3", TimeSpan.FromMinutes(2), "timeout");

            var path = ProviderPoolMetricsStore.PathFor(tempDir);
            ProviderPoolMetricsStore.Save(path, router.ExportMetrics());

            // Reload 2 days later: metrics survive, cooldowns do not.
            var freshNow = now.AddDays(2);
            var reloaded = new ProviderPoolRouter(() => freshNow);
            reloaded.ImportMetrics(ProviderPoolMetricsStore.Load(path));
            var statuses = reloaded.GetMemberStatuses(providers, poolIds);
            if (statuses[0].TokensPerSecondEwma is not { } tps || Math.Abs(tps - 95.5) > 0.01
                || statuses[0].TtftEwmaMs is not { } ttft1 || Math.Abs(ttft1 - 420) > 0.01
                || statuses[0].IsCoolingDown)
                throw new Exception("Expected p1 metrics to round-trip without persisting cooldown.");
            if (statuses[1].TokensPerSecondEwma is not null
                || statuses[1].TtftEwmaMs is not { } ttft2 || Math.Abs(ttft2 - 1350) > 0.01)
                throw new Exception("Expected p2 TTFT-only metric to round-trip.");
            if (statuses[2].TokensPerSecondEwma is not null || statuses[2].TtftEwmaMs is not null || statuses[2].IsCoolingDown)
                throw new Exception("Expected failure-only p3 not to persist metrics or cooldown.");

            // Reload 8 days later (> 7d TTL): stale metrics are dropped.
            var staleNow = now.AddDays(8);
            var staleRouter = new ProviderPoolRouter(() => staleNow);
            staleRouter.ImportMetrics(ProviderPoolMetricsStore.Load(path));
            var staleStatuses = staleRouter.GetMemberStatuses(providers, poolIds);
            if (staleStatuses.Any(s => s.TokensPerSecondEwma is not null || s.TtftEwmaMs is not null))
                throw new Exception("Expected metrics older than 7 days to expire on import.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
