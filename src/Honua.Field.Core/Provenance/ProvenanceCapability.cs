// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Honua.Sdk.Field.Provenance;

namespace Honua.Field.Core.Provenance;

/// <summary>
/// Probes whether the current runtime can execute each <see cref="ProvenanceSignatureAlgorithm"/>
/// provided by <c>Honua.Sdk.Field.Provenance</c>.
/// </summary>
public interface IProvenanceCapabilityProbe
{
    /// <summary>Returns whether <paramref name="algorithm"/> is operational on this runtime.</summary>
    /// <param name="algorithm">Signature algorithm to probe.</param>
    /// <returns><see langword="true"/> when key generation, signing, and verification succeed.</returns>
    bool IsAlgorithmSupported(ProvenanceSignatureAlgorithm algorithm);
}

/// <summary>
/// Raised when a provenance signing policy requires an algorithm that is unavailable or disallowed
/// on the current runtime (fail-closed enforcement).
/// </summary>
public sealed class ProvenanceAlgorithmUnavailableException : NotSupportedException
{
    /// <summary>Creates the exception for a requested algorithm.</summary>
    /// <param name="requestedAlgorithm">The algorithm that could not be satisfied.</param>
    /// <param name="message">Explanation of why the algorithm could not be used.</param>
    public ProvenanceAlgorithmUnavailableException(ProvenanceSignatureAlgorithm requestedAlgorithm, string message)
        : base(message)
    {
        RequestedAlgorithm = requestedAlgorithm;
    }

    /// <summary>The signature algorithm requested by the caller or policy.</summary>
    public ProvenanceSignatureAlgorithm RequestedAlgorithm { get; }
}

/// <summary>Result of resolving an effective signing algorithm against runtime capabilities.</summary>
/// <param name="Algorithm">The selected signature algorithm.</param>
/// <param name="FallbackUsed">Whether the policy fell back from its preferred algorithm to classical Ed25519.</param>
public sealed record ProvenanceAlgorithmResolution(
    ProvenanceSignatureAlgorithm Algorithm,
    bool FallbackUsed);

/// <summary>
/// Policy governing algorithm selection and fail-closed post-quantum enforcement for capture provenance.
/// </summary>
public sealed record ProvenanceSigningPolicy
{
    /// <summary>
    /// Requires hybrid post-quantum composite <c>Ed25519 + ML-DSA-65</c> signing and fails closed
    /// if the runtime lacks ML-DSA-65 support.
    /// </summary>
    public static ProvenanceSigningPolicy HybridPostQuantumRequired { get; } = new()
    {
        PreferredAlgorithm = ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65,
        RequirePostQuantum = true,
        AllowClassicalFallback = false,
    };

    /// <summary>
    /// Requires pure FIPS 204 <c>ML-DSA-65</c> signing and fails closed if unavailable.
    /// </summary>
    public static ProvenanceSigningPolicy PureMlDsa65Required { get; } = new()
    {
        PreferredAlgorithm = ProvenanceSignatureAlgorithm.MlDsa65,
        RequirePostQuantum = true,
        AllowClassicalFallback = false,
    };

    /// <summary>
    /// Prefers hybrid <c>Ed25519 + ML-DSA-65</c> signing and falls back explicitly to classical
    /// <c>Ed25519</c> only when post-quantum signing is unavailable on the host runtime.
    /// </summary>
    public static ProvenanceSigningPolicy HybridWithClassicalFallback { get; } = new()
    {
        PreferredAlgorithm = ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65,
        RequirePostQuantum = false,
        AllowClassicalFallback = true,
    };

    /// <summary>Selects classical <c>Ed25519</c> signing for legacy compatibility workflows.</summary>
    public static ProvenanceSigningPolicy ClassicalEd25519 { get; } = new()
    {
        PreferredAlgorithm = ProvenanceSignatureAlgorithm.Ed25519,
        RequirePostQuantum = false,
        AllowClassicalFallback = false,
    };

    /// <summary>Preferred signature algorithm to use when supported.</summary>
    public ProvenanceSignatureAlgorithm PreferredAlgorithm { get; init; } =
        ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65;

