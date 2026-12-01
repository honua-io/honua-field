// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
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
    private readonly Button _refresh = new() { Text = "Download for another edit" };
    private readonly Label _status = new() { AutomationId = "ReplicaStatus" };
    private readonly Label _baseline = new() { AutomationId = "ReplicaBaseline" };
    private readonly Label _conflict = new() { AutomationId = "ReplicaConflictId" };
    private CancellationTokenSource? _lifetime;
    private ReplicaSiteEdit? _edit;
    private bool _busy;

    internal ReplicaSitePage(ReplicaSiteWorkspace workspace, Func<bool> matchesScope)
    {
        _workspace = workspace;
        _matchesScope = matchesScope;
        Title = "Edit a replica site";
        Content = new ScrollView { Content = new VerticalStackLayout
        {
            Padding = 16, Spacing = 8, Children = { _objectId, _open, _baseline, _name, _save, _upload, _refresh, _status, _conflict },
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
                await RunAsync(ct => _workspace.RefreshAppliedAsync(edit, ct));
        };
        Display(null);
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _lifetime = new CancellationTokenSource();
        EnableActions();
    }

    protected override void OnDisappearing()
    {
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
            if (lifetime == _lifetime && _matchesScope())
                Display(result);
        }
        catch (Exception)
        {
            if (lifetime == _lifetime)
            {
                Display(null);
                _status.Text = _matchesScope()
                    ? "Could not complete the operation. Open the site again to resume the saved edit."
                    : "Reconnect to the original layer and account to resume.";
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

    private void Display(ReplicaSiteEdit? edit)
    {
        _edit = edit;
        _baseline.Text = edit is null ? string.Empty
            : FormattableString.Invariant($"Replica {edit.ReplicaId} · generation {edit.Generation}");
        _name.Text = edit?.SiteName ?? string.Empty;
        _conflict.Text = edit?.ConflictId ?? string.Empty;
        _status.Text = edit?.State switch
        {
            ReplicaSiteState.Held => "Held for operator review",
            ReplicaSiteState.Uploading => "Upload awaiting receipt. Retry to recover it.",
            _ => edit?.State.ToString() ?? string.Empty,
        };
        EnableActions();
    }

    private void EnableActions()
    {
        var active = !_busy && _lifetime is not null && _matchesScope();
        _objectId.IsEnabled = _open.IsEnabled = active;
        _name.IsEnabled = active && _edit?.State is ReplicaSiteState.Ready or ReplicaSiteState.Saved;
        _save.IsEnabled = _name.IsEnabled && !string.IsNullOrWhiteSpace(_name.Text);
        _upload.IsEnabled = active && _edit?.State is ReplicaSiteState.Saved or ReplicaSiteState.Uploading
            && string.Equals(_name.Text, _edit.SiteName, StringComparison.Ordinal);
        _refresh.IsVisible = active && _edit?.State == ReplicaSiteState.Applied;
    }
}
