// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Android.Content;
using Android.Runtime;
using AndroidX.Work;
using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Presentation.Sync;
using Microsoft.Extensions.Logging;

namespace Honua.Field.App;

/// <summary>Replays the ordinary Outbox without starting the activity or creating a page.</summary>
[Register("io/honua/collect/OutboxWorker")]
public sealed class OutboxWorker(Context context, WorkerParameters parameters) : Worker(context, parameters)
{
    private readonly CancellationTokenSource _stopping = new();

    public override Result DoWork()
    {
        var services = IPlatformApplication.Current!.Services;
        try
        {
            var pending = ReplayAsync(services, _stopping.Token).GetAwaiter().GetResult();
            return pending && RunAttemptCount < 3 ? Result.InvokeRetry()! : Result.InvokeSuccess()!;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return Result.InvokeRetry()!;
        }
        catch (Exception exception)
        {
            services.GetRequiredService<ILogger<OutboxWorker>>()
                .LogWarning(exception, "Could not replay the Android Outbox");
            return RunAttemptCount < 3 ? Result.InvokeRetry()! : Result.InvokeFailure()!;
        }
    }

    public override void OnStopped()
    {
        _stopping.Cancel();
        base.OnStopped();
    }

    internal static bool IsPending(FieldRecordEntry entry) =>
        entry.OrdinaryReplayScope is not null && (entry.IsPendingUpload || entry.HasPendingOrdinaryPhotos);

    private static async Task<bool> ReplayAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (!services.GetRequiredService<AppSettings>().AndroidOutboxSyncEnabled)
        {
            return false;
        }

        var book = services.GetRequiredService<RecordBook>();
        var replay = services.GetRequiredService<OrdinaryRecordReplay>();
        await ForegroundSyncGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await book.InitializeAsync();
            if (services.GetRequiredService<IAuthSessionStore>().Current is null)
            {
                await services.GetRequiredService<AuthSessionManager>().RestoreAsync(cancellationToken);
            }

            var entries = book.All.Where(entry => IsPending(entry) && replay.CanReplay(entry)).ToArray();
            var sync = new SyncCenterViewModel(entries, replay.UploadAsync, null, null,
                book.SaveAsync, replay.UploadBatchAsync,
                logger: services.GetRequiredService<ILogger<SyncCenterViewModel>>(),
                replayOrdinaryPhotos: entry => replay.ReplayPhotosAsync(entry, cancellationToken),
                canDispatchOrdinaryRecord: replay.CanReplay,
                checkpointOrdinaryAddsAtDispatch: true);
            await sync.SyncAsync(cancellationToken);
            return entries.Any(entry => IsPending(entry) && replay.CanReplay(entry));
        }
        finally
        {
            ForegroundSyncGate.Instance.Release();
        }
    }
}
