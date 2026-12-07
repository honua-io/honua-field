// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;
using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Provenance;

/// <summary>Outcome of verifying a record's signed capture provenance and audit-chain continuity.</summary>
public enum RecordProvenanceStatus
{
    /// <summary>Audit chain (when checked), signature, policy, signer trust, and payload/GPS/media bindings are valid.</summary>
    Valid,

    /// <summary>No provenance envelope was attached to the record or recorded in the audit log.</summary>
    Unsigned,

    /// <summary>The provenance envelope, manifest, public key, or signature is structurally malformed.</summary>
    Malformed,

    /// <summary>Hash-chain continuity across the <see cref="AuditLog"/> / <see cref="AuditTrail"/> is broken.</summary>
    AuditChainBroken,

    /// <summary>The provenance envelope is missing from the audit trail or its audit chain tip/sequence anchor does not match.</summary>
    AuditAnchorMismatch,

    /// <summary>The envelope's signature algorithm is disallowed by the verification policy.</summary>
    AlgorithmNotAllowed,

    /// <summary>The signer public key is not in the configured trusted signer allowlist.</summary>
    UntrustedSigner,

    /// <summary>Cryptographic signature verification failed (e.g. altered metadata or corrupted Ed25519/ML-DSA-65 signature).</summary>
    SignatureInvalid,

    /// <summary>The signature is valid, but record field values, repeat rows, form identity, or metadata were altered.</summary>
    PayloadMismatch,

    /// <summary>The signature is valid, but the record's GPS coordinates or accuracy were altered.</summary>
    LocationMismatch,

    /// <summary>The signature is valid, but media attachment digests or supplied attachment bytes were altered.</summary>
    MediaDigestMismatch,
}

/// <summary>Options controlling trust anchoring, algorithm policy, and optional media-byte verification.</summary>
public sealed record RecordProvenanceVerificationOptions
{
    /// <summary>
    /// Optional allowlist of trusted signer public keys. When non-null, verification fails closed
    /// with <see cref="RecordProvenanceStatus.UntrustedSigner"/> unless the envelope's signer key is listed.
    /// </summary>
    public IReadOnlyCollection<byte[]>? TrustedSignerKeys { get; init; }

    /// <summary>Optional allowlist of accepted signature algorithms, or null to permit all SDK algorithms.</summary>
    public IReadOnlyCollection<ProvenanceSignatureAlgorithm>? AllowedAlgorithms { get; init; }

    /// <summary>Whether verification requires a post-quantum or composite hybrid signature algorithm.</summary>
    public bool RequirePostQuantum { get; init; }

    /// <summary>Optional GPS override when verifying against an externally supplied location snapshot.</summary>
    public FieldGeoPoint? LocationOverride { get; init; }

    /// <summary>Optional raw media attachment bytes keyed by attachment ID to hash-verify against bound digests.</summary>
    public IReadOnlyDictionary<string, byte[]>? MediaBytesByAttachmentId { get; init; }

    /// <summary>Optional expected form version to cross-check against <see cref="SignedRecordProvenance.FormVersion"/>.</summary>
    public string? ExpectedFormVersion { get; init; }
}

/// <summary>Detailed result returned by <see cref="RecordProvenanceVerifier"/>.</summary>
public sealed record RecordProvenanceVerificationResult
{
    /// <summary>Verification status.</summary>
    public required RecordProvenanceStatus Status { get; init; }

    /// <summary>Whether verification succeeded with <see cref="RecordProvenanceStatus.Valid"/>.</summary>
    public bool IsValid => Status == RecordProvenanceStatus.Valid;

    /// <summary>Signature algorithm declared by the envelope, when available.</summary>
    public ProvenanceSignatureAlgorithm? Algorithm { get; init; }

    /// <summary>Canonical wire identifier for <see cref="Algorithm"/>, when available.</summary>
    public string? AlgorithmWireId { get; init; }

    /// <summary>Base64-encoded signer public key from the envelope, when available.</summary>
    public string? SignerPublicKeyBase64 { get; init; }

    /// <summary>Capture timestamp from the signed manifest, when available.</summary>
    public DateTimeOffset? CapturedAtUtc { get; init; }

    /// <summary>Capturing user ID from the signed manifest, when available.</summary>
    public string? CapturingUserId { get; init; }

    /// <summary>Capturing device ID from the signed manifest, when available.</summary>
    public string? DeviceId { get; init; }

    /// <summary>Anchored audit sequence number, when verified against an audit log.</summary>
    public long? AuditSequence { get; init; }

