// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Text;
using Honua.Field.App.Services;
using Honua.Field.App.Views;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Field.Related;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Forms;
using Honua.Sdk.Field.Forms;

namespace Honua.Field.App;

/// <summary>
/// Home screen. Starts a capture session over the active form, navigates to the
/// dynamic <see cref="FormPage"/>, and on submit pushes the record (and any
/// captured media) to the server via <see cref="GeoServicesFeatureSync"/> over the
/// shared, auth-aware HTTP client. Collaborators come from DI.
/// </summary>
public partial class MainPage : ContentPage
{
    private readonly AppSettings _settings;
    private readonly RecordBook _book;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly OrdinaryRecordReplay _ordinaryReplay;
    private readonly IAuthSessionStore _sessions;
    private readonly IRelatedRecordStore _relatedStore;

    private readonly PublishedInspectionPages _inspections;
    private readonly FormCaptureCoordinator _formCoordinator;
    private (Uri Server, string FormId, PublishedFormPackage Package)? _onlineForm;

    private static string CachePath(Uri server, string formId) => Path.Combine(FileSystem.AppDataDirectory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{server}\n{formId}"))) + ".form.json");

    public MainPage(
        AppSettings settings,
        RecordBook book,
        IHttpClientFactory httpClientFactory,
        OrdinaryRecordReplay ordinaryReplay,
        IAuthSessionStore sessions,
        IRelatedRecordStore relatedStore,
        PublishedInspectionPages inspections,
        FormCaptureCoordinator formCoordinator)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _book = book ?? throw new ArgumentNullException(nameof(book));
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _ordinaryReplay = ordinaryReplay;
        _sessions = sessions;
        _relatedStore = relatedStore ?? throw new ArgumentNullException(nameof(relatedStore));
        _inspections = inspections;
        _formCoordinator = formCoordinator ?? throw new ArgumentNullException(nameof(formCoordinator));
        InitializeComponent();
    }

    private async void OnNewInspectionClicked(object? sender, EventArgs e)
    {
        try
        {
            var server = _settings.BaseUri;
            var formId = _settings.FormId;
            var package = _onlineForm is { } online && online.Server == server && online.FormId == formId
                ? online.Package : PublishedFormPackage.LoadCached(formId, CachePath(server, formId));
            if (package is null)
            {
                StatusLabel.Text = "Download the published form before starting an inspection.";
                return;
            }

            var session = package.CreateSession(Guid.NewGuid().ToString("n"));
            await Navigation.PushAsync(_inspections.Create(package, session, server, message => StatusLabel.Text = message));
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Could not open inspection: {ex.Message}";
        }
    }

    private async void OnSampleInspectionClicked(object? sender, EventArgs e)
    {
        var session = SampleForms.CreateFieldSiteSession(Guid.NewGuid().ToString("n"));
        var viewModel = new FormPageViewModel(session);
        var page = new FormPage(viewModel, _httpClientFactory, _relatedStore, _book, coordinator: _formCoordinator);
        var target = _settings.Target;
        page.OnOrdinarySubmission(target, _sessions, onQueued: OnQueuedAsync, relatedTarget: _settings.GetRelatedTarget,
            nativeBaseUrl: _settings.GrpcDevelopmentBaseAddress?.AbsoluteUri);
        await Navigation.PushAsync(page);
    }

    private async void OnCaptureKitClicked(object? sender, EventArgs e)
    {
        var session = FormSession.CreateForNewRecord(SampleForms.CaptureKit(), Guid.NewGuid().ToString("n"));
        var viewModel = new FormPageViewModel(session);
        viewModel.SubmitSucceeded += (_, record) =>
            StatusLabel.Text = $"Capture kit: {record.Media.Count} attachment(s), asset tag “{record.Values.GetValueOrDefault("asset_tag")}”.";
        await Navigation.PushAsync(new FormPage(viewModel, _httpClientFactory, _relatedStore, _book, coordinator: _formCoordinator));
    }

    private async void OnSmartFormClicked(object? sender, EventArgs e)
    {
        var session = FormSession.CreateForNewRecord(SampleForms.SmartForm(), Guid.NewGuid().ToString("n"));
        var viewModel = new FormPageViewModel(session);
        viewModel.SubmitSucceeded += (_, record) =>
            StatusLabel.Text = $"Smart form submitted — total {record.Values.GetValueOrDefault("total")}.";
        await Navigation.PushAsync(new FormPage(viewModel, _httpClientFactory, _relatedStore, _book, coordinator: _formCoordinator));
    }

    private async void OnDownloadFormClicked(object? sender, EventArgs e)
    {
        StatusLabel.Text = "Downloading latest form…";
        try
        {
            using var http = _httpClientFactory.CreateClient(MauiProgram.ServerHttpClient);
            var server = http.BaseAddress ?? throw new InvalidOperationException("The form server is unavailable.");
            var formId = _settings.FormId;
            var form = await new FormPackageClient(http).DownloadPublishedAsync(formId, CachePath(server, formId));
            _onlineForm = form.OfflineEnabled ? null : (server, formId, form);
            StatusLabel.Text = $"Loaded {form.Definition.Name} (version {form.Version}).";
        }
        catch (Exception ex)
        {
            _onlineForm = null;
            StatusLabel.Text = $"Could not download form: {ex.Message}";
        }
    }

    private async Task OnQueuedAsync(FieldRecordEntry entry)
    {
        if (!await ForegroundSyncGate.Instance.WaitAsync(0))
        {
            StatusLabel.Text = "Saved to the Outbox. Open Sync to upload it.";
            return;
        }

        try
        {
            if (!entry.IsPendingUpload)
            {
                return;
            }

            if (Microsoft.Maui.Networking.Connectivity.Current.NetworkAccess == Microsoft.Maui.Networking.NetworkAccess.None)
            {
                StatusLabel.Text = "Saved to the Outbox. Sync when a network connection is available.";
                return;
            }

            StatusLabel.Text = "Submitting to server…";
            var result = await _ordinaryReplay.UploadAsync(entry, CancellationToken.None);
            if (result.ReplayBlocked)
            {
                StatusLabel.Text = $"Saved to the Outbox. {result.Error}";
                return;
            }

            var synced = entry.ApplyOrdinaryAddResult(result);
            if (!entry.RequiresServerVerification)
            {
                await _book.SaveAsync(entry);
            }

            if (synced)
            {
                if (entry.OrdinaryPhotos.Count > 0)
                {
                    await _ordinaryReplay.ReplayPhotosAsync(entry);
                    if (entry.OrdinaryPhotos.Any(photo => photo.State != OrdinaryPhotoState.Synced))
                    {
                        StatusLabel.Text = entry.LastError ?? "Feature saved. Open Sync to verify pending photos.";
                        return;
                    }
                }

                StatusLabel.Text = $"Synced to server — objectId {result.ObjectId}. See the Records tab.";
            }
            else
            {
                StatusLabel.Text = entry.LastError ?? "See the record in the Outbox.";
            }
        }
        catch (Exception ex)
        {
            StatusLabel.Text = entry.RequiresServerVerification
                ? $"Check the record in the Outbox before retrying. {ex.Message}"
                : $"Could not finish saving or uploading: {ex.Message}";
        }
        finally
        {
            ForegroundSyncGate.Instance.Release();
        }
    }
}
