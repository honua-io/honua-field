// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Storage;
using Honua.Field.Presentation.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Field.App;

public partial class App : Application
{
	private readonly LazyRecordStore _records;
	private readonly AuthSessionManager _auth;
	private readonly IAuthSessionStore _sessions;
	private readonly AssignedWorkPilot? _assignedWork;
	private readonly ILogger<App> _logger;
	private readonly ICrashDiagnosticsSink? _crashDiagnostics;

	public App(
		LazyRecordStore records,
		AuthSessionManager auth,
		IAuthSessionStore sessions,
		AssignedWorkPilot? assignedWork = null,
		ILogger<App>? logger = null,
		ICrashDiagnosticsSink? crashDiagnostics = null)
	{
		_records = records;
		_auth = auth;
		_sessions = sessions;
		_assignedWork = assignedWork;
		_logger = logger ?? NullLogger<App>.Instance;
		_crashDiagnostics = crashDiagnostics;
		InitializeComponent();

		// Release-safe safety net for unobserved background tasks and unhandled
		// domain exceptions: route to ILogger and the bounded local crash log
		// instead of Debug.WriteLine (which is compiled out in Release builds).
		TaskScheduler.UnobservedTaskException += (_, e) =>
		{
			RecordGlobalException("UnobservedTaskException", e.Exception, e.Exception, isTerminating: false);
			e.SetObserved();
		};
		AppDomain.CurrentDomain.UnhandledException += (_, e) =>
			RecordGlobalException("UnhandledException", e.ExceptionObject as Exception, e.ExceptionObject, e.IsTerminating);
	}

	private void RecordGlobalException(string source, Exception? exception, object? rawObject, bool isTerminating)
	{
		if (_crashDiagnostics is not null)
		{
			_crashDiagnostics.RecordException(source, exception, rawObject, isTerminating);
			return;
		}

		if (isTerminating)
		{
			_logger.LogCritical(exception, "Unhandled fatal exception from {Source}.", source);
		}
		else
		{
			_logger.LogError(exception, "Unhandled exception from {Source}.", source);
		}
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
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
			startup.Loaded -= OpenRecords;
			retry.IsVisible = false;
			message.Text = "Opening field data…";
			try
			{
				// SQLCipher key derivation and schema upgrades can take time on older devices.
				await Task.Run(() => _records.GetStoreAsync());
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Failed to open field database ({ExceptionType}).", ex.GetType().Name);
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
					_logger.LogWarning(ex, "Failed to restore assigned-work session ({ExceptionType}).", ex.GetType().Name);
				}
			}

			window.Page = new AppShell();
			if (_assignedWork is { } assignedWork)
			{
				ConnectAssignedWork(window, assignedWork);
			}
		}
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
				_logger.LogWarning(ex, "Assigned-work synchronization failed ({ExceptionType}).", ex.GetType().Name);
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
