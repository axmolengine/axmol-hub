using System.Reflection;

namespace AxmolHub.Core;

/// <summary>
/// Compile-time feature gate for Google OAuth sign-in on <c>google-gemini</c>.
///
/// <para>Credentials and the enable gate are injected exclusively at build time via MSBuild <c>AssemblyMetadata</c>
/// properties (<c>-p:GoogleOAuthEnabled=1 -p:GoogleOAuthClientId=...</c>, a gitignored
/// <c>Directory.Build.props.user</c>, or CI <c>GOOGLE_OAUTH_*</c> secrets/vars). Runtime environment variables
/// are never read, preventing child process leakage and OAuth client hijacking. Protocol settings such as
/// <c>scope</c> and <c>useDpop</c> live in <c>manifests/ai-providers.json</c>.</para>
/// </summary>
public static class GoogleOAuthFeature
{
    private sealed record GoogleOAuthBuildConfig(bool Enabled, string? ClientId, string? ClientSecret);

    private static readonly GoogleOAuthBuildConfig Current = LoadFromAssembly();

    public static bool IsEnabled => Current.Enabled && !string.IsNullOrWhiteSpace(Current.ClientId);

    public static string? ClientId => TrimOrNull(Current.ClientId);

    public static string? ClientSecret => TrimOrNull(Current.ClientSecret);

    private static GoogleOAuthBuildConfig LoadFromAssembly()
    {
        var metadata = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var attr in typeof(GoogleOAuthFeature).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key.StartsWith("AxmolHub.GoogleOAuth.", StringComparison.Ordinal))
                metadata[attr.Key] = attr.Value;
        }

        return new GoogleOAuthBuildConfig(
            Enabled: IsTruthy(metadata.GetValueOrDefault("AxmolHub.GoogleOAuth.Enabled")),
            ClientId: TrimOrNull(metadata.GetValueOrDefault("AxmolHub.GoogleOAuth.ClientId")),
            ClientSecret: TrimOrNull(metadata.GetValueOrDefault("AxmolHub.GoogleOAuth.ClientSecret")));
    }

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsTruthy(string? value)
        => value?.Trim() is { } v
           && (string.Equals(v, "1", StringComparison.Ordinal)
               || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase));
}