    /// <summary>
    /// When <see langword="true"/>, signing fails closed unless the selected algorithm provides
    /// post-quantum security (<c>ML-DSA-65</c> or <c>Ed25519 + ML-DSA-65</c>).
    /// </summary>
    public bool RequirePostQuantum { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/> and <see cref="RequirePostQuantum"/> is <see langword="false"/>,
    /// allows falling back to classical <c>Ed25519</c> if <see cref="PreferredAlgorithm"/> is unavailable.
    /// </summary>
    public bool AllowClassicalFallback { get; init; }

    /// <summary>Resolves the effective algorithm against the supplied capability probe.</summary>
    /// <param name="capabilityProbe">Optional capability probe; defaults to <see cref="SdkProvenanceCapabilityProbe.Default"/>.</param>
    /// <returns>The resolved algorithm and whether classical fallback occurred.</returns>
    /// <exception cref="ProvenanceAlgorithmUnavailableException">
    /// Thrown when the required algorithm is unsupported or post-quantum signing is required but unavailable.
    /// </exception>
    public ProvenanceAlgorithmResolution ResolveAlgorithm(IProvenanceCapabilityProbe? capabilityProbe = null)
    {
        if (!Enum.IsDefined(PreferredAlgorithm))
        {
            throw new ProvenanceAlgorithmUnavailableException(
                PreferredAlgorithm,
                $"Provenance signature algorithm '{PreferredAlgorithm}' is not recognized.");
        }

        if (RequirePostQuantum && !PreferredAlgorithm.IsPostQuantum())
        {
            throw new ProvenanceAlgorithmUnavailableException(
                PreferredAlgorithm,
                $"Provenance policy requires post-quantum signing, but preferred algorithm '{PreferredAlgorithm.ToWireId()}' is classical.");
        }

        var probe = capabilityProbe ?? SdkProvenanceCapabilityProbe.Default;
        if (probe.IsAlgorithmSupported(PreferredAlgorithm))
        {
            return new ProvenanceAlgorithmResolution(PreferredAlgorithm, FallbackUsed: false);
        }

        if (!RequirePostQuantum
            && AllowClassicalFallback
            && PreferredAlgorithm != ProvenanceSignatureAlgorithm.Ed25519
            && probe.IsAlgorithmSupported(ProvenanceSignatureAlgorithm.Ed25519))
        {
            return new ProvenanceAlgorithmResolution(ProvenanceSignatureAlgorithm.Ed25519, FallbackUsed: true);
        }

        throw new ProvenanceAlgorithmUnavailableException(
            PreferredAlgorithm,
            RequirePostQuantum
                ? $"Post-quantum provenance algorithm '{PreferredAlgorithm.ToWireId()}' is required by policy but unavailable on this runtime."
                : $"Provenance algorithm '{PreferredAlgorithm.ToWireId()}' is unavailable on this runtime and no permitted fallback is available.");
    }

    /// <summary>Validates that an already-provisioned signing key satisfies this policy and runtime capabilities.</summary>
    /// <param name="signingKey">Signing key to validate.</param>
    /// <param name="capabilityProbe">Optional capability probe; defaults to <see cref="SdkProvenanceCapabilityProbe.Default"/>.</param>
    /// <returns>The resolved algorithm metadata matching <paramref name="signingKey"/>.</returns>
    public ProvenanceAlgorithmResolution ValidateSigningKey(
        ProvenanceSigningKey signingKey,
        IProvenanceCapabilityProbe? capabilityProbe = null)
    {
        ArgumentNullException.ThrowIfNull(signingKey);

        if (!Enum.IsDefined(signingKey.Algorithm))
        {
            throw new ProvenanceAlgorithmUnavailableException(
                signingKey.Algorithm,
                $"Provenance signature algorithm '{signingKey.Algorithm}' is not recognized.");
        }

        var resolution = ResolveAlgorithm(capabilityProbe);
        if (signingKey.Algorithm != resolution.Algorithm)
        {
            throw new ProvenanceAlgorithmUnavailableException(
                signingKey.Algorithm,
                $"Provenance signing key algorithm '{signingKey.Algorithm.ToWireId()}' does not match policy-selected algorithm '{resolution.Algorithm.ToWireId()}'.");
        }

        return resolution;
    }
}

/// <summary>
/// Default capability probe backed directly by <c>Honua.Sdk.Field.Provenance</c> (Honua.Sdk 7.0.0)
/// managed Ed25519, ML-DSA-65, and composite signing primitives.
/// </summary>
public sealed class SdkProvenanceCapabilityProbe : IProvenanceCapabilityProbe
{
    private static readonly byte[] SelfTestPayload = "honua.field.provenance.capability.v1"u8.ToArray();

