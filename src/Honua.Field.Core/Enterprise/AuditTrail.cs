// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Provenance;
using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Enterprise;

/// <summary>
/// The audit-log service (BACKLOG E3): the <see cref="IAuditSink"/> the app writes
/// to, backed by a durable <see cref="IAuditStore"/>. It assigns each event a
/// monotonic sequence and a tamper-evident chain hash (the same scheme as
/// <see cref="AuditLog"/>), scrubs secrets from detail strings, and exposes a
/// query/export API over the persisted trail.
/// </summary>
/// <remarks>
/// Appends are serialized so concurrent records can't race the sequence/head-hash
/// read-modify-write. A <see cref="TimeProvider"/> is injectable so event ordering
/// is deterministic in tests.
/// </remarks>
public sealed class AuditTrail : IAuditSink
{
    private static readonly JsonSerializerOptions ExportSerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IAuditStore _store;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _appendGate = new(1, 1);

    /// <summary>Creates the trail over a durable store.</summary>
    /// <param name="store">Durable backing store (e.g. <see cref="SqliteAuditStore"/>).</param>
    /// <param name="clock">Time source; defaults to system.</param>
    public AuditTrail(IAuditStore store, TimeProvider? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? TimeProvider.System;
    }

    DateTimeOffset IAuditSink.Now() => _clock.GetUtcNow();

    /// <inheritdoc />
    public Task<AuditEntry> RecordAsync(AuditEvent auditEvent, CancellationToken ct = default)
        => RecordCoreAsync(auditEvent, provenanceManifestJson: null, ct);

