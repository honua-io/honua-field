// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Sync;
using Microsoft.Extensions.Logging;

namespace Honua.Field.App.Views;

/// <summary>
/// The offline sync center: shows the Outbox/Sent/Failed counts and the pending
/// list, pushes the Outbox to the server, and pulls server features (surfacing
/// conflicts). Bound to the tested <see cref="SyncCenterViewModel"/>; transport
/// and state come from DI over the shared auth-aware client.
/// </summary>
public partial class SyncPage : ContentPage
{
    private readonly PublishedOutboxReplay _publishedReplay;
    private readonly RecordBook _book;
    private readonly OrdinaryRecordReplay _ordinaryReplay;
    private readonly ILogger<SyncCenterViewModel>? _logger;
    private readonly IAuthSessionStore _sessions;
    private bool _syncRequested;
    private readonly Func<OrdinaryReplayScope, Task<ReplicaSiteWorkspace>>? _openReplica;

    public SyncPage(
        RecordBook book,
        PublishedOutboxReplay publishedReplay,
        OrdinaryRecordReplay ordinaryReplay,
        IAuthSessionStore sessions,
        ILogger<SyncCenterViewModel>? logger = null,
        Func<OrdinaryReplayScope, Task<ReplicaSiteWorkspace>>? openReplica = null)
    {
        _publishedReplay = publishedReplay;
        _book = book ?? throw new ArgumentNullException(nameof(book));
        _ordinaryReplay = ordinaryReplay;
        _sessions = sessions;
        _logger = logger;
        _openReplica = openReplica;
        InitializeComponent();
        ReplicaEditorButton.IsVisible = _openReplica is not null;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _book.InitializeAsync();
        await ForegroundSyncGate.Instance.WaitAsync();
        try
        {
            if (!_syncRequested)
            {
                BindViewModel();
            }
        }
        finally
        {
            ForegroundSyncGate.Instance.Release();
        }
    }

    private SyncCenterViewModel BindViewModel()
    {
        OrdinaryReplayScope? pullScope = null;
        var vm = new SyncCenterViewModel(
            _book.All, _ordinaryReplay.UploadAsync,
            ct =>
            {
                pullScope = _ordinaryReplay.CapturePullScope();
                return pullScope is { } scope
                    ? _ordinaryReplay.PullAsync(scope, ct)
                    : Task.FromResult(FeatureQueryResult.Fail("Sign in before pulling records."));
            },
            SampleForms.FieldSite(), _book.SaveAsync,
            _ordinaryReplay.UploadBatchAsync,
            logger: _logger,
            replayPublished: (entry, ct) => _publishedReplay.ReplayAsync(entry, ct),
            canDispatchOrdinaryAdd: HasNetworkAccess,
            replayOrdinaryPhotos: entry => HasNetworkAccess()
                ? _ordinaryReplay.ReplayPhotosAsync(entry) : Task.FromResult(false),
            canDispatchOrdinaryRecord: _ordinaryReplay.CanReplay,
            checkpointOrdinaryAddsAtDispatch: true,
            pulledScope: () => pullScope is { } scope && _ordinaryReplay.MatchesPullScope(scope) ? scope : null);
        BindingContext = vm;
        var command = new Command(
            async () => await RunSyncAsync(),
            () => !_syncRequested && vm.SyncCommand.CanExecute(null));
        vm.SyncCommand.CanExecuteChanged += (_, _) => command.ChangeCanExecute();
        SyncButton.Command = command;
        return vm;
    }

    private static bool HasNetworkAccess() => Microsoft.Maui.Networking.Connectivity.Current.NetworkAccess
        != Microsoft.Maui.Networking.NetworkAccess.None;

    private async Task RunSyncAsync()
    {
        if (_syncRequested)
        {
            return;
        }

        _syncRequested = true;
        (SyncButton.Command as Command)?.ChangeCanExecute();
        await ForegroundSyncGate.Instance.WaitAsync();
        try
        {
            // The record book may have changed while another screen uploaded.
            var vm = BindViewModel();
            if (vm.SyncCommand.CanExecute(null))
            {
                await vm.SyncAsync();
            }
        }
        finally
        {
            _syncRequested = false;
            (SyncButton.Command as Command)?.ChangeCanExecute();
            ForegroundSyncGate.Instance.Release();
        }
    }

    private async void OnPull(object? sender, EventArgs e)
    {
        if (BindingContext is not SyncCenterViewModel vm)
        {
            return;
        }

        ResultLabel.Text = "Pulling from server…";
        var result = await vm.PullAsync();
        if (result is null)
        {
            ResultLabel.Text = "Pull failed (server unreachable?).";
            return;
        }

        ResultLabel.Text =
            $"Pulled: {result.NewRecords.Count} new · {result.Conflicts.Count} conflict(s) · {result.Unchanged.Count} unchanged.";

        if (vm.HasUnsavedPullConflicts)
        {
            ResultLabel.Text = "Some conflicts could not be saved on this device. Pull again before restarting to keep the review available offline.";
            return;
        }

        if (result.Conflicts.Count > 0)
        {
            await OpenConflictReviewAsync();
        }
    }

    private async void OnReviewConflicts(object? sender, EventArgs e) => await OpenConflictReviewAsync();

    private async Task OpenConflictReviewAsync()
    {
        if (BindingContext is SyncCenterViewModel { HasReviewableConflicts: true } vm)
        {
            await Navigation.PushAsync(new ConflictReviewPage(vm.Conflicts.ToList(), _book.SaveAsync));
        }
    }

    private async void OnOpenReplicaEditor(object? sender, EventArgs e)
    {
        if (_ordinaryReplay.CaptureReplicaScope() is not { } scope || _openReplica is null)
        {
            ResultLabel.Text = "Sign in before editing a replica site.";
            return;
        }
        try
        {
            var workspace = await _openReplica(scope);
            if (_ordinaryReplay.MatchesReplicaScope(scope))
                await Navigation.PushAsync(new ReplicaSitePage(workspace, () => _ordinaryReplay.MatchesReplicaScope(scope), _sessions));
        }
        catch (Exception)
        {
            ResultLabel.Text = "The encrypted replica workspace could not be opened.";
        }
    }

    private async void OnOpenDownloadScope(object? sender, EventArgs e)
    {
        if (_ordinaryReplay.CapturePullScope() is not { } scope)
        {
            ResultLabel.Text = "Sign in before selecting a download scope.";
            return;
        }

        await Navigation.PushAsync(new DownloadScopePage(_ordinaryReplay, scope));
    }

    private async void OnOpenPagedInboxPull(object? sender, EventArgs e)
    {
        const int pageSize = 100;
        if (_ordinaryReplay.CapturePullScope() is not { } scope)
        {
            ResultLabel.Text = "Sign in before pulling records.";
            return;
        }

        try
        {
            var download = await _ordinaryReplay.OpenDownloadAsync(scope);
            var form = SampleForms.FieldSite();
            var pagedVm = new PagedInboxPullViewModel(
                download,
                form,
                () => SyncCenterViewModel.IndexFeatureLayerRecords(_book.All, form.FormId, scope),
                (offset, ct) => _ordinaryReplay.PullInboxPageAsync(scope, download, offset, pageSize, ct));

            await Navigation.PushAsync(new PagedInboxPullPage(pagedVm));
        }
        catch (Exception ex)
        {
            ResultLabel.Text = ex.Message;
        }
    }
}
