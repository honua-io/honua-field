// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Forms;
using Honua.Field.Core.Records;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Storage;

/// <summary>
/// The in-memory book of captured records, written through to a durable
/// <see cref="IRecordStore"/>. Replaces the former static <c>CaptureStore</c>: it
/// is an injectable, thread-safe singleton so the capture, records, sync, export,
/// and inbox screens share one consistent, persisted view without racing on
/// shared mutable state.
/// </summary>
/// <remarks>
/// The backing store is created lazily through an async factory, so the app can
/// fetch the at-rest encryption key from secure storage off the UI thread rather
/// than blocking startup.
/// </remarks>
public sealed class RecordBook
{
    private readonly Func<Task<IRecordStore>> _storeFactory;
    private readonly List<FieldRecordEntry> _entries = [];
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly object _listGate = new();
    private IRecordStore? _store;
    private volatile bool _initialized;

    /// <summary>Creates the book over an async store factory (used to inject an encryption key).</summary>
    /// <param name="storeFactory">Builds the durable store on first use.</param>
    public RecordBook(Func<Task<IRecordStore>> storeFactory)
        => _storeFactory = storeFactory ?? throw new ArgumentNullException(nameof(storeFactory));

    /// <summary>Creates the book over an already-constructed store (convenience for tests/simple hosts).</summary>
    /// <param name="store">The backing record store.</param>
    public RecordBook(IRecordStore store)
        : this(() => Task.FromResult(store ?? throw new ArgumentNullException(nameof(store))))
    {
    }

    /// <summary>
    /// Builds the store (once) and hydrates the book from it, idempotently and
    /// safely under concurrency. Subsequent calls are no-ops.
    /// </summary>
    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        await _initGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            _store ??= await _storeFactory().ConfigureAwait(false);
            var loaded = await _store.LoadAllAsync().ConfigureAwait(false);
            lock (_listGate)
            {
                _entries.Clear();
                _entries.AddRange(loaded.OrderByDescending(e => e.Record.CreatedAtUtc));
            }

            _initialized = true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    /// <summary>A point-in-time snapshot of all tracked entries, newest first.</summary>
    public IReadOnlyList<FieldRecordEntry> All
    {
        get
        {
            lock (_listGate)
            {
                return _entries.ToList();
            }
        }
    }

    /// <summary>Raised after a submitted record is durably saved and tracked.</summary>
    public event EventHandler<FieldRecordEntry>? SubmissionSaved;

    /// <summary>Adds a freshly submitted record to the Outbox and persists it.</summary>
    /// <param name="record">The submitted record (review status past Draft).</param>
    /// <param name="submission">Optional versioned submission captured with this record.</param>
    /// <param name="editorSnapshot">Optional editor state retained for correcting a confirmed rejection.</param>
    /// <param name="ordinaryReplayScope">The destination and principal captured before staging.</param>
    /// <param name="ordinaryPhotos">Captured photos for an ordinary feature.</param>
    /// <returns>The tracked entry.</returns>
    public async Task<FieldRecordEntry> AddSubmittedAsync(FieldRecord record, PublishedFormSubmission? submission = null,
        PublishedFormDraft? editorSnapshot = null, IReadOnlyList<OrdinaryFeaturePhoto>? ordinaryPhotos = null,
        OrdinaryReplayScope? ordinaryReplayScope = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (editorSnapshot is not null
            && (submission is null || record.Status == RecordStatus.Draft
                || record.RecordId != editorSnapshot.RecordId || record.FormId != editorSnapshot.FormId
                || editorSnapshot.ServerBaseUrl != submission.ServerBaseUrl
                || editorSnapshot.ReplayPrincipal != submission.ReplayPrincipal))
        {
            throw new ArgumentException("The editor snapshot must belong to this submitted inspection.", nameof(editorSnapshot));
        }

        if (submission is not null && ordinaryReplayScope is not null)
        {
            throw new ArgumentException("A published inspection has its own replay scope.", nameof(ordinaryReplayScope));
        }

        var entry = new FieldRecordEntry(record)
        {
            PublishedSubmission = submission,
            PublishedDraft = editorSnapshot,
            OrdinaryReplayScope = ordinaryReplayScope
        };
        foreach (var photo in ordinaryPhotos ?? [])
        {
            entry.AddOrdinaryPhoto(photo);
        }

        if (record.Status != RecordStatus.Draft)
        {
            entry.MarkPending();
        }

        await PersistAndTrackAsync(entry).ConfigureAwait(false);
        SubmissionSaved?.Invoke(this, entry);
        return entry;
    }

