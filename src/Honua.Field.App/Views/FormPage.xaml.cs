// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using Honua.Field.App.Capture;
using Honua.Field.App.Services;
using Honua.Field.Core.Ai;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field.Capture;
using Honua.Field.Core.Field.Related;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Forms;
using Honua.Field.Presentation.Platform;
using Honua.Field.Presentation.Sensors;
using Honua.Sdk.Field.Records;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Field.App.Views;

/// <summary>
/// Thin MAUI adapter for the dynamic form-capture screen. Form state lives in
/// <see cref="FormPageViewModel"/> and capture/media/location/AI orchestration lives in
/// <see cref="FormCaptureCoordinator"/> (unit-tested in <c>Honua.Field.Presentation.Tests</c>).
/// </summary>
public partial class FormPage : ContentPage
{
    private const string AnthropicApiKeyStorageKey = "anthropic_api_key";

    private readonly HttpClient _aiHttp;
    private readonly IRelatedRecordStore? _relatedStore;
    private readonly RecordBook? _book;
    private readonly Func<bool>? _locationScopeIsCurrent;
    private readonly FormCaptureCoordinator _coordinator;
    private readonly NfcTagScanViewModel _nfcScan;
    private CancellationTokenSource? _locationCaptureCts;
    private CancellationTokenSource? _nfcScanCts;

    /// <summary>Published inspection forms support offline location selection.</summary>
    public bool CanPickLocationOnMap => _locationScopeIsCurrent is not null;

    /// <summary>Whether the device exposes enabled NFC hardware for asset-tag prefill.</summary>
    public bool CanScanNfc => _nfcScan.IsSupported;

    private Func<string, OrdinaryReplayScope?>? _captureChildScope;

    /// <summary>Creates the page for a form view-model.</summary>
    public FormPage(
        FormPageViewModel viewModel,
        IHttpClientFactory httpClientFactory,
        IRelatedRecordStore? relatedStore = null,
        RecordBook? book = null,
        Func<bool>? locationScopeIsCurrent = null,
        FormCaptureCoordinator? coordinator = null,
        INfcTagReader? nfcTagReader = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _aiHttp = httpClientFactory.CreateClient(MauiProgram.AnthropicHttpClient);
        _relatedStore = relatedStore;
        _book = book;
        _locationScopeIsCurrent = locationScopeIsCurrent;
        _coordinator = coordinator ?? new FormCaptureCoordinator(
            new MauiFieldLocationService(),
            new MauiFieldMediaCaptureService(),
            new MauiFieldFilePickerService(),
            timingMark: static stage => CaptureTiming.Mark(stage));
        _nfcScan = new NfcTagScanViewModel(
            nfcTagReader ?? IPlatformApplication.Current?.Services.GetService<INfcTagReader>() ?? UnsupportedNfcTagReader.Instance);
        InitializeComponent();
#if IOS
        // Keep the floating Shell tab bar away from the editor actions. The
        // setting is scoped to this page, so the tabs return after navigation.
        Shell.SetTabBarIsVisible(this, false);
        SemanticProperties.SetDescription(ConditionPicker, "Observed asset condition (1–5)");
#endif
        BindingContext = viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (BindingContext is FormPageViewModel viewModel)
        {
            viewModel.ValidationFailed -= OnValidationFailed;
            viewModel.ValidationFailed += OnValidationFailed;
        }
    }

    protected override void OnDisappearing()
    {
        if (BindingContext is FormPageViewModel viewModel)
        {
            viewModel.ValidationFailed -= OnValidationFailed;
        }

        CancelLocationCapture();
        CancelNfcScan();
        base.OnDisappearing();
    }

    private static void AnnounceOnMainThread(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (MainThread.IsMainThread)
        {
            SemanticScreenReader.Default.Announce(message);
        }
        else
        {
            MainThread.BeginInvokeOnMainThread(() => SemanticScreenReader.Default.Announce(message));
        }
    }

