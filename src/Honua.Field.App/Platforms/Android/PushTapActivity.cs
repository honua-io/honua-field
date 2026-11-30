// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_ANDROID_FCM
using Android.App;
using Android.Content;
using Android.OS;
using Honua.Field.Core.Notifications;

namespace Honua.Field.App;

// Only the PendingIntent constructed by Field can open this entry point.
[Activity(Exported = false, NoHistory = true, Theme = "@android:style/Theme.NoDisplay")]
public sealed class PushTapActivity : Activity
{
    internal static (string AccountId, string ServerBaseUrl, NotificationAction Action)? PendingAction { get; set; }
    internal static event EventHandler? Tapped;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var intent = Intent;
        if (savedInstanceState is null &&
            intent?.GetIntExtra(FieldFirebaseMessagingService.TargetExtra, -1) is int target &&
            Enum.IsDefined((NotificationTarget)target) &&
            intent.GetStringExtra(FieldFirebaseMessagingService.AccountExtra) is { Length: > 0 } accountId &&
            intent.GetStringExtra(FieldFirebaseMessagingService.ServerExtra) is { Length: > 0 } server)
        {
            PendingAction = (accountId, server, new NotificationAction((NotificationTarget)target,
                intent.GetStringExtra(FieldFirebaseMessagingService.EntityExtra)));
            using var launcher = new Intent(this, typeof(MainActivity));
            launcher.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            StartActivity(launcher);
            Tapped?.Invoke(null, EventArgs.Empty);
        }

        Finish();
    }
}
#endif
