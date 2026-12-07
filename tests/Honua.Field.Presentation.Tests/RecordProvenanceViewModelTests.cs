// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Provenance;
using Honua.Field.Presentation.Provenance;
using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Tests;

public sealed class RecordProvenanceViewModelTests
{
    private static readonly DateTimeOffset CapturedAt = new(2026, 12, 6, 15, 0, 0, TimeSpan.Zero);
    private static readonly byte[] PhotoBytes = Encoding.UTF8.GetBytes("...inspection-photo...");

    private static FieldRecord CreateRecord()
    {
        var record = new FieldRecord
        {
            RecordId = "rec-ui-1",
            FormId = "bridge-inspection",
            CreatedAtUtc = CapturedAt,
            Location = new FieldGeoPoint(47.6062, -122.3321, 2.5),
        };
        record.Values["deck_rating"] = "good";
        record.Media.Add(new FieldMediaAttachment
        {
            AttachmentId = "att-1",
            FieldId = "photo",
            MediaType = FieldMediaType.Photo,
            Sha256 = ContentHash.Sha256Hex(PhotoBytes),
            CapturedAtUtc = CapturedAt,
        });
        return record;
    }

    private static RecordProvenanceCaptureContext CreateContext() => new()
    {
        CapturingUserId = "inspector-kai",
        DeviceId = "ipad-field-3",
        FormVersion = "1.4",
        CapturedAtUtc = CapturedAt,
    };

    [Fact]
    public void Default_state_is_unsigned_with_disabled_verify_command()
    {
        var vm = new RecordProvenanceViewModel();

        Assert.Equal(RecordProvenanceStatus.Unsigned, vm.Status);
        Assert.Equal(ProvenanceVerificationBadge.Unsigned, vm.Badge);
        Assert.True(vm.IsUnsigned);
        Assert.False(vm.IsVerified);
        Assert.False(vm.IsTampered);
        Assert.False(vm.IsPostQuantum);
        Assert.False(vm.IsHybridPostQuantum);
        Assert.Equal("None", vm.AlgorithmDisplayName);
        Assert.Equal("Unsigned", vm.StatusLabel);
        Assert.False(vm.VerifyCommand.CanExecute(null));
    }

    [Fact]
    public void VerifyEnvelope_surfaces_verified_hybrid_pqc_pure_mldsa65_and_classical_labels()
    {
        var vm = new RecordProvenanceViewModel();
        var changed = new List<string>();
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
            {
                changed.Add(args.PropertyName);
            }
        };

        var record = CreateRecord();

        // 1. Hybrid composite Ed25519 + ML-DSA-65
        var hybridKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var hybridEnvelope = RecordProvenanceSigner.SignCapture(record, CreateContext(), hybridKey);
        vm.VerifyEnvelope(record, hybridEnvelope, new RecordProvenanceVerificationOptions
        {
            TrustedSignerKeys = [hybridKey.GetPublicKey()],
            RequirePostQuantum = true,
        });

        Assert.True(vm.IsVerified);
        Assert.False(vm.IsTampered);
        Assert.False(vm.IsUnsigned);
        Assert.True(vm.IsPostQuantum);
        Assert.True(vm.IsHybridPostQuantum);
        Assert.Equal(ProvenanceVerificationBadge.Verified, vm.Badge);
        Assert.Equal("Ed25519 + ML-DSA-65", vm.AlgorithmDisplayName);
        Assert.Equal("Verified (Ed25519 + ML-DSA-65)", vm.StatusLabel);
        Assert.Equal("inspector-kai", vm.CapturingUserId);
        Assert.Equal("ipad-field-3", vm.DeviceId);
        Assert.Equal(CapturedAt, vm.CapturedAtUtc);
        Assert.Contains("inspector-kai", vm.DetailSummary);
        Assert.Contains("ipad-field-3", vm.DetailSummary);
        Assert.Contains(nameof(RecordProvenanceViewModel.StatusLabel), changed);
        Assert.Contains(nameof(RecordProvenanceViewModel.Badge), changed);