    private static void OnValidationFailed(object? sender, string message) =>
        AnnounceOnMainThread(message);

    private void OnErrorSummaryTapped(object? sender, TappedEventArgs e)
    {
        if (BindingContext is FormPageViewModel viewModel)
        {
            viewModel.RequestValidationAnnouncement();
        }
    }

    private void OnInputEditorHandlerChanged(object? sender, EventArgs e)
    {
#if IOS
        // On iOS, VoiceOver drops the placeholder once a field has text, so bind
        // AccessibilityLabel (SemanticProperties.Description) to InputPrompt.
        // Android deliberately omits contentDescription on Entry/Picker so
        // EditText/MauiPicker preserves typed/selected text and exposes InputPrompt
        // via its native hint.
        if (sender is VisualElement { Handler: not null } editor)
        {
            editor.SetBinding(
                SemanticProperties.DescriptionProperty,
                new Microsoft.Maui.Controls.Binding(nameof(FieldViewModel.InputPrompt)));
        }
#endif
    }

    private void CancelNfcScan()
    {
        var cts = Interlocked.Exchange(ref _nfcScanCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelLocationCapture()
    {
        var cts = Interlocked.Exchange(ref _locationCaptureCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Queues the finished field-site inspection and its captured photo files together.</summary>
    internal void OnOrdinarySubmission(GeoServicesTarget target, IAuthSessionStore sessions,
        FieldGeoPoint? assignmentLocation = null, Func<FieldRecordEntry, Task>? onQueued = null,
        Func<string, GeoServicesTarget?>? relatedTarget = null, string? nativeBaseUrl = null)
    {
        var model = (FormPageViewModel)BindingContext;
        var book = _book ?? throw new InvalidOperationException("Ordinary inspections require an Outbox.");
        var notificationAccount = sessions.Current is { } original && !original.IsExpired(DateTimeOffset.UtcNow)
            ? original.VerifiedAccountId
            : null;

        OrdinaryReplayScope? CaptureScope(GeoServicesTarget captureTarget)
        {
            var current = sessions.Current;
            var scope = OrdinaryReplayScope.Capture(captureTarget, sessions, nativeBaseUrl);
            return scope is not null && notificationAccount is not null && current is not null
                && !current.IsExpired(DateTimeOffset.UtcNow) && current.VerifiedAccountId == notificationAccount
                && ReferenceEquals(current, sessions.Current)
                ? scope with { NotificationAccountId = notificationAccount }
                : scope;
        }

        _captureChildScope = formId => relatedTarget?.Invoke(formId) is { } childTarget
            ? CaptureScope(childTarget)
            : null;
        model.SubmitSucceeded += async (_, record) =>
        {
            if (!IsEnabled)
            {
                return;
            }

            IsEnabled = false;
            var saved = false;
            try
            {
                CaptureTiming.Mark("submission-started");
                record.Location ??= model.Session.VisibleFields.Select(field => field.Value)
                    .OfType<FieldGeoPoint>().FirstOrDefault() ?? assignmentLocation;
                // Location widgets supply the feature geometry rather than a layer attribute.
                foreach (var field in model.Session.Fields.Where(field => CaptureWidget.For(field.Field.Type) == CaptureWidgetKind.Location))
                {
                    record.Values.Remove(field.FieldId);
                }

                var replayScope = CaptureScope(target);
                var photos = new List<OrdinaryFeaturePhoto>();
                foreach (var media in model.Session.VisibleFields.SelectMany(field => field.Media))
                {
                    // Camera, gallery and annotation results already live in app-private storage.
                    // Persist only the generated basename so an iOS sandbox relocation is harmless.
                    var fileName = Path.GetFileName(media.LocalPath);
                    if (Path.GetDirectoryName(media.LocalPath) != CaptureFiles.MediaDirectory
                        || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(fileName), "N", out var fileId))
                    {
                        throw new InvalidDataException("The captured photo is missing its private file identity.");
                    }

                    await using var bytes = File.OpenRead(media.LocalPath);
                    var digest = Convert.ToHexString(await SHA256.HashDataAsync(bytes));
                    photos.Add(new OrdinaryFeaturePhoto(fileId, fileName, media.ContentType ?? "image/jpeg",
                        fileName, digest, target));
                }

                var entry = await book.AddSubmittedAsync(record, ordinaryPhotos: photos, ordinaryReplayScope: replayScope);
                saved = true;
                CaptureTiming.Mark("outbox-saved");
                if (Navigation.NavigationStack.LastOrDefault() == this)
                {
                    await Navigation.PopAsync();
                }

                AnnounceOnMainThread($"{model.Title} saved to Outbox, record {entry.Record.RecordId}.");

                if (onQueued is not null)
                {
                    await onQueued(entry);
                }
            }
            catch (Exception ex)
            {
                if (!saved)
                {
                    model.RestoreDraftAfterSaveFailure();
                    IsEnabled = true;
                }

                await DisplayAlert("Inspection", ex.Message, "OK");
            }
        };
    }

    private async void OnCaptureLocation(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: FieldViewModel field } button)
        {
            return;
        }

        var editor = button.Parent as VisualElement ?? button;
        editor.IsEnabled = false;
        using var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _locationCaptureCts, cts);
        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            var message = await _coordinator.CaptureLocationAsync(field, cts.Token);
            if (message is not null)
            {
                await DisplayAlert(message.Title, message.Message, "OK");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            await DisplayAlert(field.Label, $"Could not capture location: {ex.Message}", "OK");
        }
        finally
        {
            Interlocked.CompareExchange(ref _locationCaptureCts, null, cts);
            editor.IsEnabled = true;
        }
    }

