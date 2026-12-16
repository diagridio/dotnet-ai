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

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Diagrid.AI.Identity.Test.TestUtilities;
using Microsoft.IdentityModel.Tokens;

namespace Diagrid.AI.Identity.Test;

/// <summary>
/// Pins that the accepted algorithm follows the key the token's <c>kid</c> names. Tokens are
/// signed by hand so a header can claim an algorithm the key does not fit.
/// </summary>
public sealed class JwksVerifierAlgorithmTests
{
    private const string Kid = "signing-key";

    [Theory]
    [InlineData("RS256", "RSA")]
    [InlineData("RS384", "RSA")]
    [InlineData("RS512", "RSA")]
    [InlineData("PS256", "RSA")]
    [InlineData("PS384", "RSA")]
    [InlineData("PS512", "RSA")]
    [InlineData("ES256", "P-256")]
    [InlineData("ES384", "P-384")]
    [InlineData("ES512", "P-521")]
    public async Task VerifyAsync_AlgorithmFitsKey_Verifies(string alg, string key)
    {
        using var signer = Signer.Create(key);

        var claims = await VerifyAsync(signer.ToJwk(), signer.Sign(alg));

        Assert.Equal(TokenFactory.Subject, claims["sub"]);
    }

    [Theory]
    [InlineData("ES256", "RSA")]
    [InlineData("ES256", "P-384")]
    [InlineData("ES384", "P-256")]
    [InlineData("ES512", "P-384")]
    [InlineData("RS256", "P-256")]
    [InlineData("PS256", "P-256")]
    [InlineData("none", "RSA")]
    [InlineData("none", "P-256")]
    [InlineData("HS256", "RSA")]
    [InlineData("HS256", "P-256")]
    [InlineData("EdDSA", "RSA")]
    [InlineData("XS256", "RSA")]
    public async Task VerifyAsync_AlgorithmDoesNotFitKey_IsRejected(string alg, string key)
    {
        using var signer = Signer.Create(key);

        var exception = await Assert.ThrowsAsync<TokenVerificationException>(
            () => VerifyAsync(signer.ToJwk(), signer.Sign(alg)));

        Assert.Equal("oauth.invalid_token", exception.Code);
    }

    [Theory]
    [InlineData("RS256", "RS256", "RSA")]
    [InlineData("PS512", "PS512", "RSA")]
    [InlineData("ES384", "ES384", "P-384")]
    public async Task VerifyAsync_AlgorithmMatchesJwkAlg_Verifies(string alg, string jwkAlg, string key)
    {
        using var signer = Signer.Create(key);

        var claims = await VerifyAsync(signer.ToJwk(jwkAlg), signer.Sign(alg));

        Assert.Equal(TokenFactory.Subject, claims["sub"]);
    }

    [Theory]
    [InlineData("PS256", "RS256", "RSA")]
    [InlineData("RS512", "RS256", "RSA")]
    [InlineData("ES256", "ES384", "P-256")]
    [InlineData("ES256", "HS256", "P-256")]
    public async Task VerifyAsync_AlgorithmDiffersFromJwkAlg_IsRejected(string alg, string jwkAlg, string key)
    {
        using var signer = Signer.Create(key);

        var exception = await Assert.ThrowsAsync<TokenVerificationException>(
            () => VerifyAsync(signer.ToJwk(jwkAlg), signer.Sign(alg)));

        Assert.Equal("oauth.invalid_token", exception.Code);
    }

    [Theory]
    [InlineData("RS256", true)]
    [InlineData("PS256", false)]
    public async Task VerifyAsync_RotatedKeyWithJwkAlg_EnforcesTheAlg(string alg, bool accepted)
    {
        // The rotated key's `alg` lives only in the re-fetched key set, so the pin must be read
        // from there rather than the set cached before the rotation.
        using var original = Signer.Create("RSA", "original-key");
        using var rotated = Signer.Create("RSA", "rotated-key");
        var handler = StubHttpMessageHandler.Json(ToJwks(original.ToJwk()));
        using var client = new HttpClient(handler);
        using var verifier = new JwksVerifier(TokenFactory.Issuer, TokenFactory.JwksUri, httpClient: client);
        await verifier.VerifyAsync(original.Sign("RS256"), TestContext.Current.CancellationToken);

        handler.JsonBody = ToJwks(rotated.ToJwk("RS256"));
        var verify = () => verifier.VerifyAsync(rotated.Sign(alg), TestContext.Current.CancellationToken);

        if (accepted)
        {
            Assert.Equal(TokenFactory.Subject, (await verify())["sub"]);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<TokenVerificationException>(verify);
            Assert.Equal("oauth.invalid_token", exception.Code);
        }
    }

    [Theory]
    [InlineData("HS256", "oct")]
    [InlineData("EdDSA", "OKP")]
    public void AllowedFor_UnsupportedKeyType_AllowsNothing(string alg, string kty)
    {
        var key = new JsonWebKey { Kty = kty, Alg = alg, KeyId = Kid };

        Assert.Empty(SigningAlgorithms.AllowedFor(key, keySet: null));
    }

