// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Storage;

namespace Honua.Field.App;

public partial class App : Application
{
	private readonly LazyRecordStore _records;
	private readonly AuthSessionManager _auth;
	private readonly IAuthSessionStore _sessions;
	private readonly AssignedWorkPilot? _assignedWork;

	public App(LazyRecordStore records, AuthSessionManager auth, IAuthSessionStore sessions, AssignedWorkPilot? assignedWork = null)
	{
		_records = records;
		_auth = auth;
		_sessions = sessions;
		_assignedWork = assignedWork;
		InitializeComponent();

		// Safety net for fire-and-forget event handlers (async void) and background
		// tasks: surface otherwise-swallowed exceptions to the log instead of losing
		// them. A production build would route these to telemetry.
		TaskScheduler.UnobservedTaskException += (_, e) =>
		{
			Debug.WriteLine($"[Unobserved] {e.Exception}");
			e.SetObserved();
		};
		AppDomain.CurrentDomain.UnhandledException += (_, e) =>
			Debug.WriteLine($"[Unhandled] {e.ExceptionObject}");
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		var early = false;
#if ANDROID
		early = Android.Util.Log.IsLoggable("FieldEarlyStore", Android.Util.LogPriority.Debug);
#endif
		Mark(early ? "window-entry-early" : "window-entry-late");
		Task? opening = early ? OpenAsync() : null;
		var message = new Label { Text = "Opening field data…" };
		var retry = new Button { Text = "Retry", IsVisible = false };
		var startup = new ContentPage
		{
			Title = "Honua Field",
			Content = new VerticalStackLayout
			{
				Padding = 24,
				Spacing = 12,
				VerticalOptions = LayoutOptions.Center,
				Children = { message, retry },
			},
		};
		var window = new Window(startup);
		startup.Loaded += OpenRecords;
		retry.Clicked += OpenRecords;
		return window;

		async void OpenRecords(object? sender, EventArgs args)
		{
			Mark("loaded");
			startup.Loaded -= OpenRecords;
			retry.IsVisible = false;
			message.Text = "Opening field data…";
			try
			{
				// SQLCipher key derivation and schema upgrades can take time on older devices.
				await (opening ?? OpenAsync());
			}
			catch (Exception ex)
			{
				opening = null;
				Debug.WriteLine($"[Open field database] {ex.GetType().Name}");
				message.Text = ex is InvalidOperationException
					? ex.Message
					: "Field data could not be opened. Unlock the device and retry. If this persists, keep the app installed and contact your administrator.";
				retry.IsVisible = true;
				return;
			}

			if (_assignedWork is not null)
			{
				try
				{
					if (_sessions.Current is null)
					{
						await _auth.RestoreAsync();
					}
				}
				catch (Exception ex)
				{
					Debug.WriteLine($"[Restore assigned-work session] {ex.GetType().Name}");
				}
			}

			Mark("shell-start");
			window.Page = new AppShell();
			Mark("shell-installed");
			if (_assignedWork is { } assignedWork)
			{
				ConnectAssignedWork(window, assignedWork);
			}
		}
		Task OpenAsync() => Task.Run(async () =>
		{
			Mark("store-start");
			await _records.GetStoreAsync().ConfigureAwait(false);
			Mark("store-ready");
		});
	}

	[Conditional("ANDROID")]
	private static void Mark(string stage)
	{
#if ANDROID
		Android.Util.Log.Info("FieldStartupStage", stage);
#endif
	}

	private void ConnectAssignedWork(Window window, AssignedWorkPilot assignedWork)
	{
		var lifecycle = new CancellationTokenSource();
		var token = lifecycle.Token;
		_sessions.Changed += Synchronize;
		Connectivity.Current.ConnectivityChanged += Synchronize;
		window.Resumed += Synchronize;
		window.Destroying += Detach;
		Synchronize(null, EventArgs.Empty);

		async void Synchronize(object? sender, EventArgs args)
		{
			try
			{
				await assignedWork.SynchronizeAsync(Connectivity.Current.NetworkAccess == NetworkAccess.Internet, token);
			}
			catch (OperationCanceledException)
			{
				// A session change or window teardown canceled this attempt.
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"[Assigned-work sync] {ex.GetType().Name}");
			}
		}

		void Detach(object? sender, EventArgs args)
		{
			_sessions.Changed -= Synchronize;
			Connectivity.Current.ConnectivityChanged -= Synchronize;
			window.Resumed -= Synchronize;
			window.Destroying -= Detach;
			lifecycle.Cancel();
			lifecycle.Dispose();
		}
	}

}
