using System.Globalization;
using System.Text.Json;

namespace AxmolHub.Agent;

/// <summary>Provider error classification shared by retry and run endings, not a second retry loop.</summary>
public static class ProviderFailure
{
    private static readonly string[] QuotaCodes =
    [
        "insufficient_quota", "usage_limit_reached", "quota_exceeded",
        "billing_hard_limit_reached", "subscription_sharing_usage_limit_exceeded",
        "credit_balance_exhausted", "insufficient_credits", "insufficient_balance",
        "billing_not_active", "billing_error", "payment_required",
    ];

    private static readonly string[] QuotaMessageNeedles =
    [
        "usage limit has been reached", "no credits remaining",
        "credit balance is too low", "insufficient credits", "out of credits",
        "spending cap", "spend cap", "spending limit",
    ];

    private static readonly string[] TurnLimitCodes =
    [
        "session_turn_limit_exceeded", "turn_limit_exceeded",
        "conversation_turn_limit_exceeded", "max_turns_exceeded",
    ];

    private static readonly string[] TurnLimitMessageNeedles =
    [
        "turn limit exceeded", "maximum number of turns", "max turns exceeded",
    ];

    internal static string DescribeRetryFailure(int status, string? body)
        => body is { Length: > 0 and <= 8192 } && !string.IsNullOrWhiteSpace(body)
            ? $"HTTP {status}: {body}"
            : $"HTTP {status}";

    internal static string DescribeRetryFailure(Exception exception)
    {
        while (exception is AggregateException { InnerExceptions.Count: 1 } single)
            exception = single.InnerExceptions[0];
        return exception is ProviderResponseException stream
            && (string.IsNullOrWhiteSpace(stream.ErrorCode) ? stream.ErrorType : stream.ErrorCode) is { Length: > 0 } code
            ? $"{code}: {stream.Message}"
            : $"{exception.GetType().Name}: {exception.Message}";
    }

    public static bool QuotaExhausted(string? body)
        => MatchesErrorBody(body, QuotaCodes, QuotaMessageNeedles);

    public static bool QuotaExhausted(Exception exception)
        => MatchesErrorException(exception, QuotaCodes, QuotaMessageNeedles);

    public static bool TurnLimitExceeded(string? body)
        => MatchesErrorBody(body, TurnLimitCodes, TurnLimitMessageNeedles);

    public static bool TurnLimitExceeded(Exception exception)
        => MatchesErrorException(exception, TurnLimitCodes, TurnLimitMessageNeedles);