    /// <summary>Zero-based index of the first broken audit entry when <see cref="Status"/> is <see cref="RecordProvenanceStatus.AuditChainBroken"/>.</summary>
    public int? AuditChainBreakIndex { get; init; }

    /// <summary>Human-readable explanation of the verification outcome.</summary>
    public required string Reason { get; init; }
}

/// <summary>
/// Deterministic verifier validating (1) hash-chain continuity across <see cref="AuditLog"/> /
/// <see cref="AuditTrail"/>, (2) <c>Honua.Sdk 7.0.0</c> signature validity (including both Ed25519
/// and ML-DSA-65 components in composite mode), algorithm policy, and signer trust, and
/// (3) full record payload, GPS, timestamp, media-digest, and audit-anchor binding.
/// </summary>
public static class RecordProvenanceVerifier
{
    /// <summary>
    /// Verifies a standalone <see cref="SignedRecordProvenance"/> envelope against a <see cref="FieldRecord"/>.
    /// </summary>
    /// <param name="record">The record being verified.</param>
    /// <param name="envelope">The signed provenance envelope, or null when unsigned.</param>
    /// <param name="options">Optional trust, algorithm policy, and media-byte verification options.</param>
    /// <returns>The deterministic verification result.</returns>
    public static RecordProvenanceVerificationResult VerifyEnvelope(
        FieldRecord record,
        SignedRecordProvenance? envelope,
        RecordProvenanceVerificationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateOptions(options);

        if (envelope is null)
        {
            return new RecordProvenanceVerificationResult
            {
                Status = RecordProvenanceStatus.Unsigned,
                Reason = "Record has no signed capture provenance envelope.",
            };
        }

        if (!TryValidateStructureAndDecodeKey(envelope, out var publicKey, out var structureError))
        {
            return BuildResult(
                RecordProvenanceStatus.Malformed,
                envelope,
                structureError!);
        }

        var sdkOptions = new ProvenanceVerificationOptions
        {
            AllowedAlgorithms = options?.AllowedAlgorithms,
            RequirePostQuantum = options?.RequirePostQuantum ?? false,
        };

        var signatureVerification = ProvenanceVerifier.VerifySignature(
            envelope.SignedManifest,
            publicKey!,
            sdkOptions);

        if (!signatureVerification.IsValid)
        {
            return signatureVerification.Status switch
            {
                ProvenanceStatus.AlgorithmNotAllowed => BuildResult(
                    RecordProvenanceStatus.AlgorithmNotAllowed,
                    envelope,
                    $"Signature algorithm '{envelope.Algorithm.ToWireId()}' is not permitted by the verification policy."),
                ProvenanceStatus.SignatureInvalid => BuildResult(
                    RecordProvenanceStatus.SignatureInvalid,
                    envelope,
                    $"Cryptographic signature verification failed for algorithm '{envelope.Algorithm.ToWireId()}'."),
                _ => BuildResult(
                    RecordProvenanceStatus.Malformed,
                    envelope,
                    "Signed provenance manifest or signature encoding is malformed."),
            };
        }

        if (options?.TrustedSignerKeys is not null && !IsTrustedKey(options.TrustedSignerKeys, publicKey!))
        {
            return BuildResult(
                RecordProvenanceStatus.UntrustedSigner,
                envelope,
                "Signer public key is not in the trusted signer allowlist.");
        }

        var liveLocation = options?.LocationOverride ?? record.Location;
        var manifest = envelope.SignedManifest.Manifest;

        if (!RecordProvenanceCanonicalizer.TryExtractMediaDigests(
                record,
                options?.MediaBytesByAttachmentId,
                out var liveMediaDigests,
                out var mediaError))
        {
            return BuildResult(
                RecordProvenanceStatus.MediaDigestMismatch,
                envelope,
                mediaError ?? "Media attachment bytes do not match their declared SHA-256 digest.");
        }

        if (options?.MediaBytesByAttachmentId is not null
            && !VerifySuppliedMediaBytes(envelope.MediaDigests, options.MediaBytesByAttachmentId, out var bytesError))
        {
            return BuildResult(
                RecordProvenanceStatus.MediaDigestMismatch,
                envelope,
                bytesError!);
        }

        var liveFieldValuesSha256 = RecordProvenanceCanonicalizer.ComputeFieldValuesSha256(record);
        var livePayloadBytes = RecordProvenanceCanonicalizer.BuildPayloadBytes(
            new RecordProvenanceCanonicalizer.PayloadInput(
                record.RecordId,
                record.FormId,
                envelope.FormVersion,
                manifest.CapturingUserId,
                manifest.DeviceId,
                manifest.CapturedAtUtc,
                liveLocation,
                envelope.AuditChainTipHash,
                envelope.AuditSequence,
                liveFieldValuesSha256,
                liveMediaDigests));

        var verificationKey = new ProvenanceVerificationKey(publicKey!, sdkOptions);
        var fullCheck = ProvenanceVerifier.Verify(envelope.SignedManifest, livePayloadBytes, verificationKey);

        if (!fullCheck.IsValid)
        {
            return ClassifyBindingMismatch(record, envelope, liveLocation, liveMediaDigests);
        }

        if (!RecordProvenanceCanonicalizer.LocationsEqual(liveLocation, manifest))
        {
            return BuildResult(
                RecordProvenanceStatus.LocationMismatch,
                envelope,
                "Record GPS coordinates or accuracy do not match the signed capture manifest.");
        }

        if (!RecordProvenanceCanonicalizer.MediaDigestsEqual(liveMediaDigests, envelope.MediaDigests))
        {
            return BuildResult(
                RecordProvenanceStatus.MediaDigestMismatch,
                envelope,
                "Record media attachment digests do not match the signed provenance envelope.");
        }

        if (!string.Equals(record.RecordId, envelope.RecordId, StringComparison.Ordinal)
            || !string.Equals(record.FormId, envelope.FormId, StringComparison.Ordinal)
            || !string.Equals(liveFieldValuesSha256, envelope.FieldValuesSha256, StringComparison.OrdinalIgnoreCase))
        {
            return BuildResult(
                RecordProvenanceStatus.PayloadMismatch,
                envelope,
                "Record identity or field-value digest does not match the signed provenance envelope.");
        }

        if (options?.ExpectedFormVersion is not null
            && !string.Equals(options.ExpectedFormVersion, envelope.FormVersion, StringComparison.Ordinal))
        {
            return BuildResult(
                RecordProvenanceStatus.PayloadMismatch,
                envelope,
                $"Signed form version '{envelope.FormVersion}' does not match expected form version '{options.ExpectedFormVersion}'.");
        }

        return BuildResult(
            RecordProvenanceStatus.Valid,
            envelope,
            $"Verified ({ProvenanceAlgorithmLabels.ToDisplayName(envelope.Algorithm)}).");
    }

