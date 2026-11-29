// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Android.Content;
using AndroidX.Work;
using Honua.Field.App.Services;
using Honua.Field.Core.Storage;
using Java.Util.Concurrent;
using Microsoft.Extensions.Logging;

namespace Honua.Field.App;

internal sealed class OutboxWorkScheduler(
    Context context, AppSettings settings, ILogger<OutboxWorkScheduler> logger)
{
    private static Constraints Connected() => new Constraints.Builder()
        .SetRequiredNetworkType(NetworkType.Connected!)
        .Build();

    internal void Observe(RecordBook book)
    {
        if (!settings.AndroidOutboxSyncEnabled)
        {
            return;
        }

        book.SubmissionSaved += (_, entry) =>
        {
            if (OutboxWorker.IsPending(entry))
            {
                ScheduleReplay();
            }
        };
    }

    internal void ScheduleReplay()
    {
        Enqueue(work =>
        {
            using var worker = Java.Lang.Class.FromType(typeof(OutboxWorker));
            var request = (OneTimeWorkRequest)new OneTimeWorkRequest.Builder(worker)
                .SetConstraints(Connected())
                .SetBackoffCriteria(BackoffPolicy.Exponential!, 30, TimeUnit.Seconds!)
                .Build();
            work.EnqueueUniqueWork("honua-ordinary-outbox", ExistingWorkPolicy.AppendOrReplace!, request);
        });
    }

    internal void ScheduleRecovery()
    {
        ScheduleReplay();
        Enqueue(work =>
        {
            using var worker = Java.Lang.Class.FromType(typeof(OutboxWorker));
            var request = (PeriodicWorkRequest)new PeriodicWorkRequest.Builder(worker, 1, TimeUnit.Hours!)
                .SetConstraints(Connected())
                .SetInitialDelay(1, TimeUnit.Hours!)!
                .Build();
            // Covers older pending records and a process exit between saving and scheduling.
            work.EnqueueUniquePeriodicWork("honua-ordinary-outbox-recovery", ExistingPeriodicWorkPolicy.Keep!, request);
        });
    }

    private void Enqueue(Action<WorkManager> enqueue)
    {
        if (!settings.AndroidOutboxSyncEnabled)
        {
            return;
        }

        try
        {
            enqueue(WorkManager.GetInstance(context));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not schedule Android Outbox work");
        }
    }
}