    [Theory]
    [InlineData("1.2.840.10045.3.1.7", "ES256")]
    [InlineData("1.3.132.0.34", "ES384")]
    [InlineData("1.3.132.0.35", "ES512")]
    public void AllowedFor_EcdsaSecurityKey_FollowsCurve(string curveOid, string expected)
    {
        using var ecdsa = ECDsa.Create(ECCurve.CreateFromValue(curveOid));

        Assert.Equal(new[] { expected }, SigningAlgorithms.AllowedFor(new ECDsaSecurityKey(ecdsa), keySet: null));
    }

    private static async Task<IReadOnlyDictionary<string, object>> VerifyAsync(JsonObject jwk, string token)
    {
        using var client = new HttpClient(StubHttpMessageHandler.Json(ToJwks(jwk)));
        using var verifier = new JwksVerifier(TokenFactory.Issuer, TokenFactory.JwksUri, httpClient: client);

        return await verifier.VerifyAsync(token, TestContext.Current.CancellationToken);
    }

    private static string ToJwks(JsonObject jwk) => new JsonObject { ["keys"] = new JsonArray(jwk) }.ToJsonString();

    private sealed class Signer : IDisposable
    {
        private readonly RSA? _rsa;
        private readonly ECDsa? _ecdsa;
        private readonly string? _crv;
        private string _kid = Kid;

        private Signer(RSA rsa) => _rsa = rsa;

        private Signer(ECDsa ecdsa, string crv)
        {
            _ecdsa = ecdsa;
            _crv = crv;
        }

        internal static Signer Create(string key, string kid = Kid)
        {
            var signer = key switch
            {
                "RSA" => new Signer(RSA.Create(2048)),
                "P-256" => new Signer(ECDsa.Create(ECCurve.NamedCurves.nistP256), key),
                "P-384" => new Signer(ECDsa.Create(ECCurve.NamedCurves.nistP384), key),
                "P-521" => new Signer(ECDsa.Create(ECCurve.NamedCurves.nistP521), key),
                _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
            };
            signer._kid = kid;
            return signer;
        }

        internal JsonObject ToJwk(string? alg = null)
        {
            JsonObject jwk;
            if (_rsa is not null)
            {
                var parameters = _rsa.ExportParameters(includePrivateParameters: false);
                jwk = new JsonObject
                {
                    ["kty"] = "RSA",
                    ["n"] = Base64UrlEncoder.Encode(parameters.Modulus!),
                    ["e"] = Base64UrlEncoder.Encode(parameters.Exponent!),
                };
            }
            else
            {
                var parameters = _ecdsa!.ExportParameters(includePrivateParameters: false);
                jwk = new JsonObject
                {
                    ["kty"] = "EC",
                    ["crv"] = _crv,
                    ["x"] = Base64UrlEncoder.Encode(parameters.Q.X!),
                    ["y"] = Base64UrlEncoder.Encode(parameters.Q.Y!),
                };
            }

            jwk["kid"] = _kid;
            jwk["use"] = "sig";
            if (alg is not null)
            {
                jwk["alg"] = alg;
            }

            return jwk;
        }

        /// <summary>
        /// Signs a token whose header claims <paramref name="alg"/>, using the digest the claim
        /// implies, so a header that does not fit the key still carries a real signature.
        /// </summary>
        internal string Sign(string alg)
        {
            var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
                .ToString(CultureInfo.InvariantCulture);
            var header = $$"""{"alg":"{{alg}}","typ":"JWT","kid":"{{_kid}}"}""";
            var payload = $$"""{"sub":"{{TokenFactory.Subject}}","iss":"{{TokenFactory.Issuer}}","exp":{{exp}}}""";
            var signingInput = Base64UrlEncoder.Encode(header) + "." + Base64UrlEncoder.Encode(payload);
            var data = Encoding.ASCII.GetBytes(signingInput);

            var signature = alg switch
            {
                "none" => Array.Empty<byte>(),
                "HS256" => HMACSHA256.HashData(RandomNumberGenerator.GetBytes(32), data),
                _ when alg.StartsWith("RS", StringComparison.Ordinal) && _rsa is not null =>
                    _rsa.SignData(data, Hash(alg), RSASignaturePadding.Pkcs1),
                _ when alg.StartsWith("PS", StringComparison.Ordinal) && _rsa is not null =>
                    _rsa.SignData(data, Hash(alg), RSASignaturePadding.Pss),
                _ when _rsa is not null => _rsa.SignData(data, Hash(alg), RSASignaturePadding.Pkcs1),
                _ => _ecdsa!.SignData(data, Hash(alg)),
            };

            return signingInput + "." + Base64UrlEncoder.Encode(signature);
        }

        public void Dispose()
        {
            _rsa?.Dispose();
            _ecdsa?.Dispose();
        }

        private static HashAlgorithmName Hash(string alg) => alg[^3..] switch
        {
            "384" => HashAlgorithmName.SHA384,
            "512" => HashAlgorithmName.SHA512,
            _ => HashAlgorithmName.SHA256,
        };
    }
}
