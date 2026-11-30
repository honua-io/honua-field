// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_ANDROID_FCM
using Honua.Field.App.Services;
using Honua.Field.App.Views;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.History;
using Honua.Field.Core.Notifications;
using Honua.Field.Core.Storage;
using Honua.Field.Presentation;
using Honua.Field.Presentation.History;
using Microsoft.Extensions.DependencyInjection;
#endif

namespace Honua.Field.App;

public partial class AppShell : Shell
{
	public AppShell()
	{
		InitializeComponent();
#if HONUA_ANDROID_FCM
		Loaded += (_, _) =>
		{
			PushTapActivity.Tapped += OnPushTapped;
			OnPushTapped(this, EventArgs.Empty);
		};
		Unloaded += (_, _) => PushTapActivity.Tapped -= OnPushTapped;
#endif
	}

#if HONUA_ANDROID_FCM
	private bool _openingNotification;

	private async void OnPushTapped(object? sender, EventArgs e)
	{
		if (_openingNotification)
		{
			return;
		}

		_openingNotification = true;
		try
		{
			while (PushTapActivity.PendingAction is { } pending)
			{
				PushTapActivity.PendingAction = null;
				try
				{
					await OpenPushAsync(pending.AccountId, pending.ServerBaseUrl, pending.Action);
				}
				catch (Exception ex)
				{
					System.Diagnostics.Debug.WriteLine($"[Open push notification] {ex.GetType().Name}");
				}
			}
		}
		finally
		{
			_openingNotification = false;
		}
	}

	private async Task OpenPushAsync(string accountId, string server, NotificationAction action)
	{
		var services = IPlatformApplication.Current!.Services;
		var settings = services.GetRequiredService<AppSettings>();
		if (!PushNotificationPayload.IsForServer(server, settings.BaseUri))
		{
			return;
		}

		var sessions = services.GetRequiredService<IAuthSessionStore>();
		if (sessions.Current is null)
		{
			await services.GetRequiredService<AuthSessionManager>().RestoreAsync();
		}

		var session = sessions.Current;
		bool IsCurrentAccount() =>
			PushNotificationPayload.IsForAccount(accountId, sessions.Current, DateTimeOffset.UtcNow);

		if (!IsCurrentAccount())
		{
			return;
		}

		if (action.Target != NotificationTarget.Record)
		{
			await GoToAsync(action.Target == NotificationTarget.SyncCenter ? "//sync" : "//inbox");
			return;
		}

		var book = services.GetRequiredService<RecordBook>();
		await book.InitializeAsync();
		var entry = book.All.FirstOrDefault(item => item.Record.RecordId == action.EntityId);
		if (entry is null || !IsCurrentAccount())
		{
			return;
		}

		var principal = AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions);
		var target = settings.GetRelatedTarget(entry.Record.FormId) ?? settings.Target;
		if (!ReferenceEquals(session, sessions.Current) ||
			!PushNotificationPayload.CanOpenRecord(entry, principal, settings.BaseUri, target,
				settings.GrpcDevelopmentBaseAddress?.AbsoluteUri))
		{
			return;
		}

		var history = new RecordHistoryViewModel(services.GetRequiredService<IRecordHistoryStore>(), entry.Record.RecordId);
		var page = new RecordHistoryPage(history);
		page.RestrictToPushAccount(sessions, IsCurrentAccount);
		await Navigation.PushAsync(page);
	}
#endif
}
