// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Field.Presentation.Auth;
#if HONUA_ANDROID_FCM
using Microsoft.Maui.ApplicationModel.DataTransfer;
#endif

namespace Honua.Field.App.Views;

/// <summary>
/// Sign-in page. A thin host: credential checking lives in the unit-tested
/// <see cref="ServerCredentialVerifier"/> (wired into the tested
/// <see cref="LoginViewModel"/>); on success the resulting <see cref="AuthSession"/>
/// is handed to the <see cref="AuthSessionManager"/>, which makes it live in the
/// shared <see cref="IAuthSessionStore"/> (so every sync/upload request carries the
/// token) and persists it to secure storage so it resumes across restarts. The
/// manager's <see cref="AuthSessionManager.SessionExpired"/> event drives a graceful
/// re-sign-in prompt instead of a silent failure.
/// </summary>
public partial class LoginPage : ContentPage
{
    private readonly AuthSessionManager _manager;

    private readonly IAuthSessionStore _sessions;
    private readonly LoginViewModel _viewModel;

    public LoginPage(AuthSessionManager manager, IAuthSessionStore sessions, IHttpClientFactory httpClientFactory)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _sessions = sessions;
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        InitializeComponent();
#if HONUA_ANDROID_FCM
        PushEnrollmentButton.IsVisible = true;
#endif

        // Exchange credentials for a short-lived bearer token at the server's token
        // endpoint; the AuthHeaderHandler then presents that token (not the password).
        var http = httpClientFactory.CreateClient(MauiProgram.TokenHttpClient);
        var verifier = new ServerCredentialVerifier(http, verifyAccount: true);

        _viewModel = new LoginViewModel(verifier.VerifyAsync, manager);
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _manager.SessionExpired += OnSessionExpired;
        _ = _viewModel.RestoreAsync();
    }

    protected override void OnDisappearing()
    {
        _manager.SessionExpired -= OnSessionExpired;
        base.OnDisappearing();
    }

    private void OnSessionExpired(object? sender, EventArgs e)
    {
        Dispatcher.Dispatch(() =>
        {
            if (_sessions.Current is null)
            {
                _viewModel.NotifySessionExpired();
            }
        });
    }

    private async void OnSharePushToken(object? sender, EventArgs e)
    {
#if HONUA_ANDROID_FCM
        PushEnrollmentButton.IsEnabled = false;
        try
        {
            var session = _sessions.Current;
            if (session is null || string.IsNullOrWhiteSpace(session.VerifiedAccountId) || session.IsExpired(DateTimeOffset.UtcNow))
            {
                await DisplayAlertAsync("Field updates", "Sign in with a verified server account to enroll this device.", "OK");
                return;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                await Permissions.RequestAsync<Permissions.PostNotifications>() != PermissionStatus.Granted)
            {
                await DisplayAlertAsync("Field updates", "Allow notifications in Android settings to receive Field updates.", "OK");
                return;
            }

            var token = await PushRegistration.GetTokenAsync();
            if (!ReferenceEquals(session, _sessions.Current) || session.IsExpired(DateTimeOffset.UtcNow))
            {
                return;
            }

            // Use the OS share sheet rather than writing the device registration token to the
            // system clipboard, where other apps and clipboard history could read it.
            await Share.Default.RequestAsync(new ShareTextRequest
            {
                Title = "Field push registration",
                Text = $"Account: {session.VerifiedAccountId}\nToken: {token}",
            });
            await DisplayAlertAsync("Field updates", $"Share this registration token privately with your push administrator for account {session.VerifiedAccountId}.", "OK");
        }
        catch (Exception)
        {
            await DisplayAlertAsync("Field updates", "Registration is unavailable. Check your connection and Google Play services, then try again.", "OK");
        }
        finally
        {
            PushEnrollmentButton.IsEnabled = true;
        }
#else
        await Task.CompletedTask;
#endif
    }
}