    /// <summary>Queue a partial update to a downloaded point for its original replay scope.</summary>
    public async Task<FieldRecordEntry> QueuePointObservationAsync(
        OrdinaryReplayScope scope, long objectId, string condition, double latitude, double longitude)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(objectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(condition);
        if (!double.IsFinite(latitude) || latitude is < -90 or > 90 ||
            !double.IsFinite(longitude) || longitude is < -180 or > 180)
        {
            throw new ArgumentException("Enter a WGS84 latitude from -90 to 90 and longitude from -180 to 180.");
        }

        var record = new FieldRecord
        {
            RecordId = Guid.NewGuid().ToString("D"),
            FormId = $"{scope.Target.ServiceId}/{scope.Target.LayerId}",
            Status = RecordStatus.Submitted,
            Location = new FieldGeoPoint(latitude, longitude)
        };
        record.Values["condition"] = condition.Trim();
        var entry = new FieldRecordEntry(record) { OrdinaryReplayScope = scope };
        entry.RestoreSyncState(RecordSyncState.PendingUpdate,
            objectId.ToString(System.Globalization.CultureInfo.InvariantCulture), null, 0, null, null);
        await PersistAndTrackAsync(entry, checkRemoteUpdate: true).ConfigureAwait(false);
        SubmissionSaved?.Invoke(this, entry);
        return entry;
    }

    /// <summary>Saves and tracks an unfinished published form under its existing record ID.</summary>
    public Task<FieldRecordEntry> SaveDraftAsync(FieldRecord record, PublishedFormDraft draft)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(draft);
        if (record.Status != RecordStatus.Draft || record.RecordId != draft.RecordId || record.FormId != draft.FormId)
        {
            throw new ArgumentException("The saved editor state must belong to this unfinished record.", nameof(draft));
        }

        var (_, restored) = draft.Open(record.FormId, record.RecordId, new Uri(draft.ServerBaseUrl));
        return PersistAndTrackAsync(new FieldRecordEntry(restored.Record) { PublishedDraft = draft });
    }

    private async Task<FieldRecordEntry> PersistAndTrackAsync(FieldRecordEntry entry, bool checkRemoteUpdate = false)
    {
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (checkRemoteUpdate && entry.OrdinaryReplayScope is { } scope)
            {
                await InitializeAsync().ConfigureAwait(false);
                if (All.Any(existing => existing.RemoteId == entry.RemoteId && existing.Box != RecordBox.Sent &&
                    existing.OrdinaryReplayScope?.Matches(scope.Target, scope.Principal, scope.NativeOrigin) == true))
                {
                    throw new InvalidOperationException("An edit for this feature is already waiting in the Outbox.");
                }
            }

            await SaveAsync(entry).ConfigureAwait(false);
            lock (_listGate)
            {
                var index = _entries.FindIndex(existing => existing.Record.RecordId == entry.Record.RecordId);
                if (index < 0)
                {
                    _entries.Insert(0, entry);
                }
                else
                {
                    _entries[index] = entry;
                }
            }

            return entry;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>Persists the current state of an entry (idempotent upsert).</summary>
    /// <param name="entry">The entry to persist.</param>
    public async Task SaveAsync(FieldRecordEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await InitializeAsync().ConfigureAwait(false);
        await _store!.SaveAsync(entry).ConfigureAwait(false);
    }
}
