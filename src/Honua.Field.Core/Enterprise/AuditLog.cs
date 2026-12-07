// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Provenance;
using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Enterprise;

/// <summary>Auditable actions recorded on the device (BACKLOG E3).</summary>
public enum AuditAction
{
    /// <summary>A record was created.</summary>
    RecordCreated,

    /// <summary>A record was edited.</summary>
    RecordEdited,

    /// <summary>A record was submitted.</summary>
    RecordSubmitted,

    /// <summary>A record was approved.</summary>
    RecordApproved,

    /// <summary>A record was rejected.</summary>
    RecordRejected,

    /// <summary>A record was deleted.</summary>
    RecordDeleted,

    /// <summary>Data was exported.</summary>
    DataExported,

    /// <summary>A user signed in.</summary>
    SignIn,

    /// <summary>A user signed out.</summary>
    SignOut,

    /// <summary>An auth session was refreshed.</summary>
    SessionRefreshed,

    /// <summary>An auth session expired and could not be recovered.</summary>
    SessionExpired,

    /// <summary>Local records were pushed to the server.</summary>
    SyncPush,

    /// <summary>Remote features were pulled to the device.</summary>
    SyncPull,

    /// <summary>An action was attempted without sufficient permission.</summary>
    PermissionDenied,

    /// <summary>A signed capture provenance manifest was attested and anchored to the audit chain.</summary>
    ProvenanceAttested,
}

/// <summary>A single audited action.</summary>
/// <param name="TimestampUtc">When the action occurred.</param>
/// <param name="UserId">Who performed it.</param>
/// <param name="Action">What was done.</param>
/// <param name="RecordId">Affected record, when applicable.</param>
/// <param name="Details">Optional human-readable detail.</param>
public sealed record AuditEvent(DateTimeOffset TimestampUtc, string UserId, AuditAction Action, string? RecordId = null, string? Details = null);

/// <summary>An entry in the audit chain: the event plus its hash linkage.</summary>
/// <param name="Sequence">Zero-based position in the chain.</param>
/// <param name="Event">The audited event.</param>
/// <param name="PreviousHash">Hash of the prior entry (empty for the first).</param>
/// <param name="Hash">Hash of this entry, chaining <paramref name="PreviousHash"/> and the event.</param>
public sealed record AuditEntry(long Sequence, AuditEvent Event, string PreviousHash, string Hash)
{
    /// <summary>
    /// Optional serialized <see cref="SignedRecordProvenance"/> manifest anchored to this audit entry.
    /// When present, it is included in <see cref="Hash"/> so post-hoc alteration breaks verification.
    /// </summary>
    public string? ProvenanceManifestJson { get; init; }
}

/// <summary>
/// An append-only, tamper-evident audit log (BACKLOG E3). Each entry's hash
/// chains the previous hash with the event content, so any later modification or
/// deletion of an earlier entry breaks the chain and is detectable via
/// <see cref="Verify"/>. Entries can only be appended, never changed.
/// </summary>
public sealed class AuditLog
{
    private readonly List<AuditEntry> _entries = [];

    /// <summary>All entries, in order.</summary>
    public IReadOnlyList<AuditEntry> Entries => _entries;

    /// <summary>The hash of the most recent entry, or empty when the log is empty.</summary>
    public string HeadHash => _entries.Count == 0 ? string.Empty : _entries[^1].Hash;

    /// <summary>Appends an event to the log and returns the new entry.</summary>
    /// <param name="auditEvent">Event to record.</param>
    /// <returns>The appended entry.</returns>
    public AuditEntry Append(AuditEvent auditEvent)
        => Append(auditEvent, provenanceManifestJson: null);

