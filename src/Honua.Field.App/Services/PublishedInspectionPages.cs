// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Capture;
using Honua.Field.App.Views;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Field.Related;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Storage;
using Honua.Field.Presentation.Forms;
using Honua.Sdk.Field.Forms;
using PublishedFormSubmission = Honua.Field.Core.Forms.PublishedFormSubmission;

namespace Honua.Field.App.Services;

/// <summary>Opens new and resumed inspections with the same save and submit behavior.</summary>
public sealed class PublishedInspectionPages(AppSettings settings, RecordBook book,
    IHttpClientFactory clients, IRelatedRecordStore related, IAuthSessionStore sessions,
    FormCaptureCoordinator? formCoordinator = null)
{
    /// <summary>Captures the published inspection into the owning worker's assigned-work queue.</summary>
    public FormPage CreateAssigned(PublishedFormPackage package, AuthSession owner, Honua.Sdk.Field.Tasks.WorkTask task,
        long? summaryRevision, AssignedWorkPilot pilot)
    {
        var commandId = Guid.NewGuid();
        var session = package.CreateSession(commandId.ToString("N"));
        var model = new FormPageViewModel(session);
        var page = new FormPage(model, clients, related, book, () =>
            ReferenceEquals(sessions.Current, owner) && settings.BaseUri == pilot.Server,
            formCoordinator);
        if (task.Type == "inspection")
        {
            page.ConditionPicker.ItemsSource = new[] { "1", "2", "3", "4", "5" };
            page.InspectionRating.IsVisible = true;
        }
        var saving = false;
        var queued = false;
        model.SubmitSucceeded += async (_, _) =>
        {
            if (saving)
                return;

            saving = true;
            page.IsEnabled = false;
            try
            {
                if (!ReferenceEquals(sessions.Current, owner) || settings.BaseUri != pilot.Server)
                    throw new InvalidOperationException("Reopen the assignment in the account and deployment that supplied it.");

                if (!queued)
                {
                    var submission = PublishedFormSubmission.Capture(package, session, pilot.Server);
                    int? condition = page.ConditionPicker.SelectedIndex >= 0 ? page.ConditionPicker.SelectedIndex + 1 : null;
                    await AssignedInspectionCapture.QueueAsync(pilot, owner, task, summaryRevision, condition, submission, commandId);
                    queued = true;
                }
                await page.Navigation.PopAsync();
            }
            catch (Exception ex)
            {
                if (!queued)
                    model.RestoreDraftAfterSaveFailure();
                await page.DisplayAlert("Assigned inspection", ex.Message, "OK");
            }
            finally
            {
                saving = false;
                page.IsEnabled = true;
            }
        };
        return page;
    }

    /// <summary>Creates the inspection page using the selected published package.</summary>
    public FormPage Create(PublishedFormPackage package, FormSession session, Uri server, Action<string>? onSaved = null,
        bool isCorrection = false, string? draftPrincipal = null)
    {
        var principal = AuthHeaderHandler.CaptureReplayPrincipal(sessions);
        if ((isCorrection || draftPrincipal is not null) && principal != draftPrincipal)
        {
            throw new InvalidOperationException("Sign in with the account that captured this inspection before editing.");
        }

        var model = new FormPageViewModel(session, package.OfflineEnabled);
        var page = new FormPage(model, clients, related, book, () =>
            settings.BaseUri == server && settings.FormId == package.Definition.FormId
            && AuthHeaderHandler.CaptureReplayPrincipal(sessions) == principal,
            formCoordinator);
        var busy = false;
        PublishedFormSubmission? pending = null;
        string? attemptKey = null;

        async Task SaveAsync(Func<Task<string>> save)
        {
            if (busy)
            {
                return;
            }

            busy = true;
            page.IsEnabled = false;
            try
            {
                if (server != settings.BaseUri)
                {
                    model.RestoreDraftAfterSaveFailure();
                    throw new InvalidOperationException("Return to the server that supplied this form before saving.");
                }

                var message = await save();
                onSaved?.Invoke(message);
                await page.Navigation.PopAsync();
            }
            catch (Exception ex)
            {
                await page.DisplayAlert("Inspection", ex.Message, "OK");
            }
            finally
            {
                page.IsEnabled = true;
                busy = false;
            }
        }

        if (package.OfflineEnabled)
        {
            model.DraftSaved += async (_, record) => await SaveAsync(async () =>
            {
                var draft = PublishedFormDraft.Capture(package, session, server) with { ReplacesRejectedSubmission = isCorrection, ReplayPrincipal = principal };
                await book.SaveDraftAsync(record, draft);
                return "Draft saved. Open Records to continue.";
            });
        }

        model.SubmitSucceeded += async (_, record) => await SaveAsync(async () =>
        {
            if (package.OfflineEnabled)
            {
                try
                {
                    var snapshot = PublishedFormDraft.Capture(package, session, server) with { ReplayPrincipal = principal };
                    var key = isCorrection ? Guid.NewGuid().ToString("N") : null;
                    var submission = PublishedFormSubmission.Capture(package, session, server, idempotencyKey: key) with { ReplayPrincipal = principal };
                    await book.AddSubmittedAsync(record, submission, snapshot);
                }
                catch
                {
                    model.RestoreDraftAfterSaveFailure();
                    throw;
                }

                return "Saved to Outbox. Open Sync to upload.";
            }

            // If a response was lost, replay the identical request under the same idempotency key.
            pending ??= PublishedFormSubmission.Capture(package, session, server, idempotencyKey: attemptKey) with { ReplayPrincipal = principal };
            model.EditingEnabled = false;
            using var http = clients.CreateClient(pending.Files.Count > 0
                ? MauiProgram.UploadHttpClient
                : MauiProgram.ServerHttpClient);
            var receipt = await pending.ResolveMediaPaths(CaptureFiles.MediaDirectory).UploadForReplayAsync(http);
            if (!receipt.Success)
            {
                if (receipt.CanCorrectSubmission)
                {
                    pending = null;
                    attemptKey = Guid.NewGuid().ToString("N");
                    model.RestoreDraftAfterSaveFailure();
                    model.EditingEnabled = true;
                }

                throw new InvalidOperationException(receipt.Error);
            }

            return $"Submitted inspection {receipt.ObjectId}.";
        });

        return page;
    }
}
