// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Provenance;
using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Tests.Provenance;

public class RecordProvenanceTests
{
    private static readonly DateTimeOffset CapturedAt = new(2026, 12, 6, 14, 30, 0, TimeSpan.Zero);
    private static readonly byte[] PhotoBytes = Encoding.UTF8.GetBytes("...field-photo-jpeg-bytes...");
    private static readonly byte[] RepeatPhotoBytes = Encoding.UTF8.GetBytes("...repeat-defect-photo...");

    private sealed class FixedCapabilityProbe(params ProvenanceSignatureAlgorithm[] supported) : IProvenanceCapabilityProbe
    {
        private readonly HashSet<ProvenanceSignatureAlgorithm> _supported = [.. supported];

        public bool IsAlgorithmSupported(ProvenanceSignatureAlgorithm algorithm) => _supported.Contains(algorithm);
    }

    private static FieldRecord CreateSampleRecord()
    {
        var record = new FieldRecord
        {
            RecordId = "rec-pqc-001",
            FormId = "hydrant-inspection",
            CreatedAtUtc = CapturedAt,
            Location = new FieldGeoPoint(21.3069, -157.8583, 1.8),
        };

        record.Values["status"] = "serviceable";
        record.Values["psi"] = 62L;
        record.Values["flow_gpm"] = 1250.5;
        record.Values["valve_ok"] = true;
        record.Values["cost"] = 19.95m;
        record.Values["notes"] = null;
        record.Values["checked_at"] = CapturedAt;
        record.Values["checked_date"] = CapturedAt.UtcDateTime;
        record.Values["offset_point"] = new FieldGeoPoint(21.3070, -157.8584, 0.5);
        record.Values["asset_barcode"] = new FieldBarcodeValue
        {
            Value = "HYD-4421",
            Format = "QR_CODE",
            ScannedAtUtc = CapturedAt,
        };
        record.Values["parent_link"] = new FieldRecordLinkValue
        {
            FormId = "zone",
            SourceId = "zones",
            RecordId = "zone-7",
            Label = "District 7",
        };
        record.Values["site_address"] = new FieldAddressValue
        {
            Formatted = "100 King St",
            Locality = "Honolulu",
            Region = "HI",
            PostalCode = "96813",
            Country = "US",
        };
        record.Values["tags"] = new[] { "municipal", "priority" };
        using var jsonDoc = JsonDocument.Parse("{\"raw\":42}");
        record.Values["extra_json"] = jsonDoc.RootElement.Clone();

        record.Media.Add(new FieldMediaAttachment
        {
            AttachmentId = "att-photo-1",
            FieldId = "photo",
            MediaType = FieldMediaType.Photo,
            FileName = "hydrant.jpg",
            Sha256 = ContentHash.Sha256Hex(PhotoBytes),
            CapturedAtUtc = CapturedAt,
        });

        var repeatRow = new FieldRepeatInstance();
        repeatRow.Values["_repeatRowId"] = "row-1";
        repeatRow.Values["defect_code"] = "paint_chip";
        repeatRow.Values["severity"] = 2;
        repeatRow.Media.Add(new FieldMediaAttachment
        {
            AttachmentId = "att-repeat-1",
            FieldId = "defect_photo",
            MediaType = FieldMediaType.Photo,
            Sha256 = ContentHash.Sha256Hex(RepeatPhotoBytes),
            CapturedAtUtc = CapturedAt,
        });
        record.Repeats["defects"] = [repeatRow];

        return record;
    }

    private static RecordProvenanceCaptureContext CreateSampleContext(string auditTip = "") => new()
    {
        CapturingUserId = "inspector-42",
        DeviceId = "pixel-9-field-07",
        FormVersion = "2.3.0",
        CapturedAtUtc = CapturedAt,
        AuditChainTipHash = auditTip,
        MediaBytesByAttachmentId = new Dictionary<string, byte[]>
        {
            ["att-photo-1"] = PhotoBytes,
            ["att-repeat-1"] = RepeatPhotoBytes,
        },
    };

    // --- Hybrid PQC & pure ML-DSA-65 signing/verification ---------------------

    [Fact]
    public void Hybrid_composite_ed25519_mldsa65_signs_and_verifies_end_to_end()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateSampleRecord();
        var context = CreateSampleContext(auditTip: "abc123tip");

        var envelope = RecordProvenanceSigner.SignCapture(
            record,
            context,
            key,
            ProvenanceSigningPolicy.HybridPostQuantumRequired);

        Assert.Equal(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65, envelope.Algorithm);
        Assert.Equal("ed25519+ml-dsa-65", envelope.AlgorithmWireId);
        Assert.True(envelope.IsPostQuantum);
        Assert.True(envelope.IsHybrid);
        Assert.False(envelope.FallbackUsed);
        Assert.Equal("Ed25519 + ML-DSA-65", ProvenanceAlgorithmLabels.ToDisplayName(envelope.Algorithm));
        Assert.Equal(2, envelope.MediaDigests.Count);