        // 2. Pure ML-DSA-65
        var mlKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.MlDsa65);
        var mlEnvelope = RecordProvenanceSigner.SignCapture(record, CreateContext(), mlKey);
        vm.VerifyEnvelope(record, mlEnvelope);
        Assert.True(vm.IsVerified);
        Assert.True(vm.IsPostQuantum);
        Assert.False(vm.IsHybridPostQuantum);
        Assert.Equal("ML-DSA-65", vm.AlgorithmDisplayName);
        Assert.Equal("Verified (ML-DSA-65)", vm.StatusLabel);

        // 3. Classical Ed25519
        var edKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.Ed25519);
        var edEnvelope = RecordProvenanceSigner.SignCapture(record, CreateContext(), edKey);
        vm.VerifyEnvelope(record, edEnvelope);
        Assert.True(vm.IsVerified);
        Assert.False(vm.IsPostQuantum);
        Assert.False(vm.IsHybridPostQuantum);
        Assert.Equal("Ed25519", vm.AlgorithmDisplayName);
        Assert.Equal("Verified (Ed25519)", vm.StatusLabel);
    }

    [Fact]
    public void Policy_violation_untrusted_signer_and_tampered_states_render_distinct_labels()
    {
        var vm = new RecordProvenanceViewModel();
        var record = CreateRecord();

        // Policy violation (classical key under PQC-required verification)
        var edKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.Ed25519);
        var edEnvelope = RecordProvenanceSigner.SignCapture(record, CreateContext(), edKey);
        vm.VerifyEnvelope(record, edEnvelope, new RecordProvenanceVerificationOptions { RequirePostQuantum = true });
        Assert.Equal(ProvenanceVerificationBadge.PolicyViolation, vm.Badge);
        Assert.Equal("Algorithm disallowed (Ed25519)", vm.StatusLabel);
        Assert.False(vm.IsVerified);
        Assert.False(vm.IsTampered);

        // Untrusted signer
        var hybridKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var otherKey = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var hybridEnvelope = RecordProvenanceSigner.SignCapture(record, CreateContext(), hybridKey);
        vm.VerifyEnvelope(record, hybridEnvelope, new RecordProvenanceVerificationOptions
        {
            TrustedSignerKeys = [otherKey.GetPublicKey()],
        });
        Assert.Equal(ProvenanceVerificationBadge.Untrusted, vm.Badge);
        Assert.Equal("Untrusted signer (Ed25519 + ML-DSA-65)", vm.StatusLabel);

        // Tampered GPS
        record.Location = new FieldGeoPoint(0.0, 0.0, 1.0);
        vm.VerifyEnvelope(record, hybridEnvelope);
        Assert.Equal(ProvenanceVerificationBadge.Tampered, vm.Badge);
        Assert.True(vm.IsTampered);
        Assert.Equal("Tampered — GPS coordinates modified", vm.StatusLabel);

        // Tampered field value
        record.Location = new FieldGeoPoint(47.6062, -122.3321, 2.5);
        record.Values["deck_rating"] = "failed";
        vm.VerifyEnvelope(record, hybridEnvelope);
        Assert.True(vm.IsTampered);
        Assert.Equal("Tampered — record values modified", vm.StatusLabel);

        // Tampered media digest
        record.Values["deck_rating"] = "good";
        record.Media[0] = record.Media[0] with { Sha256 = new string('0', 64) };
        vm.VerifyEnvelope(record, hybridEnvelope);
        Assert.True(vm.IsTampered);
        Assert.Equal("Tampered — media attachment modified", vm.StatusLabel);

        // All remaining status label mappings
        Assert.Equal("Tampered — signature invalid", RecordProvenanceViewModel.FormatStatusLabel(RecordProvenanceStatus.SignatureInvalid));
        Assert.Equal("Tampered — audit log chain broken", RecordProvenanceViewModel.FormatStatusLabel(RecordProvenanceStatus.AuditChainBroken));
        Assert.Equal("Tampered — audit anchor mismatch", RecordProvenanceViewModel.FormatStatusLabel(RecordProvenanceStatus.AuditAnchorMismatch));
        Assert.Equal("Tampered — malformed provenance", RecordProvenanceViewModel.FormatStatusLabel(RecordProvenanceStatus.Malformed));
        Assert.Equal("Tampered", RecordProvenanceViewModel.FormatStatusLabel((RecordProvenanceStatus)99));
    }

    [Fact]
    public async Task VerifyAgainstAuditLog_and_AuditTrail_and_bound_VerifyAsync_surface_audit_sequence()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateRecord();

        // In-memory AuditLog path
        var log = new AuditLog();
        log.Append(new AuditEvent(CapturedAt.AddMinutes(-1), "inspector-kai", AuditAction.SignIn));
        var anchoredLog = log.AppendWithProvenance(record, CreateContext(), key);

        var logVm = new RecordProvenanceViewModel();
        var logResult = logVm.VerifyAgainstAuditLog(record, log);
        Assert.True(logResult.IsValid);
        Assert.Equal(1L, logVm.AuditSequence);
        Assert.Contains("audit #1", logVm.DetailSummary);
        Assert.Equal("Verified (Ed25519 + ML-DSA-65)", logVm.StatusLabel);

        // Durable AuditTrail path + bound constructor + VerifyCommand
        var trail = new AuditTrail(new InMemoryAuditStore());
        await ((IAuditSink)trail).SignInAsync("inspector-kai");
        var anchoredTrail = await trail.RecordAnchoredProvenanceAsync(record, CreateContext(), key);

        var trailVm = new RecordProvenanceViewModel(
            record,
            trail,
            new RecordProvenanceVerificationOptions
            {
                TrustedSignerKeys = [key.GetPublicKey()],
                RequirePostQuantum = true,
            },
            anchoredTrail.Provenance);

        Assert.True(trailVm.VerifyCommand.CanExecute(null));
        var asyncResult = await trailVm.VerifyAsync();
        Assert.NotNull(asyncResult);
        Assert.True(asyncResult!.IsValid);
        Assert.True(trailVm.IsVerified);
        Assert.False(trailVm.IsBusy);
        Assert.Equal(1L, trailVm.AuditSequence);
        Assert.Equal("Verified (Ed25519 + ML-DSA-65)", trailVm.StatusLabel);

        // Direct VerifyAgainstAuditTrailAsync on unbound VM
        var unboundVm = new RecordProvenanceViewModel();
        Assert.Null(await unboundVm.VerifyAsync());
        var direct = await unboundVm.VerifyAgainstAuditTrailAsync(record, trail);
        Assert.True(direct.IsValid);
        Assert.Equal(1L, unboundVm.AuditSequence);

        // Exercise VerifyCommand execution path
        trailVm.VerifyCommand.Execute(null);
        await Task.Delay(50);
        Assert.True(trailVm.IsVerified);
        Assert.False(trailVm.IsBusy);
    }

    [Fact]
    public async Task VerifyCommand_exception_clears_prior_verified_state_and_fails_closed()
    {
        var key = SdkProvenanceCapabilityProbe.GenerateSigningKey(ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65);
        var record = CreateRecord();
        var envelope = RecordProvenanceSigner.SignCapture(record, CreateContext(), key);

        var failingTrail = new AuditTrail(new ThrowingAuditStore());
        var vm = new RecordProvenanceViewModel(record, failingTrail);

        // First populate a Valid state.
        vm.VerifyEnvelope(record, envelope);
        Assert.True(vm.IsVerified);
        Assert.Equal(ProvenanceVerificationBadge.Verified, vm.Badge);

        // Trigger VerifyCommand against the throwing store -> must NOT leave a stale Verified badge!
        vm.VerifyCommand.Execute(null);
        await Task.Delay(50);

        Assert.False(vm.IsVerified);
        Assert.True(vm.IsTampered);
        Assert.Equal(ProvenanceVerificationBadge.Tampered, vm.Badge);
        Assert.Equal(RecordProvenanceStatus.Malformed, vm.Status);
        Assert.Null(vm.Algorithm);
        Assert.Contains("Verification failed:", vm.DetailSummary);
        Assert.Contains("audit storage unavailable", vm.DetailSummary);
    }

    private sealed class ThrowingAuditStore : IAuditStore
    {
        public Task<long> HeadSequenceAsync(CancellationToken ct = default) => Task.FromResult(-1L);

        public Task<string> HeadHashAsync(CancellationToken ct = default) => Task.FromResult(string.Empty);

        public Task AppendAsync(AuditEntry entry, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery? query = null, CancellationToken ct = default)
            => throw new InvalidOperationException("audit storage unavailable");
    }
}
