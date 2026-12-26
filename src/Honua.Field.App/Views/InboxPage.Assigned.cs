// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Storage;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Tasks;

namespace Honua.Field.App.Views;

public partial class InboxPage
{
    private readonly AssignedWorkPilot? _pilot;
    private readonly PublishedInspectionPages? _inspections;
    private CancellationTokenSource? _assignedLoad;
    private bool _assignedVisible;

    protected override void OnDisappearing()
    {
        _assignedVisible = false;
        _sessions.Changed -= OnAssignedSessionChanged;
        _assignedLoad?.Cancel();
        base.OnDisappearing();
    }

    private void OnAssignedSessionChanged(object? sender, EventArgs e) =>
        Dispatcher.Dispatch(() => { if (_assignedVisible) ReloadAssigned(); });

    private async void ReloadAssigned(bool synchronize = false)
    {
        _assignedVisible = true;
        _assignedLoad?.Cancel();
        using var load = new CancellationTokenSource();
        _assignedLoad = load;
        var owner = _sessions.Current;
        var active = owner is not null && _pilot is not null && _inspections is not null;
        DemoAssignments.IsVisible = !active;
        AssignedRowsScroll.IsVisible = active;
        AssignedRows.IsVisible = active;
        AssignedRows.Clear();
        Title = active ? "Today" : "Inbox";
        try
        {
            if (!active)
                return;

            if (_settings.BaseUri != _pilot!.Server)
                throw new InvalidOperationException("Reopen Field for the selected deployment to see assigned work.");

            AddAction("Refresh assigned work", "AssignedRefresh", () =>
            {
                ReloadAssigned(true);
                return Task.CompletedTask;
            });
            string? syncError = null;
            if (synchronize)
            {
                try { await _pilot.SynchronizeAsync(IsConnected, load.Token); }
                catch (Exception ex) when (!load.IsCancellationRequested) { syncError = ex.Message; }
            }
            var snapshot = await _pilot.ReadAsync(owner!.UserId, load.Token);
            if (load.IsCancellationRequested || !ReferenceEquals(owner, _sessions.Current))
                return;
            if (syncError is not null)
                AssignedRows.Add(new Label { Text = syncError, AutomationId = "AssignedSyncError" });
            foreach (var task in snapshot.Tasks)
                ShowAssignedTask(owner, task, snapshot);
            if (snapshot.Tasks.Count == 0)
                AssignedRows.Add(new Label { Text = "No assigned work on this device." });
            foreach (var command in snapshot.Commands)
                AssignedRows.Add(new Label { Text = $"{command.TaskId}: {command.Status}", AutomationId = $"AssignedCommand-{command.CommandId:N}" });
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!load.IsCancellationRequested && ReferenceEquals(owner, _sessions.Current))
                AssignedRows.Add(new Label { Text = ex.Message });
        }
        finally
        {
            if (ReferenceEquals(load, _assignedLoad))
                _assignedLoad = null;
        }
    }

    private static bool IsConnected => Connectivity.Current.NetworkAccess == NetworkAccess.Internet;

    private void ShowAssignedTask(AuthSession owner, WorkTask task, AssignedWorkSnapshot snapshot)
    {
        var title = new Label { Text = task.Title, FontAttributes = FontAttributes.Bold };
        SemanticProperties.SetHeadingLevel(title, SemanticHeadingLevel.Level2);
        AssignedRows.Add(title);
        AssignedRows.Add(new Label { Text = $"{task.AssetId} · {task.Status}" });
        var pending = snapshot.Commands.Any(c => c.TaskId == task.TaskId && c.Status == AssignedCommandStatus.Pending);
        if (pending)
            return;
        if (task.PermittedActions?.Contains("start") == true)
            AddAction("Start work", $"AssignedStart-{task.TaskId:N}", async () =>
            {
                if (!ReferenceEquals(_sessions.Current, owner))
                    return;
                await _pilot!.QueueTransitionAsync(owner.UserId, task.TaskId, new WorkTaskTransitionRequest
                    { Action = "start", CommandId = Guid.NewGuid(), ExpectedVersion = task.Version });
                ReloadAssigned(true);
            }, $"Start work for {task.Title}, {task.AssetId}");
        if (task.Form is not null && task.PermittedActions?.Contains("complete") == true)
            AddAction("Open inspection", $"AssignedInspect-{task.TaskId:N}", async () =>
            {
                var package = await _pilot!.PrepareInspectionAsync(owner, task, IsConnected);
                if (!_assignedVisible || !ReferenceEquals(_sessions.Current, owner))
                    return;
                snapshot.AssetSummaries.TryGetValue(task.TaskId, out var summary);
                await Navigation.PushAsync(_inspections!.CreateAssigned(package, owner, task, summary?.Revision, _pilot));
            }, $"Open inspection for {task.Title}, {task.AssetId}");
    }

    private void AddAction(string text, string id, Func<Task> action, string? accessibleDescription = null)
    {
        var button = new Button { Text = text, AutomationId = id };
        if (!string.IsNullOrWhiteSpace(accessibleDescription))
            SemanticProperties.SetDescription(button, accessibleDescription);
        button.Clicked += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await action(); }
            catch (Exception ex) { if (_assignedVisible) await DisplayAlert("Assigned work", ex.Message, "OK"); }
            finally { button.IsEnabled = true; }
        };
        AssignedRows.Add(button);
    }
}