        // JSON round-trip preserves algorithm wire ID and cryptographic validity.
        var json = envelope.ToJson();
        using (var parsed = JsonDocument.Parse(json))
        {
            Assert.Equal(
                "ed25519+ml-dsa-65",
                parsed.RootElement.GetProperty("signedManifest").GetProperty("algorithm").GetString());
        }

        var restored = SignedRecordProvenance.FromJson(json);

        var options = new RecordProvenanceVerificationOptions
        {
            TrustedSignerKeys = [key.GetPublicKey()],
            RequirePostQuantum = true,
            ExpectedFormVersion = "2.3.0",
            MediaBytesByAttachmentId = new Dictionary<string, byte[]>
            {
                ["att-photo-1"] = PhotoBytes,
                ["att-repeat-1"] = RepeatPhotoBytes,
            },
        };

        var result = RecordProvenanceVerifier.VerifyEnvelope(record, restored, options);
        Assert.True(result.IsValid);
        Assert.Equal(RecordProvenanceStatus.Valid, result.Status);
        Assert.Equal(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65, result.Algorithm);
        Assert.Equal("ed25519+ml-dsa-65", result.AlgorithmWireId);
        Assert.Equal("inspector-42", result.CapturingUserId);
        Assert.Equal("pixel-9-field-07", result.DeviceId);
        Assert.Equal(CapturedAt, result.CapturedAtUtc);
    }

    [Fact]
    public void Composite_verification_fails_when_either_ed25519_or_mldsa65_component_is_corrupted()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key);

        var rawSig = Convert.FromBase64String(envelope.SignedManifest.SignatureBase64);
        Assert.Equal(CompositeProvenanceSigning.SignatureSize, rawSig.Length);

        // Corrupt a single bit inside the Ed25519 half (byte 0..63).
        var edTampered = (byte[])rawSig.Clone();
        edTampered[10] ^= 0x01;
        var edEnvelope = envelope with
        {
            SignedManifest = envelope.SignedManifest with { SignatureBase64 = Convert.ToBase64String(edTampered) },
        };
        var edResult = RecordProvenanceVerifier.VerifyEnvelope(record, edEnvelope);
        Assert.False(edResult.IsValid);
        Assert.Equal(RecordProvenanceStatus.SignatureInvalid, edResult.Status);

        // Corrupt a single bit inside the ML-DSA-65 half (byte 64..3372).
        var mlTampered = (byte[])rawSig.Clone();
        mlTampered[Ed25519Signing.SignatureSize + 42] ^= 0x80;
        var mlEnvelope = envelope with
        {
            SignedManifest = envelope.SignedManifest with { SignatureBase64 = Convert.ToBase64String(mlTampered) },
        };
        var mlResult = RecordProvenanceVerifier.VerifyEnvelope(record, mlEnvelope);
        Assert.False(mlResult.IsValid);
        Assert.Equal(RecordProvenanceStatus.SignatureInvalid, mlResult.Status);
    }

    [Fact]
    public void Pure_mldsa65_signs_verifies_and_detects_signature_tampering()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.MlDsa65);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(
            record,
            CreateSampleContext(),
            key,
            ProvenanceSigningPolicy.PureMlDsa65Required);

        Assert.Equal(ProvenanceSignatureAlgorithm.MlDsa65, envelope.Algorithm);
        Assert.Equal("ml-dsa-65", envelope.AlgorithmWireId);
        Assert.True(envelope.IsPostQuantum);
        Assert.False(envelope.IsHybrid);
        Assert.Equal("ML-DSA-65", ProvenanceAlgorithmLabels.ToDisplayName(envelope.Algorithm));

        var ok = RecordProvenanceVerifier.VerifyEnvelope(
            record,
            envelope,
            new RecordProvenanceVerificationOptions
            {
                RequirePostQuantum = true,
                AllowedAlgorithms = [ProvenanceSignatureAlgorithm.MlDsa65],
                TrustedSignerKeys = [key.GetPublicKey()],
            });
        Assert.True(ok.IsValid);

        var sig = Convert.FromBase64String(envelope.SignedManifest.SignatureBase64);
        sig[^1] ^= 0xFF;
        var corrupted = envelope with
        {
            SignedManifest = envelope.SignedManifest with { SignatureBase64 = Convert.ToBase64String(sig) },
        };
        Assert.Equal(RecordProvenanceStatus.SignatureInvalid, RecordProvenanceVerifier.VerifyEnvelope(record, corrupted).Status);
    }

    // --- Capability detection, fallback, and fail-closed policy ---------------

    [Fact]
    public void Default_capability_probe_supports_all_sdk7_algorithms()
    {
        var supported = SdkProvenanceCapabilityProbe.Default.GetSupportedAlgorithms();

        Assert.Contains(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65, supported);
        Assert.Contains(ProvenanceSignatureAlgorithm.MlDsa65, supported);
        Assert.Contains(ProvenanceSignatureAlgorithm.Ed25519, supported);
        Assert.False(SdkProvenanceCapabilityProbe.Default.IsAlgorithmSupported((ProvenanceSignatureAlgorithm)99));
        Assert.Equal("None", ProvenanceAlgorithmLabels.ToDisplayName(null));
        Assert.Equal("Ed25519", ProvenanceAlgorithmLabels.ToDisplayName(ProvenanceSignatureAlgorithm.Ed25519));
    }

    [Fact]
    public void Policy_fails_closed_when_post_quantum_is_required_but_runtime_lacks_mldsa()
    {
        var classicalOnlyProbe = new FixedCapabilityProbe(ProvenanceSignatureAlgorithm.Ed25519);
        var record = CreateSampleRecord();

        var hybridEx = Assert.Throws<ProvenanceAlgorithmUnavailableException>(() =>
            RecordProvenanceSigner.SignCapture(
                record,
                CreateSampleContext(),
                SdkProvenanceCapabilityProbe.GenerateSigningKey,
                ProvenanceSigningPolicy.HybridPostQuantumRequired,
                classicalOnlyProbe));
        Assert.Equal(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65, hybridEx.RequestedAlgorithm);

        var pureEx = Assert.Throws<ProvenanceAlgorithmUnavailableException>(() =>
            RecordProvenanceSigner.SignCapture(
                record,
                CreateSampleContext(),
                SdkProvenanceCapabilityProbe.GenerateSigningKey,
                ProvenanceSigningPolicy.PureMlDsa65Required,
                classicalOnlyProbe));
        Assert.Equal(ProvenanceSignatureAlgorithm.MlDsa65, pureEx.RequestedAlgorithm);

        // Passing an Ed25519 key explicitly under a PQC-required policy also fails closed.
        var edKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.Ed25519);
        Assert.Throws<ProvenanceAlgorithmUnavailableException>(() =>
            RecordProvenanceSigner.SignCapture(
                record,
                CreateSampleContext(),
                edKey,
                ProvenanceSigningPolicy.HybridPostQuantumRequired));
    }

    [Fact]
    public void Policy_with_classical_fallback_falls_back_explicitly_and_is_rejected_by_pqc_verifier()
    {
        var classicalOnlyProbe = new FixedCapabilityProbe(ProvenanceSignatureAlgorithm.Ed25519);
        var record = CreateSampleRecord();

        var envelope = RecordProvenanceSigner.SignCapture(
            record,
            CreateSampleContext(),
            SdkProvenanceCapabilityProbe.GenerateSigningKey,
            ProvenanceSigningPolicy.HybridWithClassicalFallback,
            classicalOnlyProbe);

        Assert.Equal(ProvenanceSignatureAlgorithm.Ed25519, envelope.Algorithm);
        Assert.True(envelope.FallbackUsed);
        Assert.False(envelope.IsPostQuantum);

        // Classical verifier accepts it...
        var classicalResult = RecordProvenanceVerifier.VerifyEnvelope(record, envelope);
        Assert.True(classicalResult.IsValid);

        // ...but a verifier requiring post-quantum fails closed with AlgorithmNotAllowed.
        var pqcResult = RecordProvenanceVerifier.VerifyEnvelope(
            record,
            envelope,
            new RecordProvenanceVerificationOptions { RequirePostQuantum = true });
        Assert.False(pqcResult.IsValid);
        Assert.Equal(RecordProvenanceStatus.AlgorithmNotAllowed, pqcResult.Status);
    }

    [Fact]
    public void Policy_validation_rejects_inconsistent_or_unavailable_configurations()
    {
        var noAlgProbe = new FixedCapabilityProbe();
        Assert.Throws<ProvenanceAlgorithmUnavailableException>(() =>
            ProvenanceSigningPolicy.HybridWithClassicalFallback.ResolveAlgorithm(noAlgProbe));

        var inconsistent = new ProvenanceSigningPolicy
        {
            PreferredAlgorithm = ProvenanceSignatureAlgorithm.Ed25519,
            RequirePostQuantum = true,
        };
        Assert.Throws<ProvenanceAlgorithmUnavailableException>(() => inconsistent.ResolveAlgorithm());

        var unknown = new ProvenanceSigningPolicy
        {
            PreferredAlgorithm = (ProvenanceSignatureAlgorithm)42,
        };
        Assert.Throws<ProvenanceAlgorithmUnavailableException>(() => unknown.ResolveAlgorithm());

        var mlKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.MlDsa65);
        Assert.Throws<ProvenanceAlgorithmUnavailableException>(() =>
            RecordProvenanceSigner.SignCapture(CreateSampleRecord(), CreateSampleContext(), mlKey, capabilityProbe: noAlgProbe));

        Assert.Throws<InvalidOperationException>(() =>
            RecordProvenanceSigner.SignCapture(
                CreateSampleRecord(),
                CreateSampleContext(),
                _ => null!,
                ProvenanceSigningPolicy.ClassicalEd25519));

        Assert.Throws<InvalidOperationException>(() =>
            RecordProvenanceSigner.SignCapture(
                CreateSampleRecord(),
                CreateSampleContext(),
                _ => mlKey,
                ProvenanceSigningPolicy.ClassicalEd25519));
    }

    // --- Payload, GPS, timestamp, media-digest, and trust tampering -----------

    [Fact]
    public void Post_capture_mutation_to_field_value_or_repeat_row_fails_verification()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key);

        // Mutate a top-level field value.
        record.Values["psi"] = 99L;
        var fieldResult = RecordProvenanceVerifier.VerifyEnvelope(record, envelope);
        Assert.Equal(RecordProvenanceStatus.PayloadMismatch, fieldResult.Status);

        // Restore top-level field, then mutate a repeat-row value.
        record.Values["psi"] = 62L;
        Assert.True(RecordProvenanceVerifier.VerifyEnvelope(record, envelope).IsValid);

        record.Repeats["defects"][0].Values["severity"] = 5;
        var repeatResult = RecordProvenanceVerifier.VerifyEnvelope(record, envelope);
        Assert.Equal(RecordProvenanceStatus.PayloadMismatch, repeatResult.Status);
    }

    [Fact]
    public void Post_capture_mutation_to_gps_coordinates_or_accuracy_fails_verification()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key);

        // Relocate record GPS after signing.
        record.Location = new FieldGeoPoint(21.4000, -157.8583, 1.8);
        var relocated = RecordProvenanceVerifier.VerifyEnvelope(record, envelope);
        Assert.Equal(RecordProvenanceStatus.LocationMismatch, relocated.Status);

        // Change GPS accuracy after signing.
        record.Location = new FieldGeoPoint(21.3069, -157.8583, 25.0);
        var accuracyChanged = RecordProvenanceVerifier.VerifyEnvelope(record, envelope);
        Assert.Equal(RecordProvenanceStatus.LocationMismatch, accuracyChanged.Status);

        // Mutate GPS inside the signed manifest itself -> SignatureInvalid.
        record.Location = new FieldGeoPoint(21.3069, -157.8583, 1.8);
        var forgedManifest = envelope with
        {
            SignedManifest = envelope.SignedManifest with
            {
                Manifest = envelope.SignedManifest.Manifest with { Latitude = 0.0 },
            },
        };
        Assert.Equal(RecordProvenanceStatus.SignatureInvalid, RecordProvenanceVerifier.VerifyEnvelope(record, forgedManifest).Status);
    }

    [Fact]
    public void Post_capture_mutation_to_timestamp_actor_or_form_version_fails_verification()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key);

        var alteredTime = envelope with
        {
            SignedManifest = envelope.SignedManifest with
            {
                Manifest = envelope.SignedManifest.Manifest with { CapturedAtUtc = CapturedAt.AddMinutes(5) },
            },
        };
        Assert.Equal(RecordProvenanceStatus.SignatureInvalid, RecordProvenanceVerifier.VerifyEnvelope(record, alteredTime).Status);

        var alteredActor = envelope with
        {
            SignedManifest = envelope.SignedManifest with
            {
                Manifest = envelope.SignedManifest.Manifest with { CapturingUserId = "impostor" },
            },
        };
        Assert.Equal(RecordProvenanceStatus.SignatureInvalid, RecordProvenanceVerifier.VerifyEnvelope(record, alteredActor).Status);

        var wrongFormVersion = RecordProvenanceVerifier.VerifyEnvelope(
            record,
            envelope,
            new RecordProvenanceVerificationOptions { ExpectedFormVersion = "9.9.9" });
        Assert.Equal(RecordProvenanceStatus.PayloadMismatch, wrongFormVersion.Status);
    }

    [Fact]
    public void Post_capture_mutation_to_media_hash_or_raw_bytes_fails_verification()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key);

        // Supply tampered photo bytes against intact record metadata.
        var tamperedBytesResult = RecordProvenanceVerifier.VerifyEnvelope(
            record,
            envelope,
            new RecordProvenanceVerificationOptions
            {
                MediaBytesByAttachmentId = new Dictionary<string, byte[]>
                {
                    ["att-photo-1"] = Encoding.UTF8.GetBytes("...swapped-photo..."),
                },
            });
        Assert.Equal(RecordProvenanceStatus.MediaDigestMismatch, tamperedBytesResult.Status);

        // Supply an unexpected extra attachment ID in raw bytes.
        var extraAttachmentResult = RecordProvenanceVerifier.VerifyEnvelope(
            record,
            envelope,
            new RecordProvenanceVerificationOptions
            {
                MediaBytesByAttachmentId = new Dictionary<string, byte[]>
                {
                    ["att-unknown"] = PhotoBytes,
                },
            });
        Assert.Equal(RecordProvenanceStatus.MediaDigestMismatch, extraAttachmentResult.Status);

        // Mutate the attachment SHA-256 on FieldRecord.Media.
        record.Media[0] = record.Media[0] with { Sha256 = new string('f', 64) };
        var mutatedHashResult = RecordProvenanceVerifier.VerifyEnvelope(record, envelope);
        Assert.Equal(RecordProvenanceStatus.MediaDigestMismatch, mutatedHashResult.Status);

        // Signing with conflicting declared hash vs raw bytes fails closed.
        Assert.Throws<ArgumentException>(() =>
            RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key));
    }

    [Fact]
    public void Trust_anchoring_unsigned_and_malformed_envelopes_are_handled_deterministically()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var otherKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key);

        // Unsigned.
        Assert.Equal(RecordProvenanceStatus.Unsigned, RecordProvenanceVerifier.VerifyEnvelope(record, null).Status);

        // Untrusted signer.
        var untrusted = RecordProvenanceVerifier.VerifyEnvelope(
            record,
            envelope,
            new RecordProvenanceVerificationOptions { TrustedSignerKeys = [otherKey.GetPublicKey()] });
        Assert.Equal(RecordProvenanceStatus.UntrustedSigner, untrusted.Status);

        // Empty trusted allowlist fails closed via ArgumentException.
        Assert.Throws<ArgumentException>(() =>
            RecordProvenanceVerifier.VerifyEnvelope(
                record,
                envelope,
                new RecordProvenanceVerificationOptions { TrustedSignerKeys = [] }));

        // Malformed schema version, public key, and JSON.
        Assert.Equal(RecordProvenanceStatus.Malformed,
            RecordProvenanceVerifier.VerifyEnvelope(record, envelope with { SchemaVersion = "HFRPV999" }).Status);
        Assert.Equal(RecordProvenanceStatus.Malformed,
            RecordProvenanceVerifier.VerifyEnvelope(record, envelope with { SignerPublicKeyBase64 = "not-base64!!" }).Status);
        Assert.Equal(RecordProvenanceStatus.Malformed,
            RecordProvenanceVerifier.VerifyEnvelope(record, envelope with { SignerPublicKeyBase64 = Convert.ToBase64String(new byte[4]) }).Status);
        Assert.Equal(RecordProvenanceStatus.Malformed,
            RecordProvenanceVerifier.VerifyEnvelope(record, envelope with { SignedManifest = envelope.SignedManifest with { SignatureBase64 = "bad!!" } }).Status);

        Assert.False(SignedRecordProvenance.TryFromJson("   ", out _));
        Assert.False(SignedRecordProvenance.TryFromJson("{not json", out _));
        Assert.Throws<FormatException>(() => SignedRecordProvenance.FromJson("{not json"));
    }

    // --- Hash-chained AuditLog + AuditTrail + SqliteAuditStore ----------------

    [Fact]
    public void AuditLog_anchors_pqc_provenance_and_detects_manifest_tampering()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var log = new AuditLog();
        log.Append(new AuditEvent(CapturedAt.AddMinutes(-2), "inspector-42", AuditAction.SignIn));

        var record = CreateSampleRecord();
        var anchored = log.AppendWithProvenance(
            record,
            CreateSampleContext(),
            key,
            AuditAction.RecordCreated,
            policy: ProvenanceSigningPolicy.HybridPostQuantumRequired);

        log.Append(new AuditEvent(CapturedAt.AddMinutes(5), "inspector-42", AuditAction.SyncPush, record.RecordId, "count=1"));

        Assert.True(log.Verify());
        Assert.Equal(1, anchored.AuditEntry.Sequence);
        Assert.Equal(log.Entries[0].Hash, anchored.Provenance.AuditChainTipHash);
        Assert.Equal(1, anchored.Provenance.AuditSequence);

        var verified = RecordProvenanceVerifier.VerifyWithAuditLog(
            record,
            log,
            new RecordProvenanceVerificationOptions
            {
                TrustedSignerKeys = [key.GetPublicKey()],
                RequirePostQuantum = true,
            },
            anchored.Provenance);
        Assert.True(verified.IsValid);
        Assert.Equal(1, verified.AuditSequence);

        // Tamper with the stored provenance JSON in place -> breaks AuditLog hash chain!
        var backing = (List<AuditEntry>)typeof(AuditLog)
            .GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(log)!;
        backing[1] = backing[1] with { ProvenanceManifestJson = backing[1].ProvenanceManifestJson + " " };

        Assert.False(log.Verify());
        var broken = RecordProvenanceVerifier.VerifyWithAuditLog(record, log);
        Assert.Equal(RecordProvenanceStatus.AuditChainBroken, broken.Status);
        Assert.Equal(1, broken.AuditChainBreakIndex);
    }

    [Fact]
    public void AuditLog_keyResolver_overload_and_anchor_mismatch_paths_work()
    {
        var log = new AuditLog();
        var record = CreateSampleRecord();
        var anchored = log.AppendWithProvenance(
            record,
            CreateSampleContext(),
            SdkProvenanceCapabilityProbe.GenerateSigningKey,
            AuditAction.ProvenanceAttested,
            policy: ProvenanceSigningPolicy.PureMlDsa65Required);

        Assert.Equal(AuditAction.ProvenanceAttested, anchored.AuditEntry.Event.Action);
        Assert.True(RecordProvenanceVerifier.VerifyWithAuditLog(record, log).IsValid);

        // Different record ID with no provenance entry reports Unsigned (or AuditAnchorMismatch if expected).
        var otherRecord = new FieldRecord { RecordId = "rec-other", FormId = "hydrant-inspection" };
        Assert.Equal(RecordProvenanceStatus.Unsigned, RecordProvenanceVerifier.VerifyWithAuditLog(otherRecord, log).Status);
        Assert.Equal(RecordProvenanceStatus.AuditAnchorMismatch,
            RecordProvenanceVerifier.VerifyWithAuditLog(otherRecord, log, expectedEnvelope: anchored.Provenance).Status);

        // Passing an expectedEnvelope that doesn't match the anchored manifest -> AuditAnchorMismatch.
        var differentKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.MlDsa65);
        var differentEnvelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), differentKey);
        Assert.Equal(RecordProvenanceStatus.AuditAnchorMismatch,
            RecordProvenanceVerifier.VerifyWithAuditLog(record, log, expectedEnvelope: differentEnvelope).Status);

        // An audit entry whose provenance JSON is malformed (yet hash-chained legitimately) -> Malformed.
        var malformedLog = new AuditLog();
        malformedLog.Append(new AuditEvent(CapturedAt, "u1", AuditAction.RecordCreated, "rec-bad"), "{invalid-json");
        var badRec = new FieldRecord { RecordId = "rec-bad", FormId = "f1" };
        Assert.Equal(RecordProvenanceStatus.Malformed, RecordProvenanceVerifier.VerifyWithAuditLog(badRec, malformedLog).Status);

        // An audit entry whose embedded provenance envelope claims the wrong tip hash -> AuditAnchorMismatch.
        var wrongTipLog = new AuditLog();
        wrongTipLog.Append(new AuditEvent(CapturedAt, "u1", AuditAction.SignIn));
        var wrongTipEnvelope = RecordProvenanceSigner.SignCapture(
            record,
            CreateSampleContext(auditTip: "wrong-tip-hash"),
            differentKey);
        wrongTipLog.Append(new AuditEvent(CapturedAt, "u1", AuditAction.RecordCreated, record.RecordId), wrongTipEnvelope.ToJson());
        Assert.Equal(RecordProvenanceStatus.AuditAnchorMismatch,
            RecordProvenanceVerifier.VerifyWithAuditLog(record, wrongTipLog).Status);
    }

    [Fact]
    public async Task SqliteAuditStore_persists_pqc_provenance_exports_jsonl_and_detects_disk_tampering()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"audit-pqc-{Guid.NewGuid():N}.db");
        try
        {
            var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
            var trail = new AuditTrail(new SqliteAuditStore(dbPath));
            var sink = (IAuditSink)trail;
            await sink.SignInAsync("inspector-42");

            var record = CreateSampleRecord();
            var anchored = await trail.RecordAnchoredProvenanceAsync(
                record,
                CreateSampleContext(),
                key,
                AuditAction.RecordCreated,
                details: "capture token=should-be-scrubbed",
                policy: ProvenanceSigningPolicy.HybridPostQuantumRequired);

            await sink.SyncPushedAsync("inspector-42", 1);

            // Reopen from disk to prove full persistence across restart.
            var reopened = new AuditTrail(new SqliteAuditStore(dbPath));
            Assert.True(await reopened.VerifyAsync());

            var forRecord = await reopened.QueryAsync(new AuditQuery { RecordId = record.RecordId });
            var persistedEntry = Assert.Single(forRecord);
            Assert.Equal(anchored.AuditEntry.Sequence, persistedEntry.Sequence);
            Assert.NotNull(persistedEntry.ProvenanceManifestJson);
            Assert.DoesNotContain("should-be-scrubbed", persistedEntry.Event.Details);

            var verified = await RecordProvenanceVerifier.VerifyWithAuditTrailAsync(
                record,
                reopened,
                new RecordProvenanceVerificationOptions
                {
                    TrustedSignerKeys = [key.GetPublicKey()],
                    RequirePostQuantum = true,
                });
            Assert.True(verified.IsValid);
            Assert.Equal(1L, verified.AuditSequence);

            // JSONL export includes provenance only on entries that carry one.
            var jsonl = await reopened.ExportJsonlAsync();
            var lines = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, lines.Length);
            Assert.DoesNotContain("\"provenance\":", lines[0]);
            Assert.Contains("\"provenance\":", lines[1]);
            Assert.DoesNotContain("\"provenance\":", lines[2]);

            // Simulate direct SQLite tampering of provenance_manifest_json on disk.
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE collect_audit SET provenance_manifest_json = '{}' WHERE sequence = 1;";
                await cmd.ExecuteNonQueryAsync();
            }

            Assert.False(await reopened.VerifyAsync());
            var tampered = await RecordProvenanceVerifier.VerifyWithAuditTrailAsync(record, reopened);
            Assert.Equal(RecordProvenanceStatus.AuditChainBroken, tampered.Status);
            Assert.Equal(1, tampered.AuditChainBreakIndex);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task SqliteAuditStore_upgrades_legacy_schema_without_breaking_existing_audit_hashes()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"audit-legacy-{Guid.NewGuid():N}.db");
        try
        {
            // Seed a legacy 8-column collect_audit table with no provenance_manifest_json column.
            var legacyEvent = new AuditEvent(CapturedAt.AddMinutes(-10), "legacy-user", AuditAction.SignIn, null, "legacy-login");
            var legacyHash = AuditTrail.ComputeHash(0, legacyEvent, string.Empty);

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE collect_audit (
                        sequence INTEGER PRIMARY KEY,
                        timestamp_utc TEXT NOT NULL,
                        user_id TEXT NOT NULL,
                        action INTEGER NOT NULL,
                        record_id TEXT NULL,
                        details TEXT NULL,
                        previous_hash TEXT NOT NULL,
                        hash TEXT NOT NULL
                    );
                    INSERT INTO collect_audit
                        (sequence, timestamp_utc, user_id, action, record_id, details, previous_hash, hash)
                    VALUES
                        (0, $ts, 'legacy-user', $action, NULL, 'legacy-login', '', $hash);
                    """;
                cmd.Parameters.AddWithValue("$ts", legacyEvent.TimestampUtc.UtcDateTime.ToString("O"));
                cmd.Parameters.AddWithValue("$action", (int)legacyEvent.Action);
                cmd.Parameters.AddWithValue("$hash", legacyHash);
                await cmd.ExecuteNonQueryAsync();
            }

            // Open with the upgraded SqliteAuditStore: schema migrates, legacy row verifies cleanly.
            var trail = new AuditTrail(new SqliteAuditStore(dbPath));
            var legacyEntries = await trail.QueryAsync();
            var legacyRow = Assert.Single(legacyEntries);
            Assert.Null(legacyRow.ProvenanceManifestJson);
            Assert.True(await trail.VerifyAsync());

            // Append a new hybrid PQC provenance-anchored capture chaining onto the legacy hash!
            var record = CreateSampleRecord();
            var anchored = await trail.RecordAnchoredProvenanceAsync(
                record,
                CreateSampleContext(),
                SdkProvenanceCapabilityProbe.GenerateSigningKey,
                AuditAction.RecordCreated,
                policy: ProvenanceSigningPolicy.HybridPostQuantumRequired);

            Assert.Equal(1L, anchored.AuditEntry.Sequence);
            Assert.Equal(legacyHash, anchored.AuditEntry.PreviousHash);
            Assert.Equal(legacyHash, anchored.Provenance.AuditChainTipHash);
            Assert.True(await trail.VerifyAsync());

            var verified = await RecordProvenanceVerifier.VerifyWithAuditTrailAsync(
                record,
                trail,
                new RecordProvenanceVerificationOptions { RequirePostQuantum = true });
            Assert.True(verified.IsValid);
            Assert.Equal(1L, verified.AuditSequence);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task AuditTrail_RecordWithProvenanceAsync_chains_and_filters_by_record_id()
    {
        var store = new InMemoryAuditStore();
        var trail = new AuditTrail(store);
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.Ed25519);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key);

        var entry = await trail.RecordWithProvenanceAsync(
            new AuditEvent(CapturedAt, "inspector-42", AuditAction.RecordCreated, record.RecordId),
            envelope.ToJson());

        Assert.Equal(0L, entry.Sequence);
        Assert.NotNull(entry.ProvenanceManifestJson);
        Assert.True(await trail.VerifyAsync());

        var filtered = await trail.QueryAsync(new AuditQuery { RecordId = record.RecordId });
        Assert.Single(filtered);
        var nonMatching = await trail.QueryAsync(new AuditQuery { RecordId = "other" });
        Assert.Empty(nonMatching);
    }

    // --- Security regression tests --------------------------------------------

    [Fact]
    public async Task Moving_provenance_manifest_into_details_column_breaks_audit_hash_chain()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"audit-strip-{Guid.NewGuid():N}.db");
        try
        {
            var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
            var trail = new AuditTrail(new SqliteAuditStore(dbPath));
            var record = CreateSampleRecord();

            await trail.RecordAnchoredProvenanceAsync(record, CreateSampleContext(), key, AuditAction.RecordCreated);
            Assert.True(await trail.VerifyAsync());

            // Simulate a provenance-stripping collision attack: move provenance_manifest_json into details
            // and clear provenance_manifest_json to NULL. Domain separation ("HFA2 <sha256> ...") MUST
            // cause hash verification to fail instead of matching a legacy details-only hash.
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE collect_audit
                    SET details = COALESCE(details, '') || char(10) || 'provenance=' || provenance_manifest_json,
                        provenance_manifest_json = NULL
                    WHERE sequence = 0;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            Assert.False(await trail.VerifyAsync());
            var result = await RecordProvenanceVerifier.VerifyWithAuditTrailAsync(record, trail);
            Assert.Equal(RecordProvenanceStatus.AuditChainBroken, result.Status);
            Assert.Equal(0, result.AuditChainBreakIndex);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public void Tampered_json_with_null_or_incomplete_mediaDigests_fails_closed_as_malformed()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateSampleRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), key);
        var validJson = envelope.ToJson();

        // Replace mediaDigests with [null], [{"attachmentId":null,"sha256":null}], and [{"attachmentId":"att-1","sha256":null}].
        var payloads = new[]
        {
            ReplaceJsonProperty(validJson, "mediaDigests", "[null]"),
            ReplaceJsonProperty(validJson, "mediaDigests", "[{\"attachmentId\":null,\"sha256\":null}]"),
            ReplaceJsonProperty(validJson, "mediaDigests", "[{\"attachmentId\":\"att-1\",\"sha256\":null}]"),
        };

        var options = new RecordProvenanceVerificationOptions
        {
            MediaBytesByAttachmentId = new Dictionary<string, byte[]> { ["att-photo-1"] = PhotoBytes },
        };

        foreach (var tamperedJson in payloads)
        {
            Assert.True(SignedRecordProvenance.TryFromJson(tamperedJson, out var parsed));
            var result = RecordProvenanceVerifier.VerifyEnvelope(record, parsed, options);
            Assert.False(result.IsValid);
            Assert.Equal(RecordProvenanceStatus.Malformed, result.Status);
        }
    }

    [Fact]
    public void ValidateSigningKey_enforces_exact_policy_algorithm_and_permits_explicit_fallback()
    {
        var record = CreateSampleRecord();
        var hybridKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var mlKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.MlDsa65);
        var edKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.Ed25519);

        // Pure ML-DSA-65 key rejected under HybridPostQuantumRequired.
        var mlUnderHybrid = Assert.Throws<ProvenanceAlgorithmUnavailableException>(() =>
            RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), mlKey, ProvenanceSigningPolicy.HybridPostQuantumRequired));
        Assert.Equal(ProvenanceSignatureAlgorithm.MlDsa65, mlUnderHybrid.RequestedAlgorithm);

        // Composite hybrid key rejected under PureMlDsa65Required.
        var hybridUnderPure = Assert.Throws<ProvenanceAlgorithmUnavailableException>(() =>
            RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), hybridKey, ProvenanceSigningPolicy.PureMlDsa65Required));
        Assert.Equal(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65, hybridUnderPure.RequestedAlgorithm);

        // Classical Ed25519 key rejected under HybridWithClassicalFallback when hybrid IS supported.
        Assert.Throws<ProvenanceAlgorithmUnavailableException>(() =>
            RecordProvenanceSigner.SignCapture(record, CreateSampleContext(), edKey, ProvenanceSigningPolicy.HybridWithClassicalFallback));

        // Classical Ed25519 key accepted under HybridWithClassicalFallback ONLY when ML-DSA is unavailable.
        var classicalOnlyProbe = new FixedCapabilityProbe(ProvenanceSignatureAlgorithm.Ed25519);
        var fallbackEnvelope = RecordProvenanceSigner.SignCapture(
            record,
            CreateSampleContext(),
            edKey,
            ProvenanceSigningPolicy.HybridWithClassicalFallback,
            classicalOnlyProbe);
        Assert.True(fallbackEnvelope.FallbackUsed);
        Assert.Equal(ProvenanceSignatureAlgorithm.Ed25519, fallbackEnvelope.Algorithm);
    }

    private static string ReplaceJsonProperty(string json, string propertyName, string rawReplacementJson)
    {
        using var doc = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    writer.WriteRawValue(rawReplacementJson);
                }
                else
                {
                    prop.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
