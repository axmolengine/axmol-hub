using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AxmolHub.Agent;

/// <summary>
/// RFC 9449 OAuth 2.0 Demonstrating Proof-of-Possession (DPoP) helper using ES256 (ECDSA P-256).
/// Pure .NET cryptography with no external JWT dependencies so it can be unit-tested offline.
/// </summary>
public static class OAuthDpop
{
    private sealed record PrivateJwk(string kty, string crv, string x, string y, string d);

    /// <summary>Generates a fresh device-bound EC P-256 key pair serialized as private JWK JSON.</summary>
    public static string CreatePrivateKeyJson()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdsa.ExportParameters(includePrivateParameters: true);
        var jwk = new PrivateJwk(
            kty: "EC",
            crv: "P-256",
            x: OAuthPkce.Base64Url(p.Q.X!),
            y: OAuthPkce.Base64Url(p.Q.Y!),
            d: OAuthPkce.Base64Url(p.D!));
        return JsonSerializer.Serialize(jwk);
    }

    /// <summary>Creates a signed RFC 9449 DPoP proof JWT (<c>typ=dpop+jwt</c>, <c>alg=ES256</c>).</summary>
    public static string CreateProof(
        string privateKeyJson,
        string httpMethod,
        Uri requestUri,
        string? accessToken = null,
        string? nonce = null,
        DateTimeOffset? issuedAt = null,
        string? jti = null)
    {
        var jwk = JsonSerializer.Deserialize<PrivateJwk>(privateKeyJson)
                  ?? throw new InvalidOperationException("Invalid DPoP private JWK.");
        if (!string.Equals(jwk.kty, "EC", StringComparison.Ordinal)
            || !string.Equals(jwk.crv, "P-256", StringComparison.Ordinal))
            throw new InvalidOperationException("DPoP key must be an EC P-256 JWK.");

        var htu = NormalizeHtu(requestUri);
        var iat = (issuedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var tokenId = string.IsNullOrWhiteSpace(jti) ? OAuthPkce.Base64Url(RandomNumberGenerator.GetBytes(16)) : jti;

        var header = new Dictionary<string, object>
        {
            ["typ"] = "dpop+jwt",
            ["alg"] = "ES256",
            ["jwk"] = new Dictionary<string, string>
            {
                ["crv"] = jwk.crv,
                ["kty"] = jwk.kty,
                ["x"] = jwk.x,
                ["y"] = jwk.y,
            },
        };

        var payload = new Dictionary<string, object>
        {
            ["jti"] = tokenId,
            ["htm"] = httpMethod.Trim().ToUpperInvariant(),
            ["htu"] = htu,
            ["iat"] = iat,
        };
        if (!string.IsNullOrEmpty(accessToken))
            payload["ath"] = OAuthPkce.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken)));
        if (!string.IsNullOrEmpty(nonce))
            payload["nonce"] = nonce;

        var encodedHeader = OAuthPkce.Base64Url(JsonSerializer.SerializeToUtf8Bytes(header));
        var encodedPayload = OAuthPkce.Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signingInput = $"{encodedHeader}.{encodedPayload}";

        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = OAuthPkce.FromBase64Url(jwk.x), Y = OAuthPkce.FromBase64Url(jwk.y) },
            D = OAuthPkce.FromBase64Url(jwk.d),
        });
        var signature = ecdsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{signingInput}.{OAuthPkce.Base64Url(signature)}";
    }

    /// <summary>Strips query and fragment per RFC 9449 §4.2 (<c>htu</c> claim).</summary>
    public static string NormalizeHtu(Uri uri)
    {
        var builder = new UriBuilder(uri) { Query = "", Fragment = "" };
        return builder.Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped);
    }
}
