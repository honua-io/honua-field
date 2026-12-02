// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Input;
using Honua.Field.Core.Enterprise;
using Honua.Field.Presentation.Mvvm;

namespace Honua.Field.Presentation.Auth;

/// <summary>
/// Verifies a username/password against the server and returns the resulting
/// session. Injected so the login view-model is testable without a real
/// transport; the app implements this over its HTTP client.
/// </summary>
/// <param name="username">Entered username.</param>
/// <param name="password">Entered password.</param>
/// <param name="cancellationToken">Cancellation token.</param>
/// <returns>The authenticated session on success, or <see langword="null"/> when the credentials are rejected.</returns>
public delegate Task<AuthSession?> CredentialVerifier(string username, string password, CancellationToken cancellationToken);

/// <summary>
/// View-model for the sign-in screen. Binds the username/password fields and a
/// login command, drives a busy state during verification, surfaces validation
/// and error messages, and raises <see cref="Authenticated"/> with the resulting
/// <see cref="AuthSession"/> so the host can navigate on and store the token for
/// the sync transport.
/// </summary>
public sealed class LoginViewModel : ObservableObject
{
    private readonly CredentialVerifier _verifier;
    private readonly RelayCommand _loginCommand;
    private string _username = string.Empty;
    private string _password = string.Empty;
    private bool _isBusy;
    private string? _errorMessage;
    private readonly AuthSessionManager? _manager;
    private const string SignOutRetryMessage = "Sign-out could not finish. Retry before handing over this device.";
    private bool _retrySignOut;
    private bool RetryNeeded => _retrySignOut || _manager?.RequiresSignOutRetry == true;
    private AuthSession? _session;

    /// <summary>Creates the login view-model over a credential verifier.</summary>
    /// <param name="verifier">Checks credentials against the server.</param>
    public LoginViewModel(CredentialVerifier verifier) : this(verifier, null)
    {
    }

    /// <summary>Creates a login screen backed by the shared session manager.</summary>
    public LoginViewModel(CredentialVerifier verifier, AuthSessionManager? manager)
    {
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _manager = manager;
        _loginCommand = new RelayCommand(() => _ = LoginAsync(), () => !IsBusy && CanShowSignIn);
        SignOutCommand = new RelayCommand(() => _ = SignOutAsync(), () => !IsBusy && CanShowSignOut);
    }

    /// <summary>Raised once a session is successfully established.</summary>
    public event EventHandler<AuthSession>? Authenticated;

