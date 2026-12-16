// Copyright (c) 2026-present Diagrid Inc
//
// Licensed under the Business Source License 1.1 (BSL 1.1).
// You may not use this file except in compliance with the License.
//
// The full license terms, including the Additional Use Grant,
// are available in the LICENSE.md file at the root of this repository.
//
// Change Date: March 1, 2030
// On the Change Date, this software will be available under
// the Apache License, Version 2.0.

using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace Diagrid.AI.Identity;

/// <summary>
/// Decides which JWS algorithms a signing key may verify, from the key's type and curve.
/// </summary>
/// <remarks>
/// The signer's algorithm is configurable, so a fixed allowlist either rejects a valid
/// configuration or accepts an algorithm the key was never meant for. Deriving the list from
/// the key named by the token's <c>kid</c> does neither. Every key-type rule lives in
/// <see cref="ByKeyType"/>: a new key type (ML-DSA's <c>AKP</c>, say) is one entry there.
/// </remarks>
internal static class SigningAlgorithms
{
    private const string Rsa = JsonWebAlgorithmsKeyTypes.RSA;
    private const string Ec = JsonWebAlgorithmsKeyTypes.EllipticCurve;

    /// <summary>
    /// The algorithms each key type accepts, keyed by JWK <c>kty</c> and, for EC keys, <c>crv</c>.
    /// Anything absent — <c>oct</c> (HS*), <c>OKP</c> (EdDSA), and therefore <c>none</c> — is
    /// refused.
    /// </summary>
    private static readonly Dictionary<(string Kty, string? Crv), string[]> ByKeyType = new()
    {
        [(Rsa, null)] =
        [
            SecurityAlgorithms.RsaSha256,
            SecurityAlgorithms.RsaSha384,
            SecurityAlgorithms.RsaSha512,
            SecurityAlgorithms.RsaSsaPssSha256,
            SecurityAlgorithms.RsaSsaPssSha384,
            SecurityAlgorithms.RsaSsaPssSha512,
        ],
        [(Ec, JsonWebKeyECTypes.P256)] = [SecurityAlgorithms.EcdsaSha256],
        [(Ec, JsonWebKeyECTypes.P384)] = [SecurityAlgorithms.EcdsaSha384],
        [(Ec, JsonWebKeyECTypes.P521)] = [SecurityAlgorithms.EcdsaSha512],
    };

    /// <summary>
    /// The NIST curves by OID and by the friendly names platforms report when the OID is unset.
    /// </summary>
    private static readonly Dictionary<string, string> CurveByOid = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1.2.840.10045.3.1.7"] = JsonWebKeyECTypes.P256,
        ["nistP256"] = JsonWebKeyECTypes.P256,
        ["ECDSA_P256"] = JsonWebKeyECTypes.P256,
        ["secp256r1"] = JsonWebKeyECTypes.P256,
        ["1.3.132.0.34"] = JsonWebKeyECTypes.P384,
        ["nistP384"] = JsonWebKeyECTypes.P384,
        ["ECDSA_P384"] = JsonWebKeyECTypes.P384,
        ["secp384r1"] = JsonWebKeyECTypes.P384,
        ["1.3.132.0.35"] = JsonWebKeyECTypes.P521,
        ["nistP521"] = JsonWebKeyECTypes.P521,
        ["ECDSA_P521"] = JsonWebKeyECTypes.P521,
        ["secp521r1"] = JsonWebKeyECTypes.P521,
    };

    /// <summary>
    /// Lists the algorithms a token signed by <paramref name="key"/> may use.
    /// </summary>
    /// <param name="key">The resolved signing key.</param>
    /// <param name="keySet">
    /// The key set <paramref name="key"/> came from, read for the JWK's own <c>alg</c>, which
    /// does not survive the conversion to an <see cref="RsaSecurityKey"/>.
    /// </param>
    /// <returns>
    /// The allowed algorithms: one when the JWK pins an <c>alg</c>, none for an unsupported
    /// key type or a pinned <c>alg</c> the key type cannot use.
    /// </returns>
    internal static IReadOnlyList<string> AllowedFor(SecurityKey key, JsonWebKeySet? keySet)
    {
        ArgumentNullException.ThrowIfNull(key);

        var type = Describe(key);
        if (type is null || !ByKeyType.TryGetValue(type.Value, out var allowed))
        {
            return [];
        }

        var pinned = key is JsonWebKey jwk
            ? jwk.Alg
            : keySet?.Keys.FirstOrDefault(candidate =>
                string.Equals(candidate.KeyId, key.KeyId, StringComparison.Ordinal)
                && string.Equals(candidate.Kty, type.Value.Kty, StringComparison.Ordinal))?.Alg;

        if (string.IsNullOrEmpty(pinned))
        {
            return allowed;
        }

        return allowed.Contains(pinned, StringComparer.Ordinal) ? [pinned] : [];
    }

    private static (string Kty, string? Crv)? Describe(SecurityKey key) => key switch
    {
        JsonWebKey jwk when string.Equals(jwk.Kty, Ec, StringComparison.Ordinal) => (Ec, jwk.Crv),
        JsonWebKey jwk => (jwk.Kty, null),
        RsaSecurityKey => (Rsa, null),
        ECDsaSecurityKey ecdsa => DescribeEcdsa(ecdsa.ECDsa),
        X509SecurityKey { PublicKey: RSA } => (Rsa, null),
        X509SecurityKey { PublicKey: ECDsa ecdsa } => DescribeEcdsa(ecdsa),
        _ => null,
    };

    private static (string Kty, string? Crv)? DescribeEcdsa(ECDsa ecdsa)
    {
        var oid = ecdsa.ExportParameters(includePrivateParameters: false).Curve.Oid;
        var name = oid?.Value ?? oid?.FriendlyName;
        return name is not null && CurveByOid.TryGetValue(name, out var crv) ? (Ec, crv) : null;
    }
}