    private readonly ConcurrentDictionary<ProvenanceSignatureAlgorithm, bool> _cache = new();

    /// <summary>Shared process-wide capability probe instance.</summary>
    public static SdkProvenanceCapabilityProbe Default { get; } = new();

    /// <inheritdoc />
    public bool IsAlgorithmSupported(ProvenanceSignatureAlgorithm algorithm)
    {
        if (!Enum.IsDefined(algorithm))
        {
            return false;
        }

        return _cache.GetOrAdd(algorithm, ProbeAlgorithm);
    }

    /// <summary>Returns all provenance signature algorithms operational on this runtime.</summary>
    /// <returns>Supported algorithms in preference order (hybrid PQC, pure PQC, classical).</returns>
    public IReadOnlyList<ProvenanceSignatureAlgorithm> GetSupportedAlgorithms()
    {
        ProvenanceSignatureAlgorithm[] ordered =
        [
            ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65,
            ProvenanceSignatureAlgorithm.MlDsa65,
            ProvenanceSignatureAlgorithm.Ed25519,
        ];

        return ordered.Where(IsAlgorithmSupported).ToList();
    }

    /// <summary>Generates a fresh <see cref="ProvenanceSigningKey"/> using <c>Honua.Sdk 7.0.0</c>.</summary>
    /// <param name="algorithm">Signature algorithm to generate a key pair for.</param>
    /// <returns>A newly generated signing key bound to <paramref name="algorithm"/>.</returns>
    public static ProvenanceSigningKey GenerateSigningKey(
        ProvenanceSignatureAlgorithm algorithm = ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65)
    {
        var (privateKey, _) = algorithm switch
        {
            ProvenanceSignatureAlgorithm.Ed25519 => Ed25519Signing.GenerateKeyPair(),
            ProvenanceSignatureAlgorithm.MlDsa65 => MlDsa65Signing.GenerateKeyPair(),
            ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65 => CompositeProvenanceSigning.GenerateKeyPair(),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unsupported provenance signature algorithm."),
        };

        return new ProvenanceSigningKey(privateKey, algorithm);
    }

    private static bool ProbeAlgorithm(ProvenanceSignatureAlgorithm algorithm)
    {
        try
        {
            return algorithm switch
            {
                ProvenanceSignatureAlgorithm.Ed25519 => VerifySelfTest(
                    Ed25519Signing.GenerateKeyPair(),
                    Ed25519Signing.Sign,
                    Ed25519Signing.Verify),
                ProvenanceSignatureAlgorithm.MlDsa65 => VerifySelfTest(
                    MlDsa65Signing.GenerateKeyPair(),
                    MlDsa65Signing.Sign,
                    MlDsa65Signing.Verify),
                ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65 => VerifySelfTest(
                    CompositeProvenanceSigning.GenerateKeyPair(),
                    CompositeProvenanceSigning.Sign,
                    CompositeProvenanceSigning.Verify),
                _ => false,
            };
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or CryptographicException or TypeInitializationException)
        {
            return false;
        }
    }

    private static bool VerifySelfTest(
        (byte[] PrivateKey, byte[] PublicKey) keyPair,
        Func<byte[], byte[], byte[]> sign,
        Func<byte[], byte[], byte[], bool> verify)
    {
        var signature = sign(SelfTestPayload, keyPair.PrivateKey);
        return verify(SelfTestPayload, signature, keyPair.PublicKey);
    }
}

/// <summary>Human-readable algorithm labels shared across Core diagnostics and Presentation views.</summary>
public static class ProvenanceAlgorithmLabels
{
    /// <summary>Formats a <see cref="ProvenanceSignatureAlgorithm"/> for human display.</summary>
    /// <param name="algorithm">Signature algorithm, or <see langword="null"/> when unsigned.</param>
    /// <returns>Display label such as <c>Ed25519 + ML-DSA-65</c>, <c>ML-DSA-65</c>, or <c>Ed25519</c>.</returns>
    public static string ToDisplayName(ProvenanceSignatureAlgorithm? algorithm) => algorithm switch
    {
        ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65 => "Ed25519 + ML-DSA-65",
        ProvenanceSignatureAlgorithm.MlDsa65 => "ML-DSA-65",
        ProvenanceSignatureAlgorithm.Ed25519 => "Ed25519",
        null => "None",
        _ => algorithm.Value.ToString(),
    };
}
