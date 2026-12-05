// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Progmasoft.Tazel.Cache;

/// <summary>The algorithms that sign the results of a remote cache.</summary>
internal enum SigningAlgorithm
{
    /// <summary>Ed25519 (RFC 8032).</summary>
    Ed25519,

    /// <summary>ML-DSA-65 (FIPS 204).</summary>
    MlDsa65,

    /// <summary>
    /// Ed25519 and ML-DSA-65 together: a signature is taken only when both verify, so it holds while either does.
    /// </summary>
    Ed25519MlDsa65,
}

/// <summary>
/// A key of a remote cache, written as <c>algorithm:base64</c>: <c>ed25519:</c>, <c>ml-dsa-65:</c> or
/// <c>ed25519+ml-dsa-65:</c>.
/// </summary>
/// <remarks>
/// <para>
/// A public key is the raw 32 bytes for Ed25519 and the 1952-byte encoded key for ML-DSA-65; a signing key is the
/// 32-byte seed of either. A key of <c>ed25519+ml-dsa-65</c> is the Ed25519 key followed by the ML-DSA-65 key, and its
/// signature the 64-byte Ed25519 signature followed by the ML-DSA-65 signature. Each half signs the message after
/// <see cref="HybridLabel"/>, so neither half is a valid signature of the message alone, and a hybrid signature cannot
/// be cut down to one of its algorithms. Everything comes from BouncyCastle, the same on every host.
/// </para>
/// <para>
/// RSA-4096 keys (<c>rsa-4096:</c>, Tazel 0.2.0 to 0.5.0) are refused: the post-quantum move of December 2026 keeps
/// only algorithms that hold, or that come with ML-DSA.
/// </para>
/// </remarks>
internal sealed class CacheKey
{
    /// <summary>What both halves of an <c>ed25519+ml-dsa-65</c> signature sign before the message.</summary>
    public static readonly byte[] HybridLabel = Encoding.ASCII.GetBytes("tazel cache signature ed25519+ml-dsa-65\0");

    private const string RemovedRsa = "rsa-4096";
    private const int Ed25519KeyLength = 32;
    private const int Ed25519SignatureLength = 64;
    private const int MlDsa65PublicLength = 1952;
    private const int SeedLength = 32;

    private CacheKey(SigningAlgorithm algorithm, byte[] bytes, bool isSigning)
    {
        Algorithm = algorithm;
        Bytes = bytes;
        IsSigning = isSigning;
    }

    public SigningAlgorithm Algorithm { get; }

    public bool IsSigning { get; }

    private byte[] Bytes { get; }

    /// <summary>The name of <paramref name="algorithm"/> as keys and signatures write it.</summary>
    public static string NameOf(SigningAlgorithm algorithm) => algorithm switch
    {
        SigningAlgorithm.Ed25519 => "ed25519",
        SigningAlgorithm.MlDsa65 => "ml-dsa-65",
        _ => "ed25519+ml-dsa-65",
    };

    /// <summary>The algorithm named <paramref name="name"/>, or null.</summary>
    public static SigningAlgorithm? AlgorithmNamed(string name) => name switch
    {
        "ed25519" => SigningAlgorithm.Ed25519,
        "ml-dsa-65" => SigningAlgorithm.MlDsa65,
        "ed25519+ml-dsa-65" => SigningAlgorithm.Ed25519MlDsa65,
        _ => null,
    };

    /// <summary>Reads a public key; <paramref name="what"/> names it in an error.</summary>
    public static CacheKey ParsePublic(string text, string what) => Parse(text, what, isSigning: false);

    /// <summary>Reads a signing key; <paramref name="what"/> names it in an error.</summary>
    public static CacheKey ParseSigning(string text, string what) => Parse(text, what, isSigning: true);

    /// <summary>A new key pair of <paramref name="algorithm"/>, as text.</summary>
    public static (string PublicKey, string SigningKey) Generate(SigningAlgorithm algorithm)
    {
        var name = NameOf(algorithm) + ":";
        var (publicKey, signingKey) = algorithm switch
        {
            SigningAlgorithm.Ed25519 => GenerateEd25519(),
            SigningAlgorithm.MlDsa65 => GenerateMlDsa65(),
            _ => Concatenate(GenerateEd25519(), GenerateMlDsa65()),
        };
        return (name + Convert.ToBase64String(publicKey), name + Convert.ToBase64String(signingKey));
    }

    /// <summary>The signature of <paramref name="message"/>; this must be a signing key.</summary>
    public byte[] Sign(byte[] message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!IsSigning)
        {
            throw new InvalidOperationException("a public key does not sign");
        }