    private async void OnPickLocation(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: FieldViewModel field } button ||
            _locationScopeIsCurrent is not { } scopeIsCurrent ||
            Handler?.MauiContext?.Services is not { } services)
        {
            return;
        }

        button.IsEnabled = false;
        try
        {
            if (!scopeIsCurrent())
            {
                await DisplayAlertAsync(field.Label, "Return to the original account and form to pick a location.", "OK");
                return;
            }

            var picker = services.GetRequiredService<GeometryCapturePage>();
            picker.ConfigureLocationPicker(field.Location, point => field.Value = point, scopeIsCurrent);
            await Navigation.PushAsync(picker);
        }
        catch (Exception ex)
        {
            await DisplayAlert(field.Label, $"Could not open map picker: {ex.Message}", "OK");
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async void OnCaptureMedia(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: FieldViewModel field })
        {
            return;
        }

        try
        {
            switch (field.Widget)
            {
                case CaptureWidgetKind.Photo:
                    await CapturePhotoAsync(field);
                    break;
                case CaptureWidgetKind.Video:
                    await CaptureVideoAsync(field);
                    break;
                case CaptureWidgetKind.Signature:
                    await CaptureInkAsync(field, "Signature");
                    break;
                case CaptureWidgetKind.Sketch:
                    await CaptureInkAsync(field, "Sketch");
                    break;
                case CaptureWidgetKind.Audio:
                    await CaptureAudioAsync(field);
                    break;
                case CaptureWidgetKind.File:
                    await _coordinator.PickFileAsync(field);
                    break;
                default:
                    await DisplayAlert(field.Label, $"{field.CaptureActionLabel} is not available yet.", "OK");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (FeatureNotSupportedException)
        {
            await DisplayAlert("Capture", "That capture type is not supported on this device.", "OK");
        }
        catch (PermissionException)
        {
            await DisplayAlert("Capture", "Permission to capture was denied.", "OK");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await DisplayAlert(field.Label, ex.Message, "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlert("Capture", $"Capture failed: {ex.Message}", "OK");
        }
    }

    private async void OnScanBarcode(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: FieldViewModel field })
        {
            return;
        }

        try
        {
            var action = await DisplayActionSheet("Scan barcode", "Cancel", null, "Scan with camera", "Choose image");
            var choice = action switch
            {
                "Scan with camera" => MediaSourceChoice.CaptureNew,
                "Choose image" => MediaSourceChoice.PickExisting,
                _ => MediaSourceChoice.Cancel,
            };

            var message = await _coordinator.ScanBarcodeAsync(
                field,
                choice,
                (path, _) => BarcodeDecoder.DecodeAsync(path));
            if (message is not null)
            {
                await DisplayAlert(message.Title, message.Message, "OK");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (FeatureNotSupportedException)
        {
            await DisplayAlert("Scan", "Image capture is not supported on this device.", "OK");
        }
        catch (PermissionException)
        {
            await DisplayAlert("Scan", "Permission was denied.", "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlert("Scan", $"Barcode scan failed: {ex.Message}", "OK");
        }
    }

    private async void OnManageRelatedRecords(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: FieldViewModel field }
            || BindingContext is not FormPageViewModel vm)
        {
            return;
        }

        try
        {
            var related = vm.Session.GetRelated(field.FieldId);
            var book = _book;
            var relatedVm = new RelatedRecordsViewModel(related, _relatedStore, prepareChildSave: book is null ? null : child =>
            {
                var scope = _captureChildScope?.Invoke(child.FormId);
                return ct => book.AddSubmittedAsync(child, ordinaryReplayScope: scope, cancellationToken: ct);
            });
            relatedVm.Changed += (_, _) => vm.RefreshFields();
            await Navigation.PushAsync(new RelatedRecordsPage(relatedVm));
        }
        catch (Exception ex)
        {
            await DisplayAlert(field.Label, $"Could not open related records: {ex.Message}", "OK");
        }
    }

    private async void OnAiFill(object? sender, EventArgs e)
    {
        if (BindingContext is not FormPageViewModel vm)
        {
            return;
        }

        try
        {
            var apiKey = await SecureStorage.Default.GetAsync(AnthropicApiKeyStorageKey);
            var message = await _coordinator.FillFromPhotoAsync(
                vm,
                apiKey,
                (path, key, form, ct) => new AnthropicPhotoToFieldsProvider(
                    _aiHttp, new AnthropicPhotoToFieldsOptions { ApiKey = key }).ExtractAsync(path, form, ct));
            if (message is not null)
            {
                await DisplayAlert(message.Title, message.Message, "OK");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            await DisplayAlert("AI fill", $"AI fill failed: {ex.Message}", "OK");
        }
    }

    private async Task CapturePhotoAsync(FieldViewModel field)
    {
        var action = await DisplayActionSheet("Add photo", "Cancel", null, "Take photo", "Choose from gallery");
        var choice = action switch
        {
            "Take photo" => MediaSourceChoice.CaptureNew,
            "Choose from gallery" => MediaSourceChoice.PickExisting,
            _ => MediaSourceChoice.Cancel,
        };

        await _coordinator.CapturePhotoAsync(
            field,
            choice,
            (path, _) => ImageCompressor.CompressAsync(path),
            promptAnnotateAsync: compressed => MainThread.InvokeOnMainThreadAsync<AnnotatedPhotoCapture?>(async () =>
            {
                if (!await DisplayAlert("Photo", "Add markup to this photo?", "Annotate", "Skip"))
                {
                    return null;
                }

                var annotated = await PhotoAnnotationPage.CaptureResultAsync(Navigation, compressed);
                return annotated is null ? null : new AnnotatedPhotoCapture(annotated.ImagePath, annotated.Overlay);
            }));
    }

    private async Task CaptureVideoAsync(FieldViewModel field)
    {
        var action = await DisplayActionSheet("Add video", "Cancel", null, "Record video", "Choose from gallery");
        var choice = action switch
        {
            "Record video" => MediaSourceChoice.CaptureNew,
            "Choose from gallery" => MediaSourceChoice.PickExisting,
            _ => MediaSourceChoice.Cancel,
        };

        await _coordinator.CaptureVideoAsync(field, choice);
    }

    private async Task CaptureInkAsync(FieldViewModel field, string title)
    {
        var path = await InkCapturePage.CaptureAsync(Navigation, title);
        if (path is not null)
        {
            await _coordinator.AttachInkAsync(field, path);
        }
    }

    private async Task CaptureAudioAsync(FieldViewModel field)
    {
        var result = await AudioRecorderPage.CaptureResultAsync(Navigation);
        if (result is not null)
        {
            await _coordinator.AttachAudioAsync(field, new RecordedAudioCapture(result.AudioPath, result.Duration));
        }
    }

    private async void OnAnnotateMediaItem(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: MediaAttachmentItemViewModel item }
            || BindingContext is not FormPageViewModel vm
            || FormCaptureCoordinator.FindFieldForAttachment(vm, item.AttachmentId) is not { } field)
        {
            return;
        }

        try
        {
            var sourcePath = item.Metadata?.OriginalLocalPath ?? item.LocalPath;
            if (!File.Exists(sourcePath))
            {
                await DisplayAlert("Markup", "The source image file could not be found.", "OK");
                return;
            }

            var result = await PhotoAnnotationPage.CaptureResultAsync(Navigation, sourcePath, item.AnnotationOverlay);
            if (result is null)
            {
                return;
            }

            var message = _coordinator.ApplyMediaAnnotation(
                vm,
                field,
                item,
                sourcePath,
                new AnnotatedPhotoCapture(result.ImagePath, result.Overlay));
            if (message is not null)
            {
                await DisplayAlert(message.Title, message.Message, "OK");
            }
        }
        catch (Exception ex)
        {
            await DisplayAlert(field.Label, $"Could not annotate image: {ex.Message}", "OK");
        }
    }

    private async void OnEditMediaCaption(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: MediaAttachmentItemViewModel item }
            || BindingContext is not FormPageViewModel vm
            || FormCaptureCoordinator.FindFieldForAttachment(vm, item.AttachmentId) is not { } field)
        {
            return;
        }

        try
        {
            var caption = await DisplayPromptAsync(
                "Media note",
                "Add or edit a caption for this attachment:",
                "Save",
                "Cancel",
                initialValue: item.Caption ?? string.Empty);
            if (caption is null)
            {
                return;
            }

            var message = FormCaptureCoordinator.UpdateMediaCaption(field, item.AttachmentId, caption);
            if (message is not null)
            {
                await DisplayAlert(message.Title, message.Message, "OK");
            }
        }
        catch (Exception ex)
        {
            await DisplayAlert(field.Label, $"Could not update caption: {ex.Message}", "OK");
        }
    }

    private async void OnRemoveMediaItem(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: MediaAttachmentItemViewModel item }
            || BindingContext is not FormPageViewModel vm
            || FormCaptureCoordinator.FindFieldForAttachment(vm, item.AttachmentId) is not { } field)
        {
            return;
        }

        try
        {
            if (!await DisplayAlert("Remove attachment", $"Remove {item.AccessibleName}?", "Remove", "Cancel"))
            {
                return;
            }

            _coordinator.RemoveMediaItem(vm, field, item);
            AnnounceOnMainThread($"{item.AccessibleName} removed.");
        }
        catch (Exception ex)
        {
            await DisplayAlert(field.Label, $"Could not remove attachment: {ex.Message}", "OK");
        }
    }

    private async void OnScanNfcTag(object? sender, EventArgs e)
    {
        if (BindingContext is not FormPageViewModel vm)
        {
            return;
        }

        CancelNfcScan();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _nfcScanCts = cts;
        try
        {
            var outcome = await _nfcScan.ScanAsync(vm.Session, cancellationToken: cts.Token);
            if (outcome.Succeeded)
            {
                vm.RefreshFields();
            }

            if (!outcome.Cancelled && !string.IsNullOrWhiteSpace(outcome.StatusMessage))
            {
                await DisplayAlert("NFC asset tag", outcome.StatusMessage, "OK");
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _nfcScanCts, null, cts);
        }
    }
}
