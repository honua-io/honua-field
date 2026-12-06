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

/// <summary>Replays pending ordinary and published outbox records without starting the activity or creating a page.</summary>
[Register("io/honua/collect/OutboxWorker")]
public sealed class OutboxWorker(Context context, WorkerParameters parameters) : Worker(context, parameters)
{
    private const int MaxRetryAttempts = 5;

    private readonly CancellationTokenSource _stopping = new();
    private volatile bool _stopRequested;
    private int _disposed;

    public override Result DoWork()
    {
        var services = IPlatformApplication.Current!.Services;
        try
        {
            var pending = ReplayAsync(services, _stopping.Token).GetAwaiter().GetResult();
            if (!pending)
            {
                return Result.InvokeSuccess()!;
            }

            return RunAttemptCount < MaxRetryAttempts ? Result.InvokeRetry()! : Result.InvokeFailure()!;
        }
        catch (OperationCanceledException) when (_stopRequested)
        {
            return Result.InvokeRetry()!;
        }
        catch (Exception exception)
        {
            services.GetRequiredService<ILogger<OutboxWorker>>()
                .LogWarning(exception, "Could not replay the Android Outbox");
            return RunAttemptCount < MaxRetryAttempts ? Result.InvokeRetry()! : Result.InvokeFailure()!;
        }
    }

    public override void OnStopped()
    {
        _stopRequested = true;
        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _stopping.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Worker was disposed concurrently with cancellation.
            }
        }

        base.OnStopped();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stopping.Dispose();
        }

        base.Dispose(disposing);
    }

    internal static bool IsPending(FieldRecordEntry entry) =>
        (entry.PublishedSubmission is not null && entry.IsPendingUpload)
        || (entry.OrdinaryReplayScope is not null && (entry.IsPendingUpload || entry.HasPendingOrdinaryPhotos));

    private static bool IsReplayable(FieldRecordEntry entry, OrdinaryRecordReplay replay, PublishedOutboxReplay? publishedReplay) =>
        (entry.PublishedSubmission is not null && entry.IsPendingUpload && publishedReplay is not null)
        || (entry.OrdinaryReplayScope is not null && (entry.IsPendingUpload || entry.HasPendingOrdinaryPhotos) && replay.CanReplay(entry));

    private static async Task<bool> ReplayAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (!services.GetRequiredService<AppSettings>().AndroidOutboxSyncEnabled)
        {
            return false;
        }

        var book = services.GetRequiredService<RecordBook>();
        var replay = services.GetRequiredService<OrdinaryRecordReplay>();
        var publishedReplay = services.GetService<PublishedOutboxReplay>();
        await ForegroundSyncGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await book.InitializeAsync(cancellationToken);
            if (services.GetRequiredService<IAuthSessionStore>().Current is null)
            {
                await services.GetRequiredService<AuthSessionManager>().RestoreAsync(cancellationToken);
            }

            var entries = book.All.Where(entry => IsReplayable(entry, replay, publishedReplay)).ToArray();
            if (entries.Length == 0)
            {
                return false;
            }

            var sync = new SyncCenterViewModel(
                entries,
                new SyncCenterDependencies
                {
                    Uploader = replay.UploadAsync,
                    Persist = entry => book.SaveAsync(entry, cancellationToken),
                    PersistBatch = batch => book.SaveBatchAsync(batch, cancellationToken),
                    BatchUploader = replay.UploadBatchAsync,
                    Logger = services.GetRequiredService<ILogger<SyncCenterViewModel>>(),
                    ReplayPublished = publishedReplay is not null
                        ? (entry, ct) => publishedReplay.ReplayAsync(entry, ct)
                        : null,
                    ReplayOrdinaryPhotos = entry => replay.ReplayPhotosAsync(entry, cancellationToken),
                    CanDispatchOrdinaryRecord = replay.CanReplay,
                    CheckpointOrdinaryAddsAtDispatch = true,
                });
            await sync.SyncAsync(cancellationToken);
            return entries.Any(entry => IsReplayable(entry, replay, publishedReplay));
        }
        finally
        {
            ForegroundSyncGate.Instance.Release();
        }
    }
}
