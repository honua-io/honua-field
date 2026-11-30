// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_ANDROID_FCM
using Android.App;
using Android.Content;
using Android.OS;
using Firebase.Messaging;
using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Microsoft.Extensions.DependencyInjection;
using Honua.Field.Core.Notifications;
using Honua.Field.Presentation;

[assembly: UsesPermission("android.permission.POST_NOTIFICATIONS")]

namespace Honua.Field.App;

[Service(Exported = false)]
[IntentFilter(["com.google.firebase.MESSAGING_EVENT"])]
public sealed class FieldFirebaseMessagingService : FirebaseMessagingService
{
    internal const string TargetExtra = "target";
    internal const string EntityExtra = "entity";
    internal const string AccountExtra = "account";
    internal const string ServerExtra = "server";
    private const string ChannelId = "field_updates";

    public override void OnMessageReceived(RemoteMessage message)
    {
        try
        {
            if (PushNotificationPayload.Parse(message.Data) is not { } payload ||
                GetSystemService(NotificationService) is not NotificationManager manager ||
                !manager.AreNotificationsEnabled())
            {
                return;
            }

            var messageId = message.MessageId;
            var services = IPlatformApplication.Current?.Services;
            if (services is null ||
                !PushNotificationPayload.IsForServer(payload.ServerBaseUrl, services.GetRequiredService<AppSettings>().BaseUri))
            {
                return;
            }

            var sessions = services.GetRequiredService<IAuthSessionStore>();
            if (sessions.Current is null)
            {
                // Firebase owns this worker callback. Complete the bounded secure-store
                // read before returning so Android can keep the service alive.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                services.GetRequiredService<AuthSessionManager>().RestoreAsync(timeout.Token)
                    .WaitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            if (PushNotificationPayload.IsForAccount(payload.AccountId, sessions.Current, DateTimeOffset.UtcNow))
            {
                PostNotification(messageId, payload, manager);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Receive push notification] {ex.GetType().Name}");
        }
    }

    private void PostNotification(string? receivedMessageId, PushNotificationPayload payload, NotificationManager manager)
    {
        var action = PushNotificationRouter.Resolve(payload.Notification);
        using var intent = new Intent(this, typeof(PushTapActivity));
        intent.PutExtra(TargetExtra, (int)action.Target);
        intent.PutExtra(EntityExtra, action.EntityId);
        intent.PutExtra(AccountExtra, payload.AccountId);
        intent.PutExtra(ServerExtra, payload.ServerBaseUrl);

        // A distinct URI prevents Android from reusing the tap intent for another notification.
        var messageId = receivedMessageId ?? Guid.NewGuid().ToString("N");
        intent.SetData(global::Android.Net.Uri.FromParts("field-notification", messageId, null));
        using var tap = PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable);
        using var builder = CreateBuilder(manager);
        using var notification = builder.SetSmallIcon(Resource.Drawable.ic_field_notification)
            .SetContentTitle(payload.Notification.Title)
            .SetContentText(payload.Notification.Body)
            .SetContentIntent(tap)
            .SetVisibility(NotificationVisibility.Private)
            .SetAutoCancel(true)
            .Build();
        manager.Notify(messageId, 0, notification);
    }

    private Notification.Builder CreateBuilder(NotificationManager manager)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            using var channel = new NotificationChannel(ChannelId, "Field updates", NotificationImportance.Default);
            manager.CreateNotificationChannel(channel);
            return new Notification.Builder(this, ChannelId);
        }

        return new Notification.Builder(this);
    }
}
#endif