    /// <summary>
    /// Verifies hash-chain continuity across <paramref name="auditEntries"/>, locates and validates
    /// the provenance anchor for <paramref name="record"/>, and verifies the signed envelope.
    /// </summary>
    /// <param name="record">The record to verify.</param>
    /// <param name="auditEntries">Full ordered audit trail entries starting at sequence 0.</param>
    /// <param name="options">Optional trust, algorithm policy, and media-byte verification options.</param>
    /// <param name="expectedEnvelope">Optional envelope that must match the anchored audit entry.</param>
    /// <returns>The deterministic verification result.</returns>
    public static RecordProvenanceVerificationResult VerifyWithAuditLog(
        FieldRecord record,
        IReadOnlyList<AuditEntry> auditEntries,
        RecordProvenanceVerificationOptions? options = null,
        SignedRecordProvenance? expectedEnvelope = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(auditEntries);
        ValidateOptions(options);

        var chainBreak = FindAuditChainBreak(auditEntries);
        if (chainBreak.HasValue)
        {
            return new RecordProvenanceVerificationResult
            {
                Status = RecordProvenanceStatus.AuditChainBroken,
                AuditChainBreakIndex = chainBreak.Value,
                Reason = $"Audit log hash chain is broken at entry index {chainBreak.Value}.",
            };
        }

        var anchoredEntry = auditEntries
            .LastOrDefault(e =>
                string.Equals(e.Event.RecordId, record.RecordId, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(e.ProvenanceManifestJson));

        if (anchoredEntry is null)
        {
            if (expectedEnvelope is not null)
            {
                return BuildResult(
                    RecordProvenanceStatus.AuditAnchorMismatch,
                    expectedEnvelope,
                    $"No provenance-anchored audit entry found for record '{record.RecordId}'.");
            }

            return new RecordProvenanceVerificationResult
            {
                Status = RecordProvenanceStatus.Unsigned,
                Reason = $"No signed provenance manifest was recorded in the audit log for record '{record.RecordId}'.",
            };
        }

        if (!SignedRecordProvenance.TryFromJson(anchoredEntry.ProvenanceManifestJson, out var anchoredEnvelope)
            || anchoredEnvelope is null)
        {
            return new RecordProvenanceVerificationResult
            {
                Status = RecordProvenanceStatus.Malformed,
                AuditSequence = anchoredEntry.Sequence,
                Reason = $"Audit entry {anchoredEntry.Sequence} contains malformed provenance manifest JSON.",
            };
        }

        if (!string.Equals(anchoredEnvelope.AuditChainTipHash, anchoredEntry.PreviousHash, StringComparison.Ordinal)
            || (anchoredEnvelope.AuditSequence.HasValue && anchoredEnvelope.AuditSequence.Value != anchoredEntry.Sequence)
            || !string.Equals(anchoredEnvelope.RecordId, anchoredEntry.Event.RecordId, StringComparison.Ordinal))
        {
            return BuildResult(
                RecordProvenanceStatus.AuditAnchorMismatch,
                anchoredEnvelope,
                $"Provenance audit anchor does not match audit entry {anchoredEntry.Sequence}.",
                anchoredEntry.Sequence);
        }

        if (expectedEnvelope is not null
            && !string.Equals(anchoredEnvelope.ToJson(), expectedEnvelope.ToJson(), StringComparison.Ordinal))
        {
            return BuildResult(
                RecordProvenanceStatus.AuditAnchorMismatch,
                anchoredEnvelope,
                "Supplied provenance envelope does not match the manifest anchored in the audit log.",
                anchoredEntry.Sequence);
        }

        var envelopeResult = VerifyEnvelope(record, anchoredEnvelope, options);
        return envelopeResult with { AuditSequence = anchoredEntry.Sequence };
    }

    /// <summary>Verifies <paramref name="record"/> against an in-memory <see cref="AuditLog"/>.</summary>
    public static RecordProvenanceVerificationResult VerifyWithAuditLog(
        FieldRecord record,
        AuditLog auditLog,
        RecordProvenanceVerificationOptions? options = null,
        SignedRecordProvenance? expectedEnvelope = null)
    {
        ArgumentNullException.ThrowIfNull(auditLog);
        return VerifyWithAuditLog(record, auditLog.Entries, options, expectedEnvelope);
    }

    /// <summary>Verifies <paramref name="record"/> against a durable <see cref="AuditTrail"/>.</summary>
    public static async Task<RecordProvenanceVerificationResult> VerifyWithAuditTrailAsync(
        FieldRecord record,
        AuditTrail auditTrail,
        RecordProvenanceVerificationOptions? options = null,
        SignedRecordProvenance? expectedEnvelope = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(auditTrail);
        var entries = await auditTrail.QueryAsync(null, ct).ConfigureAwait(false);
        return VerifyWithAuditLog(record, entries, options, expectedEnvelope);
    }

    /// <summary>Returns the zero-based index of the first broken audit entry, or null when intact.</summary>
    internal static int? FindAuditChainBreak(IReadOnlyList<AuditEntry> entries)
    {
        var previousHash = string.Empty;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Sequence != i || !string.Equals(entry.PreviousHash, previousHash, StringComparison.Ordinal))
            {
                return i;
            }

            var expectedHash = AuditTrail.ComputeHash(
                entry.Sequence,
                entry.Event,
                entry.PreviousHash,
                entry.ProvenanceManifestJson);

            if (!string.Equals(expectedHash, entry.Hash, StringComparison.Ordinal))
            {
                return i;
            }

            previousHash = entry.Hash;
        }

