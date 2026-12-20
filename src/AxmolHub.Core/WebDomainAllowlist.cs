using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>
/// Built-in default and user-editable domain allowlist for outbound web fetches while
/// <see cref="HubPreferences.RequireNetworkApproval"/> is enabled. Each entry matches its exact host and subdomains
/// over public HTTPS (<see cref="WebFetch.IsAllowedTarget"/>).
/// </summary>
public static class WebDomainAllowlist
{
    public const int Limit = 128;

    public static IReadOnlyList<string> DefaultDomains { get; } =
    [
        "axmol.dev", "github.com", "raw.githubusercontent.com", "atomgit.com",
        "cppreference.com", "cmake.org", "lua.org", "emscripten.org", "docs.python.org",
        "learn.microsoft.com", "docs.microsoft.com", "msdn.microsoft.com",
        "developer.microsoft.com", "devblogs.microsoft.com",
        "visualstudio.microsoft.com", "developercommunity.visualstudio.com",
        "developer.apple.com", "developer.android.com",
        "developer.mozilla.org", "vulkan.org", "khronos.org",
    ];

    private static readonly char[] Separators = [',', ';', '\n', '\r'];
    private static readonly string[] UrlKeys = ["url", "uri", "href", "target", "urls"];

    public static List<string> Parse(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? []
            : Normalize(raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    public static List<string> Normalize(IEnumerable<string>? domains)
    {
        var result = new List<string>();
        foreach (var raw in domains ?? [])
        {
            if (NormalizeEntry(raw) is not { } entry) continue;
            if (result.Contains(entry, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(entry);
            if (result.Count >= Limit) break;
        }
        return result;
    }

    public static bool IsAllowedUri(Uri? uri, IEnumerable<string>? allowedDomains)
    {
        if (uri is null || allowedDomains is null || !string.IsNullOrEmpty(uri.UserInfo) || !WebFetch.IsAllowedTarget(uri))
            return false;
        var host = uri.IdnHost.TrimEnd('.');
        foreach (var raw in allowedDomains)
        {
            if (NormalizeEntry(raw) is not { } entry) continue;
            if (host.Equals(entry, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + entry, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsAllowedUrl(string? url, IEnumerable<string>? allowedDomains)
        => !string.IsNullOrWhiteSpace(url)
           && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
           && IsAllowedUri(uri, allowedDomains);

    /// <summary>Checks <c>web_fetch</c> and ACP <c>fetch</c> JSON payloads; fails closed on missing, non-string, or
    /// non-allowlisted URL fields.</summary>
    public static bool IsAllowedFetchJson(string? json, IEnumerable<string>? allowedDomains)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var matched = 0;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!UrlKeys.Contains(prop.Name, StringComparer.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind != JsonValueKind.String || !IsAllowedUrl(prop.Value.GetString(), allowedDomains))
                    return false;
                matched++;
            }
            return matched > 0;
        }
        catch (JsonException) { return false; }
    }

    private static string? NormalizeEntry(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            if (text.StartsWith("*.", StringComparison.Ordinal)) text = text[2..];
            text = "https://" + text.TrimStart('.');
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.HostNameType != UriHostNameType.Dns
            || !WebFetch.IsAllowedTarget(uri))
            return null;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host.Contains('.') && !host.EndsWith(".localhost", StringComparison.Ordinal)
               && !host.EndsWith(".local", StringComparison.Ordinal)
            ? host
            : null;
    }
}