    private static bool MatchesErrorBody(string? body, string[] codes, string[] needles)
    {
        if (string.IsNullOrEmpty(body)) return false;
        try
        {
            using var json = JsonDocument.Parse(body);
            var error = json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error", out var nested) ? nested : json.RootElement;
            if (error.ValueKind == JsonValueKind.Object)
            {
                var hasCode = false;
                foreach (var key in new[] { "type", "code" })
                    if (error.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                        && v.GetString() is { Length: > 0 } str)
                    {
                        hasCode = true;
                        if (codes.Contains(str, StringComparer.OrdinalIgnoreCase)) return true;
                    }
                if (error.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String
                    && msg.GetString() is { Length: > 0 } text
                    && (codes.Any(c => ContainsCodeToken(text, c))
                        || needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase))))
                    return true;
                // Structured error envelope already inspected; avoid loose raw-body substring false positives.
                if (hasCode) return false;
            }
        }
        catch (JsonException) { }
        return codes.Any(c => ContainsCodeToken(body, c))
            || needles.Any(n => body.Contains(n, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ContainsCodeToken(string text, string code)
    {
        for (var at = 0; (at = text.IndexOf(code, at, StringComparison.OrdinalIgnoreCase)) >= 0; at += code.Length)
        {
            var end = at + code.Length;
            if ((at == 0 || !IsCodeChar(text[at - 1])) && (end >= text.Length || !IsCodeChar(text[end])))
                return true;
        }
        return false;
    }

    private static bool IsCodeChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool MatchesErrorException(Exception exception, string[] codes, string[] needles)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (MatchesErrorBody(current.Message, codes, needles)
                || current is ProviderResponseException stream
                    && (MatchesErrorBody(stream.ErrorCode, codes, needles)
                        || MatchesErrorBody(stream.ErrorType, codes, needles)))
                return true;
        return false;
    }

    public static int? StatusOf(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var status = current switch
            {
                Anthropic.Exceptions.AnthropicApiException result => (int?)result.StatusCode,
                // Google.GenAI.ApiException subclasses HttpRequestException without setting the base StatusCode;
                // match it first so 4xx/401/403 errors are never misclassified as status-less network failures.
                Google.GenAI.ApiException api when api.StatusCode > 0 => api.StatusCode,
                System.ClientModel.ClientResultException result => (int?)result.Status,
                System.Net.Http.HttpRequestException request => (int?)request.StatusCode,
                _ => null,
            };
            if (status is > 0) return status;
        }
        return null;
    }

    public static bool AuthenticationFailed(Exception exception)
        => StatusOf(exception) is 401 or 403
           || exception is ProviderResponseException stream
              && (IsAuthCode(stream.ErrorCode) || IsAuthCode(stream.ErrorType))
           || (exception is Acp.AcpRpcException acp && Acp.AcpProcessHost.LooksLikeAuthRequired(acp))
           || IsGoogleApiKeyRejected(exception);

    private static bool IsAuthCode(string? code)
        => code is { Length: > 0 } && code.ToLowerInvariant() is
            "invalid_api_key" or "authentication_error" or "permission_denied" or "permission_error"
            or "unauthorized" or "forbidden" or "account_deactivated" or "unauthenticated";

    private static bool IsPermanentStreamCode(string? code)
        => IsAuthCode(code) || (code is { Length: > 0 } && code.ToLowerInvariant() is
            "invalid_request_error" or "model_not_found" or "not_found" or "not_found_error"
            or "content_filter" or "context_length_exceeded"
            or "invalid_argument" or "failed_precondition"
            or "request_too_large" or "bad_request" or "invalid_prompt" or "invalid_value" or "invalid_parameter"
            or "unsupported_country_region_territory" or "policy_violation" or "safety_violation"
            or "moderation_blocked" or "string_above_max_length" or "max_tokens_exceeded" or "response_cancelled");

    private static bool IsGoogleApiKeyRejected(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is Google.GenAI.ApiException { StatusCode: 400 } api
                && (api.Message.Contains("API_KEY_INVALID", StringComparison.Ordinal)
                    || api.Message.Contains("API_KEY_EXPIRED", StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    /// <summary>A provider refusal that may be retried within the goal's bounded allowance.
    /// Stream errors retain their origin and code even when the transport status was 200; arbitrary local
    /// exceptions are not provider failures and must not be silently retried.</summary>
    public static bool ProviderRefused(Exception exception)
    {
        if (AuthenticationFailed(exception) || QuotaExhausted(exception) || TurnLimitExceeded(exception)) return false;
        return StatusOf(exception) is >= 400 || exception is ProviderResponseException;
    }

    public static bool RetryableStatus(int status) => status is 408 or 429 or >= 500 and <= 599 and not (501 or 505);

    /// <summary>A relay answered 400 with no error type at all — the <c>&lt;nil&gt;</c> its own Go error value
    /// carries — after Hub had sent text it had already streamed successfully. The same bytes were captured
    /// returning 200, then 400, then 200 again on the Messages wire, so this refusal is the relay's upstream
    /// hiccup and not something the request says. Only that exact shape is retried; every other 400 stays final,
    /// because a real parameter mistake must surface instead of being paid for repeatedly.</summary>
    public static bool TransientRefusalWithoutType(string? body)
        => body is not null
           && body.Contains("The request could not be processed", StringComparison.Ordinal)
           && (body.Contains("\"type\":\"<nil>\"", StringComparison.Ordinal)
               || body.Contains("\"type\":\"\\u003cnil\\u003e\"", StringComparison.Ordinal));

    public static bool Recoverable(Exception exception)
    {
        // Streaming SDKs can aggregate transport failures. Every cause must be safe to retry;
        // inspecting only InnerException could hide cancellation or a permanent sibling failure.
        if (exception is AggregateException aggregate)
            return aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(Recoverable);
        if (exception is OperationCanceledException or RequestRetryException
            || AuthenticationFailed(exception) || QuotaExhausted(exception) || TurnLimitExceeded(exception)
            || Core.ContextOverflow.IsContextOverflow(exception.Message)
            || ChatPipeline.DeclinedStreamUsage(exception.Message)
            || ChatPipeline.DeclinedSpeedTier(exception.Message)
            || Core.ModelCatalog.DeclinedThinking(exception.Message)) return false;
        if (StatusOf(exception) is { } status) return RetryableStatus(status);
        if (exception is ProviderResponseException stream)
            // An endpoint error without an HTTP status is transient unless either its specific code or its
            // provider error category identifies a permanent refusal. Unknown local exceptions are never retried.
            return !IsPermanentStreamCode(stream.ErrorCode) && !IsPermanentStreamCode(stream.ErrorType);
        return exception is System.Net.Http.HttpRequestException or IOException or TimeoutException
            or Anthropic.Exceptions.AnthropicIOException;
    }

    /// <summary>A completed response with no answer can be tried again only when no tool was requested and
    /// the endpoint did not explicitly stop for filtering or an output limit. This is separate from transport
    /// recovery: reasoning was already shown and must not be silently replayed inside one request.</summary>
    public static bool RetryableMissingAnswer(string? finishReason, bool askedForTool, bool spinStopped)
        => !askedForTool && !spinStopped
            && !string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(finishReason, "max_tokens", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(finishReason, "content_filter", StringComparison.OrdinalIgnoreCase);

    public static TimeSpan Backoff(int retriesSoFar) => TimeSpan.FromMilliseconds(Math.Min(
        Core.ProviderRetryDefaults.BackoffCeiling.TotalMilliseconds,
        Core.ProviderRetryDefaults.RateLimitBaseDelay.TotalMilliseconds * Math.Pow(2, Math.Clamp(retriesSoFar, 0, 10))));

    public static TimeSpan? WaitFor(Exception exception) => (exception as ProviderResponseException)?.RetryDelay;

    /// <summary>
    /// Determines whether an exception is eligible for Provider Pool failover
    /// (assuming no visible output/tool calls have been emitted yet) and returns
    /// the cooldown duration plus a short diagnostic reason.
    /// </summary>
    public static (TimeSpan Cooldown, string Reason)? FailoverCooldown(Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            return null;
        }

        if (exception is RequestRetryException retryEx)
        {
            return retryEx.InnerException is not null
                   && FailoverCooldown(retryEx.InnerException) is { } inner
                ? inner
                : (TimeSpan.FromSeconds(45), "retry-exhausted");
        }

        if (exception is Acp.AcpRpcException acpRpc)
        {
            return ClassifyAcpRpcFailover(acpRpc);
        }

        if (exception is Acp.AcpProcessExitedException acpExited)
        {
            return ClassifyAcpProcessFailover(acpExited);
        }

        if (QuotaExhausted(exception))
        {
            return (ClampFailoverCooldown(WaitFor(exception), TimeSpan.FromMinutes(5)), "quota");
        }

        if (AuthenticationFailed(exception))
        {
            var authStatus = StatusOf(exception);
            return (TimeSpan.FromMinutes(5), authStatus is int code ? $"HTTP {code}" : "auth");
        }

        var status = StatusOf(exception);
        if (status == 429)
        {
            return (ClampFailoverCooldown(WaitFor(exception), TimeSpan.FromSeconds(60)), "HTTP 429");
        }

        if (status is >= 500 and <= 599 and not (501 or 505))
        {
            return (ClampFailoverCooldown(WaitFor(exception), TimeSpan.FromSeconds(45)), $"HTTP {status}");
        }

        if (status == 408)
        {
            return (TimeSpan.FromSeconds(45), "HTTP 408");
        }

        if (status == 404)
        {
            return (TimeSpan.FromMinutes(5), "HTTP 404");
        }

        if (exception is TimeoutException)
        {
            return (TimeSpan.FromSeconds(45), "timeout");
        }

        if (exception is System.Net.Http.HttpRequestException)
        {
            return (TimeSpan.FromSeconds(45), "network");
        }

        if (Recoverable(exception))
        {
            return (ClampFailoverCooldown(WaitFor(exception), TimeSpan.FromSeconds(45)), "transient");
        }

        return null;
    }

    private static TimeSpan ClampFailoverCooldown(TimeSpan? retryDelay, TimeSpan fallback)
    {
        if (retryDelay is not { } delay || delay <= TimeSpan.Zero)
        {
            return fallback;
        }

        if (delay < TimeSpan.FromSeconds(5))
        {
            return TimeSpan.FromSeconds(5);
        }

        if (delay > TimeSpan.FromMinutes(10))
        {
            return TimeSpan.FromMinutes(10);
        }

        return delay;
    }

    public static ProviderResponseException FromStream(Microsoft.Extensions.AI.ErrorContent error)
    {
        TimeSpan? delay = null;
        string? errorType = null;
        // Adapters may preserve the provider's error envelope as raw data or as additional properties.
        foreach (var value in new object?[] { error.RawRepresentation, error.AdditionalProperties })
        {
            if (value is null) continue;
            try
            {
                var element = JsonSerializer.SerializeToElement(value);
                delay ??= ReadRetryAfter(element);
                errorType ??= ReadErrorType(element);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }
        }
        return new ProviderResponseException(string.IsNullOrWhiteSpace(error.Message)
            ? "The provider failed the response without saying why." : error.Message, error.ErrorCode, delay, errorType);
    }

    internal static string? NormalizeErrorType(string? type)
        => type is { Length: > 0 }
           && !string.Equals(type, "error", StringComparison.OrdinalIgnoreCase)
           && !type.StartsWith("response.", StringComparison.OrdinalIgnoreCase)
            ? type
            : null;

    private static string? ReadErrorType(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (element.TryGetProperty("error", out var nested) && ReadErrorType(nested) is { } nestedType)
            return nestedType;
        if (element.TryGetProperty("response", out var response) && ReadErrorType(response) is { } responseType)
            return responseType;
        return element.TryGetProperty("type", out var value) && value.ValueKind == JsonValueKind.String
            ? NormalizeErrorType(value.GetString())
            : null;
    }

    internal static TimeSpan? ReadRetryAfter(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
        {
            var key = property.Name.Replace('_', '-').ToLowerInvariant();
            if (key is "retry-after" or "retry-after-ms" or "x-ms-retry-after-ms")
            {
                var parsed = RetryAfter(property.Value.ToString(), DateTimeOffset.UtcNow, key.EndsWith("-ms"));
                if (parsed is not null) return parsed;
            }
        }
        foreach (var property in element.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.Object && ReadRetryAfter(property.Value) is { } parsed)
                return parsed;
        return null;
    }

    public static TimeSpan? RetryAfter(string? value, DateTimeOffset now, bool milliseconds = false)
    {
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) && number >= 0)
            return TimeSpan.FromSeconds(Math.Min(milliseconds ? number / 1000 : number, 86400));
        if (!milliseconds && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var date))
            return TimeSpan.FromSeconds(Math.Clamp((date - now).TotalSeconds, 0, 86400));
        return null;
    }

    private static (TimeSpan Cooldown, string Reason)? ClassifyAcpRpcFailover(Acp.AcpRpcException ex)
    {
        var combined = string.IsNullOrEmpty(ex.ErrorData) ? ex.Message : $"{ex.Message}\n{ex.ErrorData}";

        // Local workspace/permission/protocol refusals are not provider outages and must not fail over,
        // even if a refused file path happens to contain words like "auth", "quota", or "429".
        if (ex.Code is -32601 or -32602 || LooksLikeLocalAcpRefusal(combined))
        {
            return null;
        }

        if (Acp.AcpProcessHost.LooksLikeAuthRequired(ex))
        {
            return (TimeSpan.FromMinutes(5), "ACP auth");
        }

        if (ClassifyAcpErrorText(combined) is { } classified)
        {
            return classified;
        }

        if (ex.Code is -32603 or (<= -32000 and >= -32099))
        {
            return (TimeSpan.FromSeconds(45), $"ACP {ex.Code}");
        }

        return null;
    }

    private static (TimeSpan Cooldown, string Reason)? ClassifyAcpProcessFailover(Acp.AcpProcessExitedException ex)
    {
        var combined = string.IsNullOrEmpty(ex.StderrTail) ? ex.Message : $"{ex.Message}\n{ex.StderrTail}";
        if (Acp.AcpProcessHost.LooksLikeAuthRequired(combined))
        {
            return (TimeSpan.FromMinutes(5), "ACP auth");
        }

        return ClassifyAcpErrorText(combined) ?? (TimeSpan.FromSeconds(45), "ACP exited");
    }

    internal static (TimeSpan Cooldown, string Reason)? ClassifyAcpErrorText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        if (QuotaExhausted(text)
            || text.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || text.Contains("usage limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("limit reached", StringComparison.OrdinalIgnoreCase)
            || text.Contains("limit exceeded", StringComparison.OrdinalIgnoreCase)
            || text.Contains("billing", StringComparison.OrdinalIgnoreCase)
            || text.Contains("credits", StringComparison.OrdinalIgnoreCase)
            || text.Contains("credit balance", StringComparison.OrdinalIgnoreCase)
            || text.Contains("insufficient credit", StringComparison.OrdinalIgnoreCase))
        {
            return (TimeSpan.FromMinutes(5), "ACP quota");
        }

        if (ContainsCodeToken(text, "429")
            || text.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("too many requests", StringComparison.OrdinalIgnoreCase))
        {
            return (TimeSpan.FromSeconds(60), "ACP 429");
        }

        if (text.Contains("overloaded", StringComparison.OrdinalIgnoreCase)
            || text.Contains("capacity", StringComparison.OrdinalIgnoreCase)
            || text.Contains("service unavailable", StringComparison.OrdinalIgnoreCase)
            || text.Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase)
            || text.Contains("network issue connecting to the server", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || ContainsCodeToken(text, "502")
            || ContainsCodeToken(text, "503")
            || ContainsCodeToken(text, "504"))
        {
            return (TimeSpan.FromSeconds(45), "ACP transient");
        }

        return null;
    }

    private static bool LooksLikeLocalAcpRefusal(string text)
        => text.Contains("Read refused", StringComparison.OrdinalIgnoreCase)
           || text.Contains("disabled in Hub", StringComparison.OrdinalIgnoreCase)
           || text.Contains("No workspace is open", StringComparison.OrdinalIgnoreCase)
           || text.Contains("File writes require Hub Agent mode", StringComparison.OrdinalIgnoreCase)
           || text.Contains("Request does not belong to the active ACP session", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A failure explicitly emitted by the model endpoint, not a local execution exception.
/// Keeping code and category separate from the display message prevents permanent stream refusals from retrying.</summary>
public sealed class ProviderResponseException(
    string message,
    string? errorCode = null,
    TimeSpan? retryDelay = null,
    string? errorType = null) : InvalidOperationException(message)
{
    public string? ErrorCode { get; } = errorCode;
    public string? ErrorType { get; } = errorType;
    public TimeSpan? RetryDelay { get; } = retryDelay;
}

/// <summary>Hands a long provider wait to the persisted goal scheduler instead of occupying a run slot.</summary>
public sealed class ProviderCooldownException(TimeSpan delay) : Exception($"Provider cooldown: {delay.TotalSeconds:0}s")
{
    public TimeSpan Delay { get; } = delay;
}