    /// <summary>
    /// Records an audited event together with a serialized provenance manifest included in the entry hash.
    /// </summary>
    /// <param name="auditEvent">Event to record.</param>
    /// <param name="provenanceManifestJson">Serialized signed provenance manifest.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The persisted audit entry.</returns>
    public Task<AuditEntry> RecordWithProvenanceAsync(
        AuditEvent auditEvent,
        string provenanceManifestJson,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provenanceManifestJson);
        return RecordCoreAsync(auditEvent, provenanceManifestJson, ct);
    }

    /// <summary>
    /// Atomically reads the current audit head hash, signs a capture provenance envelope bound to
    /// that chain tip, and persists the manifest into the durable hash-chained audit trail.
    /// </summary>
    public Task<AnchoredRecordProvenance> RecordAnchoredProvenanceAsync(
        FieldRecord record,
        RecordProvenanceCaptureContext context,
        ProvenanceSigningKey signingKey,
        AuditAction action = AuditAction.RecordCreated,
        string? details = null,
        ProvenanceSigningPolicy? policy = null,
        IProvenanceCapabilityProbe? capabilityProbe = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(signingKey);

        return RecordAnchoredCoreAsync(
            record,
            context,
            anchored => RecordProvenanceSigner.SignCapture(record, anchored, signingKey, policy, capabilityProbe),
            action,
            details,
            ct);
    }

    /// <summary>
    /// Atomically reads the current audit head hash, resolves the signing algorithm via
    /// <paramref name="policy"/>, signs a capture provenance envelope bound to that chain tip,
    /// and persists the manifest into the durable hash-chained audit trail.
    /// </summary>
    public Task<AnchoredRecordProvenance> RecordAnchoredProvenanceAsync(
        FieldRecord record,
        RecordProvenanceCaptureContext context,
        Func<ProvenanceSignatureAlgorithm, ProvenanceSigningKey> keyResolver,
        AuditAction action = AuditAction.RecordCreated,
        string? details = null,
        ProvenanceSigningPolicy? policy = null,
        IProvenanceCapabilityProbe? capabilityProbe = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(keyResolver);

        return RecordAnchoredCoreAsync(
            record,
            context,
            anchored => RecordProvenanceSigner.SignCapture(record, anchored, keyResolver, policy, capabilityProbe),
            action,
            details,
            ct);
    }

    /// <summary>Queries the persisted trail.</summary>
    /// <param name="query">Filter, or null for the full trail.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Matching entries, oldest first.</returns>
    public Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery? query = null, CancellationToken ct = default)
        => _store.QueryAsync(query, ct);

    /// <summary>
    /// Exports the matching trail as a newline-delimited JSON (JSONL) document — one
    /// entry per line, in sequence order — suitable for handing to a SIEM or an
    /// auditor. Sequence and chain hashes are included so integrity can be re-verified
    /// off-device.
    /// </summary>
    /// <param name="query">Filter, or null for the full trail.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A JSONL export.</returns>
    public async Task<string> ExportJsonlAsync(AuditQuery? query = null, CancellationToken ct = default)
    {
        var entries = await _store.QueryAsync(query, ct).ConfigureAwait(false);
        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            builder.Append(JsonSerializer.Serialize(new
            {
                seq = entry.Sequence,
                ts = entry.Event.TimestampUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                user = entry.Event.UserId,
                action = entry.Event.Action.ToString(),
                recordId = entry.Event.RecordId,
                details = entry.Event.Details,
                provenance = entry.ProvenanceManifestJson,
                prevHash = entry.PreviousHash,
                hash = entry.Hash,
            }, ExportSerializerOptions));
            builder.Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    /// The canonical chain hash for an entry. Identical to <see cref="AuditLog"/>'s
    /// scheme so an exported trail verifies the same way regardless of which store
    /// produced it.
    /// </summary>
    /// <param name="sequence">Entry sequence.</param>
    /// <param name="e">The event.</param>
    /// <param name="previousHash">The prior entry's hash.</param>
    /// <returns>The lowercase hex SHA-256 chain hash.</returns>
    public static string ComputeHash(long sequence, AuditEvent e, string previousHash)
        => ComputeHash(sequence, e, previousHash, provenanceManifestJson: null);

    /// <summary>
    /// The canonical chain hash for an entry, including an optional serialized provenance manifest.
    /// When <paramref name="provenanceManifestJson"/> is <see langword="null"/> or empty, the hash
    /// is byte-for-byte identical to the legacy 3-argument scheme for full backwards compatibility.
    /// When present, the entry is domain-separated with a non-digit <c>HFA2</c> prefix and the
    /// fixed-width SHA-256 of <paramref name="provenanceManifestJson"/> before the canonical event
    /// fields so provenance JSON cannot be moved into <see cref="AuditEvent.Details"/> without
    /// breaking the hash chain.
    /// </summary>
    /// <param name="sequence">Entry sequence.</param>
    /// <param name="e">The event.</param>
    /// <param name="previousHash">The prior entry's hash.</param>
    /// <param name="provenanceManifestJson">Optional serialized signed provenance manifest.</param>
    /// <returns>The lowercase hex SHA-256 chain hash.</returns>
    public static string ComputeHash(
        long sequence,
        AuditEvent e,
        string previousHash,
        string? provenanceManifestJson)
    {
        ArgumentNullException.ThrowIfNull(e);
        var canonical = string.Join(
            ' ',
            sequence.ToString(CultureInfo.InvariantCulture),
            previousHash,
            e.TimestampUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            e.UserId,
            e.Action.ToString(),
            e.RecordId ?? string.Empty,
            e.Details ?? string.Empty);

        if (!string.IsNullOrEmpty(provenanceManifestJson))
        {
            var provenanceHash = ContentHash.Sha256Hex(Encoding.UTF8.GetBytes(provenanceManifestJson));
            canonical = string.Concat("HFA2 ", provenanceHash, " ", canonical);
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>
    /// Verifies the persisted chain: sequences are contiguous from 0, each entry's
    /// previous-hash links the prior entry, and each hash recomputes.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> when the trail is intact.</returns>
    public async Task<bool> VerifyAsync(CancellationToken ct = default)
    {
        var entries = await _store.QueryAsync(null, ct).ConfigureAwait(false);
        var previousHash = string.Empty;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Sequence != i || entry.PreviousHash != previousHash)
            {
                return false;
            }

            if (ComputeHash(entry.Sequence, entry.Event, entry.PreviousHash, entry.ProvenanceManifestJson) != entry.Hash)
            {
                return false;
            }

            previousHash = entry.Hash;
        }

        return true;
    }

    private async Task<AnchoredRecordProvenance> RecordAnchoredCoreAsync(
        FieldRecord record,
        RecordProvenanceCaptureContext context,
        Func<RecordProvenanceCaptureContext, SignedRecordProvenance> sign,
        AuditAction action,
        string? details,
        CancellationToken ct)
    {
        await _appendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sequence = await _store.HeadSequenceAsync(ct).ConfigureAwait(false) + 1;
            var previousHash = await _store.HeadHashAsync(ct).ConfigureAwait(false);
            var anchoredContext = context with
            {
                AuditChainTipHash = previousHash,
                AuditSequence = sequence,
            };

            var signed = sign(anchoredContext);
            var manifestJson = signed.ToJson();
            var auditEvent = new AuditEvent(
                signed.CapturedAtUtc,
                signed.CapturingUserId,
                action,
                record.RecordId,
                SecretScrubber.Scrub(details ?? $"provenance={signed.AlgorithmWireId}"));

            var hash = ComputeHash(sequence, auditEvent, previousHash, manifestJson);
            var entry = new AuditEntry(sequence, auditEvent, previousHash, hash)
            {
                ProvenanceManifestJson = manifestJson,
            };
            await _store.AppendAsync(entry, ct).ConfigureAwait(false);
            return new AnchoredRecordProvenance(entry, signed);
        }
        finally
        {
            _appendGate.Release();
        }
    }

    private async Task<AuditEntry> RecordCoreAsync(
        AuditEvent auditEvent,
        string? provenanceManifestJson,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        var scrubbed = auditEvent with { Details = SecretScrubber.Scrub(auditEvent.Details) };

        await _appendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sequence = await _store.HeadSequenceAsync(ct).ConfigureAwait(false) + 1;
            var previousHash = await _store.HeadHashAsync(ct).ConfigureAwait(false);
            var hash = ComputeHash(sequence, scrubbed, previousHash, provenanceManifestJson);
            var entry = new AuditEntry(sequence, scrubbed, previousHash, hash)
            {
                ProvenanceManifestJson = provenanceManifestJson,
            };
            await _store.AppendAsync(entry, ct).ConfigureAwait(false);
            return entry;
        }
        finally
        {
            _appendGate.Release();
        }
    }
}