        return null;
    }

    private static void ValidateOptions(RecordProvenanceVerificationOptions? options)
    {
        if (options?.TrustedSignerKeys is { Count: 0 })
        {
            throw new ArgumentException(
                "TrustedSignerKeys cannot be empty when specified.",
                nameof(options));
        }
    }

    private static bool TryValidateStructureAndDecodeKey(
        SignedRecordProvenance envelope,
        out byte[]? publicKey,
        out string? error)
    {
        publicKey = null;

        if (!string.Equals(envelope.SchemaVersion, SignedRecordProvenance.CurrentSchemaVersion, StringComparison.Ordinal))
        {
            error = $"Unsupported provenance envelope schema version '{envelope.SchemaVersion}'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(envelope.RecordId)
            || string.IsNullOrWhiteSpace(envelope.FormId)
            || envelope.AuditChainTipHash is null
            || string.IsNullOrWhiteSpace(envelope.FieldValuesSha256)
            || envelope.MediaDigests is null
            || envelope.SignedManifest?.Manifest is null
            || string.IsNullOrWhiteSpace(envelope.SignerPublicKeyBase64)
            || !Enum.IsDefined(envelope.SignedManifest.Algorithm))
        {
            error = "Signed provenance envelope is missing required fields or has an unknown algorithm.";
            return false;
        }

        foreach (var digest in envelope.MediaDigests)
        {
            if (digest is null || string.IsNullOrWhiteSpace(digest.AttachmentId) || digest.Sha256 is null)
            {
                error = "Signed provenance envelope contains a malformed media digest entry.";
                return false;
            }
        }

        try
        {
            publicKey = Convert.FromBase64String(envelope.SignerPublicKeyBase64);
        }
        catch (FormatException)
        {
            error = "Signer public key is not valid Base64.";
            return false;
        }

        var expectedKeySize = envelope.SignedManifest.Algorithm.GetPublicKeySize();
        if (publicKey.Length != expectedKeySize)
        {
            publicKey = null;
            error = $"Signer public key length must be {expectedKeySize} bytes for '{envelope.SignedManifest.Algorithm.ToWireId()}'.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsTrustedKey(IReadOnlyCollection<byte[]> trustedKeys, byte[] signerKey)
    {
        foreach (var trusted in trustedKeys)
        {
            if (trusted is not null && trusted.Length == signerKey.Length && trusted.AsSpan().SequenceEqual(signerKey))
            {
                return true;
            }
        }

        return false;
    }

    private static bool VerifySuppliedMediaBytes(
        IReadOnlyList<ProvenanceMediaDigest> expectedDigests,
        IReadOnlyDictionary<string, byte[]> suppliedBytes,
        out string? error)
    {
        var byId = new Dictionary<string, ProvenanceMediaDigest>(StringComparer.Ordinal);
        foreach (var digest in expectedDigests)
        {
            byId[digest.AttachmentId] = digest;
        }

        foreach (var pair in suppliedBytes)
        {
            if (pair.Value is null)
            {
                error = $"Supplied media bytes for attachment '{pair.Key}' are null.";
                return false;
            }

            if (!byId.TryGetValue(pair.Key, out var expected))
            {
                error = $"Supplied media attachment '{pair.Key}' is not bound in the signed provenance envelope.";
                return false;
            }

            if (!ContentHash.Matches(pair.Value, expected.Sha256))
            {
                error = $"Supplied media bytes for attachment '{pair.Key}' do not match the signed SHA-256 digest.";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static RecordProvenanceVerificationResult ClassifyBindingMismatch(
        FieldRecord record,
        SignedRecordProvenance envelope,
        FieldGeoPoint? liveLocation,
        IReadOnlyList<ProvenanceMediaDigest> liveMediaDigests)
    {
        if (!RecordProvenanceCanonicalizer.LocationsEqual(liveLocation, envelope.SignedManifest.Manifest))
        {
            return BuildResult(
                RecordProvenanceStatus.LocationMismatch,
                envelope,
                "Record GPS coordinates or accuracy differ from the signed capture provenance.");
        }

        if (!RecordProvenanceCanonicalizer.MediaDigestsEqual(liveMediaDigests, envelope.MediaDigests))
        {
            return BuildResult(
                RecordProvenanceStatus.MediaDigestMismatch,
                envelope,
                "Record media attachment digests differ from the signed capture provenance.");
        }

        return BuildResult(
            RecordProvenanceStatus.PayloadMismatch,
            envelope,
            $"Record '{record.RecordId}' payload, field values, or metadata differ from the signed capture provenance.");
    }

    private static RecordProvenanceVerificationResult BuildResult(
        RecordProvenanceStatus status,
        SignedRecordProvenance envelope,
        string reason,
        long? auditSequence = null)
    {
        var manifest = envelope.SignedManifest?.Manifest;
        var hasAlgorithm = envelope.SignedManifest is not null && Enum.IsDefined(envelope.SignedManifest.Algorithm);
        var algorithm = hasAlgorithm ? envelope.SignedManifest!.Algorithm : (ProvenanceSignatureAlgorithm?)null;

        return new RecordProvenanceVerificationResult
        {
            Status = status,
            Algorithm = algorithm,
            AlgorithmWireId = algorithm?.ToWireId(),
            SignerPublicKeyBase64 = envelope.SignerPublicKeyBase64,
            CapturedAtUtc = manifest?.CapturedAtUtc,
            CapturingUserId = manifest?.CapturingUserId,
            DeviceId = manifest?.DeviceId,
            AuditSequence = auditSequence ?? envelope.AuditSequence,
            Reason = reason,
        };
    }
}
