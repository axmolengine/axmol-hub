using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AxmolHub.Core;

/// <summary>
/// Renewable Google OAuth 2.0 token bundle stored in <see cref="ISecretStore"/>.
/// Never serialized as provider or credential metadata on disk.
/// </summary>
public sealed record GoogleOAuthTokens(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAt,
    string? Email = null,
    string? Subject = null,
    string? Scope = null,
    string? DpopPrivateKeyJson = null,
    string TokenType = "Bearer")
{
    public const string AuthKind = "googleOAuth";

    [JsonIgnore]
    public bool HasRefreshToken => !string.IsNullOrWhiteSpace(RefreshToken);

    [JsonIgnore]
    public bool UsesDpop => string.Equals(TokenType, "DPoP", StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(DpopPrivateKeyJson);

    public bool IsExpired(DateTimeOffset now, TimeSpan? skew = null)
        => ExpiresAt <= now + (skew ?? TimeSpan.FromMinutes(2));

    public string Encode() => JsonSerializer.Serialize(this);

    public static bool TryDecode(string? secret, [NotNullWhen(true)] out GoogleOAuthTokens? tokens)
    {
        tokens = null;
        if (string.IsNullOrWhiteSpace(secret)) return false;
        try
        {
            var decoded = JsonSerializer.Deserialize<GoogleOAuthTokens>(secret);
            if (decoded is null || string.IsNullOrWhiteSpace(decoded.AccessToken)) return false;
            tokens = decoded;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static GoogleOAuthTokens Decode(string secret)
        => TryDecode(secret, out var tokens)
            ? tokens
            : throw new InvalidOperationException("The Google OAuth credential is invalid. Sign in again.");
}
