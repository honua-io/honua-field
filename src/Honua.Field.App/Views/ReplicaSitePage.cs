// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Sync;

namespace Honua.Field.App.Views;

/// <summary>A worker's local replica edit and the server's durable upload receipt.</summary>
internal sealed class ReplicaSitePage : ContentPage
{
    private readonly ReplicaSiteWorkspace _workspace;
    private readonly Func<bool> _matchesScope;
    private readonly Entry _objectId = new() { AutomationId = "ReplicaObjectIdEntry", Placeholder = "Object ID", Keyboard = Keyboard.Numeric };
    private readonly Entry _name = new() { AutomationId = "ReplicaSiteNameEntry", Placeholder = "Site name" };
    private readonly Button _open = new() { AutomationId = "ReplicaOpenButton", Text = "Open site" };
    private readonly Button _save = new() { AutomationId = "ReplicaSaveButton", Text = "Save on device" };
    private readonly Button _upload = new() { AutomationId = "ReplicaUploadButton", Text = "Upload edit" };
    private readonly Button _refresh = new() { Text = "Check for site changes" };
    private readonly Label _status = new() { AutomationId = "ReplicaStatus" };
    private readonly Label _baseline = new() { AutomationId = "ReplicaBaseline" };
    private readonly Label _receipt = new() { AutomationId = "ReplicaUploadId" };
    private readonly Label _conflict = new() { AutomationId = "ReplicaConflictId" };
    private readonly IAuthSessionStore _sessions;
    private IDispatcherTimer? _expiry;
    private CancellationTokenSource? _lifetime;
    private ReplicaSiteEdit? _edit;
    private bool _busy;

