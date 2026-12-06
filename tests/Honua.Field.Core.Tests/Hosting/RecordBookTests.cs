// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Tests.Hosting;

public class RecordBookTests
{
    private sealed class FakeStore : IRecordStore
    {
        public List<FieldRecordEntry> Saved { get; } = [];
        public List<IReadOnlyList<FieldRecordEntry>> SavedBatches { get; } = [];
        public List<FieldRecordEntry> Seed { get; } = [];
        public int LoadCalls { get; private set; }
        public CancellationToken LastLoadToken { get; private set; }
        public CancellationToken LastSaveToken { get; private set; }
        public CancellationToken LastSaveBatchToken { get; private set; }

        public Task SaveAsync(FieldRecordEntry entry, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            LastSaveToken = ct;
            Saved.Add(entry);
            return Task.CompletedTask;
        }

        public Task SaveBatchAsync(IReadOnlyList<FieldRecordEntry> entries, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            LastSaveBatchToken = ct;
            SavedBatches.Add(entries);
            Saved.AddRange(entries);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<FieldRecordEntry>> LoadAllAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            LastLoadToken = ct;
            LoadCalls++;
            return Task.FromResult<IReadOnlyList<FieldRecordEntry>>(Seed);
        }

        public Task DeleteAsync(string recordId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static FieldRecordEntry Entry(string id, DateTimeOffset created)
        => new(new FieldRecord { RecordId = id, FormId = "f", CreatedAtUtc = created, Status = RecordStatus.Submitted });

    [Fact]
    public async Task Initialize_loads_newest_first()
    {
        var store = new FakeStore();
        store.Seed.Add(Entry("old", DateTimeOffset.UtcNow.AddHours(-2)));
        store.Seed.Add(Entry("new", DateTimeOffset.UtcNow));
        var book = new RecordBook(store);

        await book.InitializeAsync();

        Assert.Equal(["new", "old"], book.All.Select(e => e.Record.RecordId));
    }

    [Fact]
    public async Task Initialize_is_idempotent_under_concurrency()
    {
        var store = new FakeStore();
        store.Seed.Add(Entry("a", DateTimeOffset.UtcNow));
        var book = new RecordBook(store);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => book.InitializeAsync()));

        Assert.Equal(1, store.LoadCalls);
        Assert.Single(book.All);
    }

    [Fact]
    public async Task AddSubmitted_inserts_at_front_and_persists()
    {
        var store = new FakeStore();
        var book = new RecordBook(store);
        await book.InitializeAsync();

        var entry = await book.AddSubmittedAsync(new FieldRecord { RecordId = "r1", FormId = "f", Status = RecordStatus.Submitted });

        Assert.Equal("r1", book.All[0].Record.RecordId);
        Assert.Contains(entry, store.Saved);
        Assert.Equal(RecordSyncState.Pending, entry.SyncState);
    }

    [Fact]
    public async Task All_returns_an_isolated_snapshot()
    {
        var store = new FakeStore();
        var book = new RecordBook(store);
        await book.InitializeAsync();
        await book.AddSubmittedAsync(new FieldRecord { RecordId = "r1", FormId = "f", Status = RecordStatus.Submitted });

        var snapshot = book.All;
        await book.AddSubmittedAsync(new FieldRecord { RecordId = "r2", FormId = "f", Status = RecordStatus.Submitted });

        Assert.Single(snapshot); // snapshot not mutated by the later add
        Assert.Equal(2, book.All.Count);
    }

    [Fact]
    public async Task CancellationToken_propagates_to_store_operations_and_honors_cancellation()
    {
        var store = new FakeStore();
        CancellationToken factoryToken = default;
        var book = new RecordBook(ct =>
        {
            ct.ThrowIfCancellationRequested();
            factoryToken = ct;
            return Task.FromResult<IRecordStore>(store);
        });

        using var initCts = new CancellationTokenSource();
        await book.InitializeAsync(initCts.Token);
        Assert.Equal(initCts.Token, factoryToken);
        Assert.Equal(initCts.Token, store.LastLoadToken);

        using var addCts = new CancellationTokenSource();
        var entry = await book.AddSubmittedAsync(
            new FieldRecord { RecordId = "r-ct", FormId = "f", Status = RecordStatus.Submitted },
            cancellationToken: addCts.Token);
        Assert.Equal(addCts.Token, store.LastSaveToken);

        using var saveCts = new CancellationTokenSource();
        await book.SaveAsync(entry, saveCts.Token);
        Assert.Equal(saveCts.Token, store.LastSaveToken);

        using var batchCts = new CancellationTokenSource();
        await book.SaveBatchAsync([entry], batchCts.Token);
        Assert.Equal(batchCts.Token, store.LastSaveBatchToken);

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => book.SaveAsync(entry, canceledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => book.SaveBatchAsync([entry], canceledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            book.AddSubmittedAsync(new FieldRecord { RecordId = "r-cancel", FormId = "f", Status = RecordStatus.Submitted },
                cancellationToken: canceledCts.Token));

        var uninitialized = new RecordBook(new FakeStore());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uninitialized.InitializeAsync(canceledCts.Token));
    }
}
