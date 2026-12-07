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
    private readonly IAuditSink _audit;
    private bool _syncRequested;
    private bool _pullRequested;
    private bool _hasHeldReplicaConflicts;
    private readonly Func<OrdinaryReplayScope, Task<ReplicaSiteWorkspace>>? _openReplica;

    public SyncPage(
        RecordBook book,
        PublishedOutboxReplay publishedReplay,
        OrdinaryRecordReplay ordinaryReplay,
        IAuthSessionStore sessions,
        IAuditSink audit,
        ILogger<SyncCenterViewModel>? logger = null,
        Func<OrdinaryReplayScope, Task<ReplicaSiteWorkspace>>? openReplica = null)
    {
        _publishedReplay = publishedReplay;
        _book = book ?? throw new ArgumentNullException(nameof(book));
        _ordinaryReplay = ordinaryReplay;
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _logger = logger;
        _openReplica = openReplica;
        InitializeComponent();
        ReplicaEditorButton.IsVisible = _openReplica is not null;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        var gateAcquired = false;
        try
        {
            await _book.InitializeAsync();
            await ForegroundSyncGate.Instance.WaitAsync();
            gateAcquired = true;
            if (!_syncRequested)
            {
                await RefreshHeldReplicaConflictStateAsync();
                BindViewModel();
            }
        }
        catch (Exception ex)
        {
            ResultLabel.Text = $"Could not load sync center: {ex.Message}";
        }
        finally
        {
            if (gateAcquired)
            {
                ForegroundSyncGate.Instance.Release();
            }
        }
    }

    private string CurrentAuditUserId() => _sessions.Current?.UserId ?? "(anonymous)";

    private SyncCenterViewModel BindViewModel()
    {
        OrdinaryReplayScope? pullScope = null;
        var vm = new SyncCenterViewModel(
            _book.All,
            new SyncCenterDependencies
            {
                Uploader = _ordinaryReplay.UploadAsync,
                Puller = ct =>
                {
                    pullScope = _ordinaryReplay.CapturePullScope();
                    return pullScope is { } scope
                        ? _ordinaryReplay.PullAsync(scope, ct)
                        : Task.FromResult(FeatureQueryResult.Fail("Sign in before pulling records."));
                },
                Form = SampleForms.FieldSite(),
                Persist = entry => _book.SaveAsync(entry),
                PersistBatch = entries => _book.SaveBatchAsync(entries),
                BatchUploader = _ordinaryReplay.UploadBatchAsync,
                Logger = _logger,
                ReplayPublished = (entry, ct) => _publishedReplay.ReplayAsync(entry, ct),
                CanDispatchOrdinaryAdd = HasNetworkAccess,
                ReplayOrdinaryPhotos = entry => HasNetworkAccess()
                    ? _ordinaryReplay.ReplayPhotosAsync(entry) : Task.FromResult(false),
                CanDispatchOrdinaryRecord = _ordinaryReplay.CanReplay,
                CheckpointOrdinaryAddsAtDispatch = true,
                PulledScope = () => pullScope is { } scope && _ordinaryReplay.MatchesPullScope(scope) ? scope : null,
                Audit = _audit,
                AuditUserId = CurrentAuditUserId,
            });
        BindingContext = vm;
        var command = new Command(
            async () => await RunSyncAsync(),
            () => !_syncRequested && (vm.SyncCommand.CanExecute(null) || _hasHeldReplicaConflicts));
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
        var gateAcquired = false;
        try
        {
            await ForegroundSyncGate.Instance.WaitAsync();
            gateAcquired = true;
            // The record book may have changed while another screen uploaded.
            var vm = BindViewModel();
            if (vm.SyncCommand.CanExecute(null))
            {
                await vm.SyncAsync();
            }

            await ReconcileHeldReplicaConflictsAsync();
            await RefreshHeldReplicaConflictStateAsync();
        }
        catch (Exception ex)
        {
            ResultLabel.Text = $"Sync failed: {ex.Message}";
        }
        finally
        {
            _syncRequested = false;
            (SyncButton.Command as Command)?.ChangeCanExecute();
            if (gateAcquired)
            {
                ForegroundSyncGate.Instance.Release();
            }
        }
    }

    private async void OnPull(object? sender, EventArgs e)
    {
        if (BindingContext is not SyncCenterViewModel || _syncRequested || _pullRequested)
        {
            return;
        }

        _pullRequested = true;
        PullMergeResult? result;
        var hasUnsavedPullConflicts = false;
        var gateAcquired = false;
        try
        {
            ResultLabel.Text = "Pulling from server…";
            await ForegroundSyncGate.Instance.WaitAsync();
            gateAcquired = true;
            if (BindingContext is not SyncCenterViewModel currentVm || _syncRequested || currentVm.IsPulling)
            {
                return;
            }

            result = await currentVm.PullAsync();
            hasUnsavedPullConflicts = currentVm.HasUnsavedPullConflicts;
        }
        catch (Exception ex)
        {
            ResultLabel.Text = $"Pull failed: {ex.Message}";
            return;
        }
        finally
        {
            _pullRequested = false;
            if (gateAcquired)
            {
                ForegroundSyncGate.Instance.Release();
            }
        }

        if (result is null)
        {
            ResultLabel.Text = "Pull failed (server unreachable?).";
            return;
        }

        ResultLabel.Text =
            $"Pulled: {result.NewRecords.Count} new · {result.Conflicts.Count} conflict(s) · {result.Unchanged.Count} unchanged.";

        if (hasUnsavedPullConflicts)
        {
            ResultLabel.Text = "Some conflicts could not be saved on this device. Pull again before restarting to keep the review available offline.";
            return;
        }

        if (result.Conflicts.Count > 0)
        {
            try
            {
                await OpenConflictReviewAsync();
            }
            catch (Exception ex)
            {
                ResultLabel.Text = $"Could not open conflict review: {ex.Message}";
            }
        }
    }

    private async void OnReviewConflicts(object? sender, EventArgs e)
    {
        try
        {
            await OpenConflictReviewAsync();
        }
        catch (Exception ex)
        {
            ResultLabel.Text = $"Could not open conflict review: {ex.Message}";
        }
    }

    private async Task OpenConflictReviewAsync()
    {
        if (BindingContext is SyncCenterViewModel { HasReviewableConflicts: true } vm)
        {
            await Navigation.PushAsync(new ConflictReviewPage(vm.Conflicts.ToList(), entry => _book.SaveAsync(entry)));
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

    private async Task RefreshHeldReplicaConflictStateAsync()
    {
        if (_openReplica is null || _ordinaryReplay.CaptureReplicaScope() is not { } scope)
        {
            _hasHeldReplicaConflicts = false;
            return;
        }

        try
        {
            var workspace = await _openReplica(scope);
            _hasHeldReplicaConflicts = _ordinaryReplay.MatchesReplicaScope(scope)
                && await workspace.HasHeldConflictsAsync();
        }
        catch (Exception)
        {
            _hasHeldReplicaConflicts = false;
        }
    }

    private async Task ReconcileHeldReplicaConflictsAsync()
    {
        if (_openReplica is null || !HasNetworkAccess() || _ordinaryReplay.CaptureReplicaScope() is not { } scope)
        {
            return;
        }

        try
        {
            var workspace = await _openReplica(scope);
            if (_ordinaryReplay.MatchesReplicaScope(scope))
            {
                var summary = await workspace.ReconcileHeldConflictsAsync();
                if (summary.ReopenedCount > 0)
                {
                    ResultLabel.Text = $"Reopened {summary.ReopenedCount} resolved replica site(s).";
                }
            }
        }
        catch (Exception)
        {
            // Keep held edits and conflict IDs intact when receipt lookup fails offline or transiently.
        }
    }

    private async void OnOpenDownloadScope(object? sender, EventArgs e)
    {
        if (_ordinaryReplay.CapturePullScope() is not { } scope)
        {
            ResultLabel.Text = "Sign in before selecting a download scope.";
            return;
        }

        try
        {
            await Navigation.PushAsync(new DownloadScopePage(_ordinaryReplay, scope));
        }
        catch (Exception ex)
        {
            ResultLabel.Text = $"Could not open download scope: {ex.Message}";
        }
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