        switch (Algorithm)
        {
            case SigningAlgorithm.Ed25519:
                return SignEd25519(Bytes, message);
            case SigningAlgorithm.MlDsa65:
                return SignMlDsa65(Bytes, message);
            default:
            {
                var labelled = Labelled(message);
                return [.. SignEd25519(Bytes.AsSpan(0, SeedLength).ToArray(), labelled),
                    .. SignMlDsa65(Bytes.AsSpan(SeedLength).ToArray(), labelled)];
            }
        }
    }

    /// <summary>Whether <paramref name="signature"/> is this public key's signature of <paramref name="message"/>.</summary>
    public bool Verify(byte[] message, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(signature);
        switch (Algorithm)
        {
            case SigningAlgorithm.Ed25519:
                return VerifyEd25519(Bytes, message, signature);
            case SigningAlgorithm.MlDsa65:
                return VerifyMlDsa65(Bytes, message, signature);
            default:
            {
                if (signature.Length <= Ed25519SignatureLength)
                {
                    return false;
                }

                var labelled = Labelled(message);
                // Both halves are checked, the second even when the first fails, so the time says nothing of which.
                var classical = VerifyEd25519(Bytes.AsSpan(0, Ed25519KeyLength).ToArray(), labelled,
                    signature.AsSpan(0, Ed25519SignatureLength).ToArray());
                var postQuantum = VerifyMlDsa65(Bytes.AsSpan(Ed25519KeyLength).ToArray(), labelled,
                    signature.AsSpan(Ed25519SignatureLength).ToArray());
                return classical & postQuantum;
            }
        }
    }

    private static (byte[] Public, byte[] Signing) GenerateEd25519()
    {
        var signing = new Ed25519PrivateKeyParameters(new SecureRandom());
        return (signing.GeneratePublicKey().GetEncoded(), signing.GetEncoded());
    }

    private static (byte[] Public, byte[] Signing) GenerateMlDsa65()
    {
        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_65));
        var pair = generator.GenerateKeyPair();
        return (((MLDsaPublicKeyParameters)pair.Public).GetEncoded(), ((MLDsaPrivateKeyParameters)pair.Private).GetSeed());
    }

    private static (byte[] Public, byte[] Signing) Concatenate((byte[] Public, byte[] Signing) first, (byte[] Public, byte[] Signing) second) =>
        ([.. first.Public, .. second.Public], [.. first.Signing, .. second.Signing]);

    private static byte[] Labelled(byte[] message) => [.. HybridLabel, .. message];

    private static byte[] SignEd25519(byte[] seed, byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(seed));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    private static byte[] SignMlDsa65(byte[] seed, byte[] message)
    {
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
        signer.Init(true, MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, seed));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    private static bool VerifyEd25519(byte[] key, byte[] message, byte[] signature)
    {
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(key));
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature);
    }

    private static bool VerifyMlDsa65(byte[] key, byte[] message, byte[] signature)
    {
        var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
        verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, key));
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature);
    }

    private static CacheKey Parse(string text, string what, bool isSigning)
    {
        ArgumentNullException.ThrowIfNull(text);
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0 && text[..colon] == RemovedRsa)
        {
            throw new FormatException($"{what} is an rsa-4096 key, which Tazel no longer takes; make a new pair with " +
                "tazel cache keygen (ed25519+ml-dsa-65 by default)");
        }

        if (colon < 0 || AlgorithmNamed(text[..colon]) is not { } algorithm)
        {
            throw new FormatException($"{what} does not start with ed25519:, ml-dsa-65: or ed25519+ml-dsa-65:");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text[(colon + 1)..].Trim());
        }
        catch (FormatException)
        {
            throw new FormatException($"{what} is not base64 after {text[..colon]}:");
        }

        if (bytes.Length != LengthOf(algorithm, isSigning))
        {
            throw new FormatException($"{what} is not a {(isSigning ? "signing" : "public")} key of {text[..colon]}");
        }

        return new CacheKey(algorithm, bytes, isSigning);
    }

    /// <summary>The length of a key of <paramref name="algorithm"/>.</summary>
    private static int LengthOf(SigningAlgorithm algorithm, bool isSigning) => (algorithm, isSigning) switch
    {
        (_, true) when algorithm == SigningAlgorithm.Ed25519MlDsa65 => 2 * SeedLength,
        (_, true) => SeedLength,
        (SigningAlgorithm.Ed25519, false) => Ed25519KeyLength,
        (SigningAlgorithm.MlDsa65, false) => MlDsa65PublicLength,
        _ => Ed25519KeyLength + MlDsa65PublicLength,
    };
}
