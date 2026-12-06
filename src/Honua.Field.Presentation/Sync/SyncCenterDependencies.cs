// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Records;
using Honua.Sdk.Field.Forms;
using Microsoft.Extensions.Logging;

namespace Honua.Field.Presentation.Sync;

/// <summary>
/// Dependency bag configuring <see cref="SyncCenterViewModel"/>. Replaces the
/// long positional constructor with an immutable, self-documenting record.
/// </summary>
public sealed record SyncCenterDependencies
{
    /// <summary>Uploads a single record to the server.</summary>
    public required RecordUploader Uploader { get; init; }

    /// <summary>Optional pull callback returning the server's current features.</summary>
    public FeaturePuller? Puller { get; init; }

    /// <summary>Optional form definition used to diff local vs server records during pull.</summary>
    public FormDefinition? Form { get; init; }

    /// <summary>Optional sink that durably persists an entry's transport state after each upload.</summary>
    public RecordStatePersister? Persist { get; init; }

    /// <summary>Optional bulk persister writing a batch of mutated entries in one transaction.</summary>
    public BatchRecordStatePersister? PersistBatch { get; init; }

    /// <summary>Optional bulk uploader for new-record adds.</summary>
    public BatchRecordUploader? BatchUploader { get; init; }

    /// <summary>Maximum records per batch round-trip (defaults to <see cref="SyncCenterViewModel.DefaultBatchSize"/>).</summary>
    public int BatchSize { get; init; } = SyncCenterViewModel.DefaultBatchSize;

    /// <summary>Optional structured logger.</summary>
    public ILogger<SyncCenterViewModel>? Logger { get; init; }

    /// <summary>Optional published-form replay handler.</summary>
    public Func<FieldRecordEntry, CancellationToken, Task<bool>>? ReplayPublished { get; init; }

    /// <summary>Whether the device can attempt an ordinary add now.</summary>
    public Func<bool>? CanDispatchOrdinaryAdd { get; init; }

    /// <summary>Optional replay handler for acknowledged ordinary features with pending photos.</summary>
    public Func<FieldRecordEntry, Task<bool>>? ReplayOrdinaryPhotos { get; init; }

    /// <summary>Optional check that the current target is valid for an ordinary record.</summary>
    public Func<FieldRecordEntry, bool>? CanDispatchOrdinaryRecord { get; init; }

    /// <summary>Whether the uploader performs the durable add checkpoint at transport dispatch.</summary>
    public bool CheckpointOrdinaryAddsAtDispatch { get; init; }

    /// <summary>Returns the scope of the successful pull for remote object lookup.</summary>
    public Func<OrdinaryReplayScope?>? PulledScope { get; init; }

    /// <summary>Optional audit sink recording sync push, pull, and delete outcomes.</summary>
    public IAuditSink? Audit { get; init; }

    /// <summary>Optional resolver for the current audit actor id.</summary>
    public Func<string>? AuditUserId { get; init; }

    /// <summary>Optional clock used to evaluate per-record exponential backoff.</summary>
    public TimeProvider? TimeProvider { get; init; }
}
