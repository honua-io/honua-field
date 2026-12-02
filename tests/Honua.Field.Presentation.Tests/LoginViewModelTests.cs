// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;
using Honua.Field.Presentation.Auth;

namespace Honua.Field.Presentation.Tests;

public class LoginViewModelTests
{
    private static AuthSession SampleSession() => new()
    {
        UserId = "user-1",
        DisplayName = "Sample User",
        AccessToken = "token-abc",
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
    };

    [Fact]
    public void Constructor_NullVerifier_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new LoginViewModel(null!));
    }

    [Theory]
    [InlineData("", "secret")]
    [InlineData("user", "")]
    [InlineData("", "")]
    [InlineData("   ", "   ")]
    public async Task LoginAsync_BlankCredentials_SetsErrorAndDoesNotCallVerifier(string username, string password)
    {
        var called = false;
        var vm = new LoginViewModel((_, _, _) =>
        {
            called = true;
            return Task.FromResult<AuthSession?>(SampleSession());
        })
        {
            Username = username,
            Password = password,
        };

        await vm.LoginAsync();

        Assert.False(called);
        Assert.Equal("Enter a username and password.", vm.ErrorMessage);
        Assert.False(vm.IsAuthenticated);
        Assert.Null(vm.Session);
    }

    [Fact]
    public async Task LoginAsync_SuccessfulVerifier_AuthenticatesAndRaisesEvent()
    {
        var expected = SampleSession();
        AuthSession? raised = null;
        var vm = new LoginViewModel((_, _, _) => Task.FromResult<AuthSession?>(expected))
        {
            Username = "user",
            Password = "secret",
        };
        vm.Authenticated += (_, session) => raised = session;

        await vm.LoginAsync();

        Assert.True(vm.IsAuthenticated);
        Assert.Same(expected, vm.Session);
        Assert.Same(expected, raised);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public void ResumeSession_ExposesRestoredIdentityWithoutRaisingSignInEvent_AndCanExpire()
    {
        var vm = new LoginViewModel((_, _, _) => throw new InvalidOperationException("Unexpected sign-in."));
        var raised = false;
        vm.Authenticated += (_, _) => raised = true;
        var restored = SampleSession();

        vm.ResumeSession(restored);

        Assert.True(vm.IsAuthenticated);
        Assert.Same(restored, vm.Session);
        Assert.False(raised);

        vm.NotifySessionExpired();

        Assert.False(vm.IsAuthenticated);
        Assert.Null(vm.Session);
        Assert.Equal("Your session expired. Please sign in again.", vm.ErrorMessage);
    }

    [Fact]
    public async Task NotifySessionExpired_AfterSignIn_ClearsStateAndPrompts()
    {
        var vm = new LoginViewModel((_, _, _) => Task.FromResult<AuthSession?>(SampleSession()))
        {
            Username = "user",
            Password = "secret",
        };
        await vm.LoginAsync();
        Assert.True(vm.IsAuthenticated);

        vm.NotifySessionExpired();

        Assert.False(vm.IsAuthenticated);
        Assert.Null(vm.Session);
        Assert.Equal("Your session expired. Please sign in again.", vm.ErrorMessage);
    }

    [Fact]
    public async Task LoginAsync_NullVerifier_SetsInvalidCredentialsError()
    {
        var vm = new LoginViewModel((_, _, _) => Task.FromResult<AuthSession?>(null))
        {
            Username = "user",
            Password = "wrong",
        };

        await vm.LoginAsync();

        Assert.Equal("Invalid username or password.", vm.ErrorMessage);
        Assert.False(vm.IsAuthenticated);
        Assert.Null(vm.Session);
    }

    [Fact]
    public async Task LoginAsync_VerifierThrows_ShowsGenericMessage_KeepsDetailForDiagnostics()
    {
        var vm = new LoginViewModel((_, _, _) => throw new InvalidOperationException("server unreachable"))
        {
            Username = "user",
            Password = "secret",
        };

        await vm.LoginAsync();

        // Raw transport detail is NOT surfaced to the user, only kept for diagnostics
        // (type-qualified so the log distinguishes a network fault from a parse/server error).
        Assert.Equal("Sign-in failed. Check your connection and try again.", vm.ErrorMessage);
        Assert.Equal("InvalidOperationException: server unreachable", vm.ErrorDetail);
        Assert.False(vm.IsAuthenticated);
        Assert.Null(vm.Session);
    }

    [Fact]
    public async Task LoginAsync_CapturesBusyState_TrueWhileVerifying()
    {
        bool busyDuring = false;
        LoginViewModel vm = null!;
        vm = new LoginViewModel((_, _, _) =>
        {
            busyDuring = vm.IsBusy;
            return Task.FromResult<AuthSession?>(SampleSession());
        })
        {
            Username = "user",
            Password = "secret",
        };

        await vm.LoginAsync();

        Assert.True(busyDuring);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task LoginCommand_CanExecute_FalseWhileBusy()
    {
        var tcs = new TaskCompletionSource<AuthSession?>();
        var vm = new LoginViewModel((_, _, _) => tcs.Task)
        {
            Username = "user",
            Password = "secret",
        };

        Assert.True(vm.LoginCommand.CanExecute(null));

        var pending = vm.LoginAsync();
        Assert.False(vm.LoginCommand.CanExecute(null));

        tcs.SetResult(SampleSession());
        await pending;
        Assert.False(vm.LoginCommand.CanExecute(null));
        Assert.True(vm.SignOutCommand.CanExecute(null));
    }

    [Fact]
    public async Task SignOut_ClearsCredentialsAndPreventsColdRestoreBeforeNextOperatorSignsIn()
    {
        var storage = new TestSessionPersistence();
        var live = new AuthSessionStore();
        var vm = AccountScreen(live, storage);
        await vm.LoginAsync();
        Assert.Same(live.Current, storage.Saved);
        Assert.Equal(string.Empty, vm.Password);
        Assert.Contains("operator-a", vm.SignedInText);

        await vm.SignOutAsync();
        Assert.Null(live.Current);
        Assert.Null(storage.Saved);
        Assert.Equal(string.Empty, vm.Username);
        Assert.Null(vm.SignedInText);
        Assert.True(vm.CanShowSignIn);

        var next = AccountScreen(new AuthSessionStore(), storage);
        await next.RestoreAsync();
        Assert.False(next.IsAuthenticated);
        next.Username = "operator-b";
        next.Password = "second";
        await next.LoginAsync();
        Assert.Equal("operator-b", storage.Saved?.UserId);
    }

    [Fact]
    public async Task FailedSignOut_RemovesLiveTokenAndRequiresRetryBeforeSwitch()
    {
        var storage = new TestSessionPersistence { FailClear = true };
        var live = new AuthSessionStore();
        var vm = AccountScreen(live, storage);
        await vm.LoginAsync();

        await vm.SignOutAsync();
        Assert.Null(live.Current);
        Assert.Null(vm.SignedInText);
        Assert.False(vm.LoginCommand.CanExecute(null));
        Assert.Equal("Retry sign out", vm.SignOutText);
        await vm.RestoreAsync();
        Assert.False(vm.IsAuthenticated);
        storage.FailClear = false;
        await vm.SignOutAsync();
        Assert.True(vm.LoginCommand.CanExecute(null));
        Assert.Null(storage.Saved);
    }

    [Fact]
    public async Task ReopenedAccountScreen_RetainsSignOutRetryAndProtectsPersistedAccount()
    {
        var storage = new TestSessionPersistence { FailClear = true };
        var live = new AuthSessionStore();
        var manager = new AuthSessionManager(live, storage);
        var first = AccountScreen(manager);
        await first.LoginAsync();
        await first.SignOutAsync();

        var reopened = AccountScreen(manager);
        await reopened.RestoreAsync();
        Assert.Equal("Retry sign out", reopened.SignOutText);
        Assert.False(reopened.LoginCommand.CanExecute(null));
        Assert.NotNull(reopened.ErrorMessage);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SignInAsync(SampleSession()));
        Assert.Equal("operator-a", storage.Saved?.UserId);
        Assert.Null(live.Current);

        storage.FailClear = false;
        await reopened.SignOutAsync();
        Assert.True(reopened.LoginCommand.CanExecute(null));
        reopened.Username = "operator-b";
        reopened.Password = "second";
        await reopened.LoginAsync();
        Assert.Equal("operator-b", storage.Saved?.UserId);
    }

    [Fact]
    public async Task FailedSignInPersistence_DoesNotExposeTokenToTransportOrReportSuccess()
    {
        var live = new AuthSessionStore();
        var vm = AccountScreen(live, new TestSessionPersistence { FailSave = true });
        await vm.LoginAsync();
        Assert.Null(live.Current);
        Assert.False(vm.IsAuthenticated);
        Assert.True(vm.CanShowSignIn);
        Assert.NotNull(vm.ErrorMessage);
    }

    private static LoginViewModel AccountScreen(AuthSessionStore live, ISessionPersistence storage) =>
        AccountScreen(new AuthSessionManager(live, storage));

    private static LoginViewModel AccountScreen(AuthSessionManager manager) =>
        new((name, _, _) => Task.FromResult<AuthSession?>(SampleSession() with { UserId = name, DisplayName = name }),
            manager) { Username = "operator-a", Password = "first" };

    private sealed class TestSessionPersistence : ISessionPersistence
    {
        public AuthSession? Saved { get; private set; }
        public bool FailClear { get; set; }
        public bool FailSave { get; init; }

        public Task<AuthSession?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Saved);

        public Task SaveAsync(AuthSession session, CancellationToken cancellationToken = default)
        {
            if (FailSave)
                throw new IOException();
            Saved = session;
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            if (FailClear)
                throw new IOException();
            Saved = null;
            return Task.CompletedTask;
        }
    }
}
