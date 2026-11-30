// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_ANDROID_FCM
using Honua.Field.App.Views;
using Honua.Field.Core.Notifications;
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
			while (PushTapActivity.PendingAction is { } action)
			{
				PushTapActivity.PendingAction = null;
				var route = action.Target switch
				{
					NotificationTarget.Record => "//records",
					NotificationTarget.SyncCenter => "//sync",
					_ => "//inbox"
				};
				await GoToAsync(route);
				if (action.EntityId is { } id)
				{
					switch (CurrentPage)
					{
						case InboxPage inbox when action.Target == NotificationTarget.Assignment:
							inbox.ShowAssignment(id);
							break;
						case RecordsPage records when action.Target == NotificationTarget.Record:
							await records.ShowRecordAsync(id);
							break;
					}
				}
			}
		}
		finally
		{
			_openingNotification = false;
		}
	}
#endif
}
