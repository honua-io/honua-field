// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Provenance;

/// <summary>
/// Signs <see cref="FieldRecord"/> captures into <see cref="SignedRecordProvenance"/> envelopes using
/// <c>Honua.Sdk 7.0.0</c>'s <see cref="ProvenanceSigner"/> (<c>Ed25519 + ML-DSA-65</c> hybrid composite,
/// pure <c>ML-DSA-65</c>, or classical <c>Ed25519</c>).
/// </summary>
public static class RecordProvenanceSigner
{
    /// <summary>
    /// Signs a captured <see cref="FieldRecord"/> using the supplied <see cref="ProvenanceSigningKey"/>.
    /// </summary>
    /// <param name="record">Captured record whose values, repeats, location, and media digests are bound.</param>
    /// <param name="context">Capture actor, device, timestamp, form version, and audit-chain tip context.</param>
    /// <param name="signingKey">SDK 7.0.0 algorithm-bound signing key.</param>
    /// <param name="policy">Optional signing policy enforcing post-quantum requirements.</param>
    /// <param name="capabilityProbe">Optional runtime capability probe.</param>
    /// <returns>A signed provenance envelope ready for storage or export.</returns>
    public static SignedRecordProvenance SignCapture(
        FieldRecord record,
        RecordProvenanceCaptureContext context,
        ProvenanceSigningKey signingKey,
        ProvenanceSigningPolicy? policy = null,
        IProvenanceCapabilityProbe? capabilityProbe = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(signingKey);

        var probe = capabilityProbe ?? SdkProvenanceCapabilityProbe.Default;
        var fallbackUsed = false;
        if (policy is not null)
        {
            fallbackUsed = policy.ValidateSigningKey(signingKey, probe).FallbackUsed;
        }
        else if (!probe.IsAlgorithmSupported(signingKey.Algorithm))
        {
            throw new ProvenanceAlgorithmUnavailableException(
                signingKey.Algorithm,
                $"Provenance algorithm '{signingKey.Algorithm.ToWireId()}' is unavailable on this runtime.");
        }

        return SignCore(record, context, signingKey, fallbackUsed);
    }

    /// <summary>
    /// Resolves the signing algorithm according to <paramref name="policy"/> and runtime capabilities,
    /// obtains the matching <see cref="ProvenanceSigningKey"/> from <paramref name="keyResolver"/>,
    /// and signs the captured <see cref="FieldRecord"/>.
    /// </summary>
    /// <param name="record">Captured record to sign.</param>
    /// <param name="context">Capture metadata and audit-chain anchor context.</param>
    /// <param name="keyResolver">Callback providing a signing key for the resolved algorithm.</param>
    /// <param name="policy">Signing policy; defaults to <see cref="ProvenanceSigningPolicy.HybridPostQuantumRequired"/>.</param>
    /// <param name="capabilityProbe">Optional runtime capability probe.</param>
    /// <returns>A signed provenance envelope carrying explicit algorithm and fallback metadata.</returns>
    public static SignedRecordProvenance SignCapture(
        FieldRecord record,
        RecordProvenanceCaptureContext context,
        Func<ProvenanceSignatureAlgorithm, ProvenanceSigningKey> keyResolver,
        ProvenanceSigningPolicy? policy = null,
        IProvenanceCapabilityProbe? capabilityProbe = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(keyResolver);

        var effectivePolicy = policy ?? ProvenanceSigningPolicy.HybridPostQuantumRequired;
        var resolution = effectivePolicy.ResolveAlgorithm(capabilityProbe);
        var signingKey = keyResolver(resolution.Algorithm)
            ?? throw new InvalidOperationException(
                $"Key resolver returned null for provenance algorithm '{resolution.Algorithm.ToWireId()}'.");

        if (signingKey.Algorithm != resolution.Algorithm)
        {
            throw new InvalidOperationException(
                $"Key resolver returned algorithm '{signingKey.Algorithm.ToWireId()}', expected '{resolution.Algorithm.ToWireId()}'.");
        }

        return SignCore(record, context, signingKey, resolution.FallbackUsed);
    }

    private static SignedRecordProvenance SignCore(
        FieldRecord record,
        RecordProvenanceCaptureContext context,
        ProvenanceSigningKey signingKey,
        bool fallbackUsed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(record.RecordId);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.FormId);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.CapturingUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.DeviceId);

        var capturedAtUtc = (context.CapturedAtUtc ?? record.CreatedAtUtc).ToUniversalTime();
        var location = context.LocationOverride ?? record.Location;
        var auditTip = context.AuditChainTipHash ?? string.Empty;
        var fieldValuesSha256 = RecordProvenanceCanonicalizer.ComputeFieldValuesSha256(record);

        if (!RecordProvenanceCanonicalizer.TryExtractMediaDigests(
                record,
                context.MediaBytesByAttachmentId,
                out var mediaDigests,
                out var mediaError))
        {
            throw new ArgumentException(mediaError, nameof(context));
        }

        var payloadBytes = RecordProvenanceCanonicalizer.BuildPayloadBytes(
            new RecordProvenanceCanonicalizer.PayloadInput(
                record.RecordId,
                record.FormId,
                context.FormVersion,
                context.CapturingUserId,
                context.DeviceId,
                capturedAtUtc,
                location,
                auditTip,
                context.AuditSequence,
                fieldValuesSha256,
                mediaDigests));

        var manifest = new CaptureProvenance
        {
            ContentSha256 = ContentHash.Sha256Hex(payloadBytes),
            CapturedAtUtc = capturedAtUtc,
            CapturingUserId = context.CapturingUserId,
            DeviceId = context.DeviceId,
            Latitude = location?.Latitude,
            Longitude = location?.Longitude,
            AccuracyMeters = location?.AccuracyMeters,
        };

        var signedManifest = ProvenanceSigner.Sign(manifest, signingKey);
        return new SignedRecordProvenance
        {
            SchemaVersion = SignedRecordProvenance.CurrentSchemaVersion,
            RecordId = record.RecordId,
            FormId = record.FormId,
            FormVersion = context.FormVersion,
            AuditChainTipHash = auditTip,
            AuditSequence = context.AuditSequence,
            FieldValuesSha256 = fieldValuesSha256,
            MediaDigests = mediaDigests,
            SignedManifest = signedManifest,
            SignerPublicKeyBase64 = Convert.ToBase64String(signingKey.GetPublicKey()),
            FallbackUsed = fallbackUsed,
        };
    }
}