    internal ReplicaSitePage(ReplicaSiteWorkspace workspace, Func<bool> matchesScope, IAuthSessionStore sessions)
    {
        _sessions = sessions;
        _workspace = workspace;
        _matchesScope = matchesScope;
        Title = "Edit a replica site";
        Content = new ScrollView { Content = new VerticalStackLayout
        {
            Padding = 16, Spacing = 8, Children = { _objectId, _open, _baseline, _name, _save, _upload, _refresh, _status, _conflict, _receipt },
        } };
        _objectId.TextChanged += (_, _) => Display(null);
        _name.TextChanged += (_, _) => EnableActions();
        _open.Clicked += async (_, _) =>
        {
            if (long.TryParse(_objectId.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                await RunAsync(ct => _workspace.OpenSiteAsync(id, ct));
            else
                _status.Text = "Enter a positive object ID.";
        };
        _save.Clicked += async (_, _) =>
        {
            if (_edit is { } edit)
                await RunAsync(ct => _workspace.SaveAsync(edit, _name.Text, ct));
        };
        _upload.Clicked += async (_, _) =>
        {
            if (_edit is { } edit)
                await RunAsync(ct => _workspace.UploadAsync(edit, ct));
        };
        _refresh.Clicked += async (_, _) =>
        {
            if (_edit is { } edit)
                await RunAsync(ct => _workspace.RefreshSiteAsync(edit, ct));
        };
        Display(null);
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _lifetime = new CancellationTokenSource();
        _sessions.Changed += OnSessionChanged;
        _expiry = Dispatcher.CreateTimer();
        _expiry.IsRepeating = false;
        _expiry.Tick += OnSessionChanged;
        UpdateSession();
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Dispatcher.Dispatch(UpdateSession);

    private void UpdateSession()
    {
        if (_lifetime is null || _expiry is null)
            return;
        _expiry.Stop();
        if (!_matchesScope() || _sessions.Current is not { } session)
        {
            _lifetime.Cancel();
            _objectId.Text = string.Empty;
            Display(null);
            _status.Text = "Reconnect to the original layer and account to resume.";
            return;
        }
        if (_lifetime.IsCancellationRequested)
        {
            _lifetime.Dispose();
            _lifetime = new CancellationTokenSource();
            _busy = false;
        }
        var remaining = session.ExpiresAtUtc - DateTimeOffset.UtcNow;
        _expiry.Interval = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);
        _expiry.Start();
        EnableActions();
    }

    protected override void OnDisappearing()
    {
        _sessions.Changed -= OnSessionChanged;
        if (_expiry is { } expiry)
        {
            expiry.Stop();
            expiry.Tick -= OnSessionChanged;
            _expiry = null;
        }
        var lifetime = _lifetime;
        _lifetime = null;
        lifetime?.Cancel();
        lifetime?.Dispose();
        _busy = false;
        Display(null);
        base.OnDisappearing();
    }

    private async Task RunAsync(Func<CancellationToken, Task<ReplicaSiteEdit>> action)
    {
        if (_busy || _lifetime is not { } lifetime)
            return;
        _busy = true;
        EnableActions();
        try
        {
            if (!_matchesScope())
                throw new InvalidOperationException();
            var result = await action(lifetime.Token);
            if (lifetime == _lifetime && !lifetime.IsCancellationRequested && _matchesScope())
                Display(result);
        }
        catch (Exception ex)
        {
#if ANDROID
            LogFailure(ex);
#endif
            if (lifetime == _lifetime)
            {
                Display(null);
                _status.Text = !_matchesScope() ? "Reconnect to the original layer and account to resume."
                    : ex is ReplicaSiteRejectedException ? "Open the site again, shorten the site name, and save the edit."
                    : "Could not complete the operation. Open the site again to resume the saved edit.";
            }
        }
        finally
        {
            if (lifetime == _lifetime)
            {
                if (!_matchesScope())
                    Display(null);
                _busy = false;
                EnableActions();
            }
        }
    }

#if ANDROID
    private static void LogFailure(Exception ex)
    {
        // Retain error types and method names while keeping worker data out of device logs.
        var frames = System.Text.RegularExpressions.Regex.Matches(ex.StackTrace ?? "", @"(?m)^\s*at ([\w.`+<>]+)\s*\(")
            .Select(match => match.Groups[1].Value).Take(8);
        var status = ex is HttpRequestException { StatusCode: { } httpStatus } ? (int)httpStatus : 0;
        global::Android.Util.Log.Warn("FieldReplica",
            $"operation-error {ex.GetType().Name} {ex.InnerException?.GetType().Name} http={status} {string.Join(" ", frames)}");
    }
#endif

    private void Display(ReplicaSiteEdit? edit)
    {
        _edit = edit;
        _baseline.Text = edit is null ? string.Empty
            : FormattableString.Invariant($"Replica {edit.ReplicaId} · generation {edit.Generation}");
        _name.Text = edit?.SiteName ?? string.Empty;
        _conflict.Text = edit?.ConflictId ?? string.Empty;
        _receipt.Text = edit?.State is ReplicaSiteState.ReceiptExpired or ReplicaSiteState.BaselineChanged or ReplicaSiteState.ReceiptUnconfirmed
            ? $"Upload ID: {edit.UploadId}" : string.Empty;
        _status.Text = edit?.State switch
        {
            ReplicaSiteState.Removed => "Site removed on the server.",
            ReplicaSiteState.Held => "Held for operator review",
            ReplicaSiteState.ReceiptExpired => "The safe retry period has ended. Ask an operator to reconcile this upload ID with the saved edit.",
            ReplicaSiteState.StaleDraft => "The starting copy changed before upload. You can still edit and save this draft on this device.",
            ReplicaSiteState.BaselineChanged => "The replica generation changed. Ask an operator to reconcile this upload ID with the saved edit.",
            ReplicaSiteState.ReceiptUnconfirmed => "The retry was rejected. Ask an operator to verify the earlier upload using this ID.",
            ReplicaSiteState.Uploading => "Upload awaiting receipt. Retry to recover it.",
            _ => edit?.State.ToString() ?? string.Empty,
        };
        EnableActions();
    }

    private void EnableActions()
    {
        var active = !_busy && _lifetime is { IsCancellationRequested: false } && _matchesScope();
        _objectId.IsEnabled = _open.IsEnabled = active;
        _name.IsEnabled = active && _edit?.State is ReplicaSiteState.Ready or ReplicaSiteState.Saved or ReplicaSiteState.StaleDraft;
        _save.IsEnabled = _name.IsEnabled && !string.IsNullOrWhiteSpace(_name.Text);
        _upload.IsEnabled = active && _edit?.State is ReplicaSiteState.Saved or ReplicaSiteState.Uploading
            && string.Equals(_name.Text, _edit.SiteName, StringComparison.Ordinal);
        _refresh.Text = _edit?.State == ReplicaSiteState.Held ? "Check conflict status" : "Check for site changes";
        _refresh.IsVisible = active && _edit?.State is ReplicaSiteState.Applied or ReplicaSiteState.Removed or ReplicaSiteState.Held;
    }
}