    /// <summary>Appends an event with an optional serialized provenance manifest to the log.</summary>
    /// <param name="auditEvent">Event to record.</param>
    /// <param name="provenanceManifestJson">Optional serialized signed provenance manifest.</param>
    /// <returns>The appended entry.</returns>
    public AuditEntry Append(AuditEvent auditEvent, string? provenanceManifestJson)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);

        // Defence in depth: scrub any secret that slipped into the detail string
        // before it is hashed into the durable, tamper-evident chain.
        auditEvent = auditEvent with { Details = SecretScrubber.Scrub(auditEvent.Details) };

        var sequence = _entries.Count;
        var previousHash = HeadHash;
        var hash = AuditTrail.ComputeHash(sequence, auditEvent, previousHash, provenanceManifestJson);
        var entry = new AuditEntry(sequence, auditEvent, previousHash, hash)
        {
            ProvenanceManifestJson = provenanceManifestJson,
        };
        _entries.Add(entry);
        return entry;
    }

    /// <summary>
    /// Signs a capture provenance envelope bound to the current <see cref="HeadHash"/> and appends
    /// the manifest into the hash-chained log.
    /// </summary>
    public AnchoredRecordProvenance AppendWithProvenance(
        FieldRecord record,
        RecordProvenanceCaptureContext context,
        ProvenanceSigningKey signingKey,
        AuditAction action = AuditAction.RecordCreated,
        string? details = null,
        ProvenanceSigningPolicy? policy = null,
        IProvenanceCapabilityProbe? capabilityProbe = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(signingKey);

        var sequence = (long)_entries.Count;
        var anchoredContext = context with
        {
            AuditChainTipHash = HeadHash,
            AuditSequence = sequence,
        };

        var signed = RecordProvenanceSigner.SignCapture(
            record,
            anchoredContext,
            signingKey,
            policy,
            capabilityProbe);

        var entry = Append(
            new AuditEvent(
                signed.CapturedAtUtc,
                signed.CapturingUserId,
                action,
                record.RecordId,
                details ?? $"provenance={signed.AlgorithmWireId}"),
            signed.ToJson());

        return new AnchoredRecordProvenance(entry, signed);
    }

    /// <summary>
    /// Resolves a signing algorithm under <paramref name="policy"/>, signs a capture provenance envelope
    /// bound to the current <see cref="HeadHash"/>, and appends it into the hash-chained log.
    /// </summary>
    public AnchoredRecordProvenance AppendWithProvenance(
        FieldRecord record,
        RecordProvenanceCaptureContext context,
        Func<ProvenanceSignatureAlgorithm, ProvenanceSigningKey> keyResolver,
        AuditAction action = AuditAction.RecordCreated,
        string? details = null,
        ProvenanceSigningPolicy? policy = null,
        IProvenanceCapabilityProbe? capabilityProbe = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(keyResolver);

        var sequence = (long)_entries.Count;
        var anchoredContext = context with
        {
            AuditChainTipHash = HeadHash,
            AuditSequence = sequence,
        };

        var signed = RecordProvenanceSigner.SignCapture(
            record,
            anchoredContext,
            keyResolver,
            policy,
            capabilityProbe);

        var entry = Append(
            new AuditEvent(
                signed.CapturedAtUtc,
                signed.CapturingUserId,
                action,
                record.RecordId,
                details ?? $"provenance={signed.AlgorithmWireId}"),
            signed.ToJson());

        return new AnchoredRecordProvenance(entry, signed);
    }

    /// <summary>Entries affecting a specific record, in order.</summary>
    /// <param name="recordId">Record id.</param>
    /// <returns>Matching entries.</returns>
    public IReadOnlyList<AuditEntry> ForRecord(string recordId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordId);
        return _entries.Where(e => string.Equals(e.Event.RecordId, recordId, StringComparison.Ordinal)).ToList();
    }

    /// <summary>
    /// Verifies the integrity of the chain: every entry's hash must recompute and
    /// its previous-hash must match the prior entry.
    /// </summary>
    /// <returns><see langword="true"/> when the chain is intact.</returns>
    public bool Verify()
    {
        var previousHash = string.Empty;
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.Sequence != i || entry.PreviousHash != previousHash)
            {
                return false;
            }

            if (AuditTrail.ComputeHash(entry.Sequence, entry.Event, entry.PreviousHash, entry.ProvenanceManifestJson) != entry.Hash)
            {
                return false;
            }

            previousHash = entry.Hash;
        }

        return true;
    }
}