    /// <summary>The entered username.</summary>
    public string Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    /// <summary>The entered password.</summary>
    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }

    /// <summary>Whether a sign-in attempt is in progress.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshAccountControls();
            }
        }
    }

    /// <summary>Validation or error message to show, or <see langword="null"/> when clear.</summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    /// <summary>Diagnostic detail of the last failure (for logging), not shown to the user.</summary>
    public string? ErrorDetail { get; private set; }

    /// <summary>Whether a session has been established.</summary>
    public bool IsAuthenticated => Session is not null;

    /// <summary>Shows credential entry when the device is ready for a new operator.</summary>
    public bool CanShowSignIn => !CanShowSignOut;

    /// <summary>Shows sign-out while an account or a pending removal exists.</summary>
    public bool CanShowSignOut => IsAuthenticated || RetryNeeded;

    /// <summary>The action available for the current sign-out state.</summary>
    public string SignOutText => (RetryNeeded, IsBusy) switch
    {
        (true, true) => "Signing out…",
        (true, false) => "Retry sign out",
        _ => "Sign out",
    };

    /// <summary>The name of the current operator shown on the Account screen.</summary>
    public string? SignedInText => Session is { } session
        ? $"Signed in as {session.DisplayName ?? session.UserId}. Sync uses your account."
        : null;

    /// <summary>The authenticated session once sign-in succeeds.</summary>
    public AuthSession? Session
    {
        get => _session;
        private set => SetProperty(ref _session, value);
    }

    /// <summary>Verifies the entered credentials.</summary>
    public ICommand LoginCommand => _loginCommand;

    /// <summary>Removes the current account from this device.</summary>
    public RelayCommand SignOutCommand { get; }

    private void RefreshAccountControls()
    {
        OnPropertyChanged(nameof(IsAuthenticated));
        OnPropertyChanged(nameof(CanShowSignIn));
        OnPropertyChanged(nameof(CanShowSignOut));
        OnPropertyChanged(nameof(SignOutText));
        OnPropertyChanged(nameof(SignedInText));
        _loginCommand.RaiseCanExecuteChanged();
        SignOutCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Restores the securely persisted account when the screen opens.</summary>
    public async Task RestoreAsync()
    {
        if (IsBusy || _manager is null)
        {
            return;
        }
        if (_manager.RequiresSignOutRetry)
        {
            Session = null;
            ErrorMessage = SignOutRetryMessage;
            RefreshAccountControls();
            return;
        }
        if (_retrySignOut)
        {
            return;
        }
        IsBusy = true;
        try
        {
            var restored = await _manager.RestoreAsync();
            if (restored is not null)
            {
                ResumeSession(restored);
            }
            else if (Session is not null)
            {
                NotifySessionExpired();
            }
        }
        catch (Exception ex)
        {
            Session = null;
            _retrySignOut = true;
            ErrorDetail = ex.GetType().Name;
            ErrorMessage = "The saved account could not be opened. Sign out to clear it.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Displays a session already restored by the session manager.</summary>
    public void ResumeSession(AuthSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Session = session;
        _retrySignOut = false;
        Password = string.Empty;
        RefreshAccountControls();
        ErrorMessage = null;
        ErrorDetail = null;
    }

    /// <summary>
    /// Surfaces a graceful "your session expired — sign in again" prompt after the
    /// lifecycle could not refresh a lapsed session. Clears the authenticated state
    /// so the sign-in fields are usable again, rather than failing silently.
    /// </summary>
    public void NotifySessionExpired()
    {
        Session = null;
        Username = string.Empty;
        Password = string.Empty;
        RefreshAccountControls();
        ErrorMessage = "Your session expired. Please sign in again.";
    }

    /// <summary>
    /// Runs a sign-in attempt: validates the fields, calls the verifier, and on
    /// success sets <see cref="Session"/>/<see cref="IsAuthenticated"/> and raises
    /// <see cref="Authenticated"/>. Failures and exceptions surface via
    /// <see cref="ErrorMessage"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task LoginAsync(CancellationToken cancellationToken = default)
    {
        if (!LoginCommand.CanExecute(null))
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = "Enter a username and password.";
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var session = await _verifier(Username, Password, cancellationToken);
            if (session is not null)
            {
                if (_manager is not null)
                {
                    await _manager.SignInAsync(session, cancellationToken);
                }
                ResumeSession(session);
                Authenticated?.Invoke(this, session);
            }
            else
            {
                ErrorMessage = "Invalid username or password.";
            }
        }
        catch (Exception ex)
        {
            // Don't surface raw server/transport detail to the UI; keep it in-memory for
            // diagnostics. The DEBUG log is deliberately limited to the exception TYPE —
            // never the message or stack — so a server-returned string can't reach any
            // log sink. (Credentials are never in scope here: the password is only ever
            // sent to the token endpoint and is not part of any exception this catches.)
            ErrorDetail = $"{ex.GetType().Name}: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[honua-login] sign-in failed: {ex.GetType().FullName}");
            ErrorMessage = "Sign-in failed. Check your connection and try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Clears credentials on this device before offering sign-in to another operator.</summary>
    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        if (!SignOutCommand.CanExecute(null))
        {
            return;
        }
        IsBusy = true;
        _retrySignOut = true;
        Username = string.Empty;
        Password = string.Empty;
        Session = null;
        ErrorMessage = null;
        ErrorDetail = null;
        RefreshAccountControls();
        try
        {
            if (_manager is not null)
            {
                await _manager.SignOutAsync(cancellationToken);
            }
            _retrySignOut = false;
        }
        catch (Exception ex)
        {
            ErrorDetail = ex.GetType().Name;
            ErrorMessage = SignOutRetryMessage;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
