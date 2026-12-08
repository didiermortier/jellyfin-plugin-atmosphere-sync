using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.AtmosphereSync.Atproto;

/// <summary>
/// The small slice of JOSE that atproto OAuth needs: base64url, P-256 keys as JWK,
/// ES256 JWTs (raw r||s signatures, not DER), DPoP proofs and client assertions.
/// </summary>
public static class Jose
{
    public static string B64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string B64Url(string text) => B64Url(Encoding.UTF8.GetBytes(text));

    public static string RandomToken(int bytes = 32) => B64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string Sha256B64Url(string text) => B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(text)));

    /// <summary>Creates a new P-256 key and returns it as base64 PKCS#8.</summary>
    public static string NewKeyPkcs8()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(key.ExportPkcs8PrivateKey());
    }

    public static ECDsa LoadKey(string pkcs8Base64)
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(pkcs8Base64), out _);
        return key;
    }

    /// <summary>Public half of a key as a JWK (kty, crv, x, y), plus optional kid/use/alg.</summary>
    public static Dictionary<string, string> PublicJwk(ECDsa key, string? kid = null)
    {
        var p = key.ExportParameters(false);
        var jwk = new Dictionary<string, string>
        {
            ["kty"] = "EC",
            ["crv"] = "P-256",
            ["x"] = B64Url(p.Q.X!),
            ["y"] = B64Url(p.Q.Y!),
        };
        if (kid != null)
        {
            jwk["kid"] = kid;
            jwk["use"] = "sig";
            jwk["alg"] = "ES256";
        }

        return jwk;
    }

    /// <summary>Signs header and payload with ES256. JWS needs the 64-byte r||s form.</summary>
    public static string SignJwt(ECDsa key, object header, object payload)
    {
        var signingInput = B64Url(JsonSerializer.Serialize(header)) + "." + B64Url(JsonSerializer.Serialize(payload));
        var sig = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + B64Url(sig);
    }

    /// <summary>
    /// A DPoP proof for one request. htu is the URL without query or fragment.
    /// ath binds the proof to an access token on resource (PDS) requests.
    /// </summary>
    public static string DpopProof(ECDsa key, string method, string url, string? nonce, string? accessToken = null)
    {
        var htu = url.Split('?', '#')[0];
        var header = new Dictionary<string, object> { ["typ"] = "dpop+jwt", ["alg"] = "ES256", ["jwk"] = PublicJwk(key) };
        var payload = new Dictionary<string, object>
        {
            ["jti"] = RandomToken(16),
            ["htm"] = method.ToUpperInvariant(),
            ["htu"] = htu,
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        if (!string.IsNullOrEmpty(nonce)) payload["nonce"] = nonce;
        if (!string.IsNullOrEmpty(accessToken)) payload["ath"] = Sha256B64Url(accessToken);
        return SignJwt(key, header, payload);
    }

    /// <summary>The private_key_jwt client assertion a confidential client sends to the authorization server.</summary>
    public static string ClientAssertion(ECDsa key, string kid, string clientId, string audience)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = new Dictionary<string, object> { ["alg"] = "ES256", ["kid"] = kid, ["typ"] = "JWT" };
        var payload = new Dictionary<string, object>
        {
            ["iss"] = clientId,
            ["sub"] = clientId,
            ["aud"] = audience,
            ["jti"] = RandomToken(16),
            ["iat"] = now,
            ["exp"] = now + 60,
        };
        return SignJwt(key, header, payload);
    }
}
