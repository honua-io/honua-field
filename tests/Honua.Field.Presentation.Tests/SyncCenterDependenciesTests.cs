// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Records;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Sync;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Tests;

public class SyncCenterDependenciesTests
{
    [Fact]
    public async Task SyncCenterViewModel_accepts_SyncCenterDependencies_record_and_wires_all_collaborators()
    {
        var record = new FieldRecord { RecordId = "dep-1", FormId = "f", Status = RecordStatus.Submitted };
        var entry = new FieldRecordEntry(record);
        entry.MarkPending();

        var batchCalls = 0;
        var batchPersisted = 0;
        var deps = new SyncCenterDependencies
        {
            Uploader = (_, _) => Task.FromResult(FeatureSyncResult.Ok(1)),
            BatchUploader = (items, _) =>
            {
                batchCalls++;
                return Task.FromResult<IReadOnlyList<FeatureSyncResult>>(
                    items.Select((_, idx) => FeatureSyncResult.Ok(idx + 10)).ToArray());
            },
            PersistBatch = items =>
            {
                batchPersisted += items.Count;
                return Task.CompletedTask;
            },
            BatchSize = 5,
            CanDispatchOrdinaryAdd = () => true,
            CanDispatchOrdinaryRecord = _ => true,
            CheckpointOrdinaryAddsAtDispatch = true,
        };

        var vm = new SyncCenterViewModel([entry], deps);
        var synced = await vm.SyncAsync();

        Assert.Equal(1, synced);
        Assert.Equal(1, batchCalls);
        Assert.Equal(1, batchPersisted);
        Assert.Equal("10", entry.RemoteId);
    }

    [Fact]
    public void SyncCenterViewModel_rejects_null_dependencies_or_non_positive_batch_size()
    {
        Assert.Throws<ArgumentNullException>(() => new SyncCenterViewModel([], (SyncCenterDependencies)null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SyncCenterViewModel([], new SyncCenterDependencies
        {
            Uploader = (_, _) => Task.FromResult(FeatureSyncResult.Ok(1)),
            BatchSize = 0,
        }));
    }
}
