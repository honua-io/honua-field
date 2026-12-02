// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Storage;
using Honua.Field.Presentation.Export;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Storage;

namespace Honua.Field.App.Views;

/// <summary>
/// The reporting + bulk-export screen (BACKLOG R1/R2). Shows the captured
/// record count and offers CSV / GeoJSON export and a per-record report for the
/// latest record. Export text is produced by the tested
/// <see cref="ExportViewModel"/> over the Core exporter/renderer; this page keeps
/// only the file-writing and native share-sheet glue.
/// </summary>
public partial class ExportPage : ContentPage
{
    private const string ExportSubdirectory = "exports";
    private static readonly TimeSpan StaleExportMaxAge = TimeSpan.FromMinutes(15);

    private readonly RecordBook _book;
    private readonly IDeviceAuthorization _authorization;
    private readonly IAuthSessionStore _sessionStore;
    private readonly IAuditSink _audit;
    private string? _lastExportPath;

    public ExportPage(
        RecordBook book,
        IDeviceAuthorization authorization,
        IAuthSessionStore sessionStore,
        IAuditSink audit)
    {
        _book = book ?? throw new ArgumentNullException(nameof(book));
        _authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        InitializeComponent();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        CleanupStaleExports();
        try
        {
            await _book.InitializeAsync();
            BindingContext = new ExportViewModel(
                SampleForms.FieldSite(),
                _book.All.Select(e => e.Record));
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Could not load records for export: {ex.Message}";
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        CleanupStaleExports();
    }

    private async void OnExportCsv(object? sender, EventArgs e)
        => await RunShareSafelyAsync(vm => vm.ExportCsv(), "csv", "text/csv", "CSV export", FieldPermission.ExportData);

    private async void OnExportGeoJson(object? sender, EventArgs e)
        => await RunShareSafelyAsync(vm => vm.ExportGeoJson(), "geojson", "application/geo+json", "GeoJSON export", FieldPermission.ExportData);

    private async void OnReportLatest(object? sender, EventArgs e)
        => await RunShareSafelyAsync(vm => vm.RenderLatestReport(), "md", "text/markdown", "Record report", FieldPermission.GenerateReports);

    private async Task RunShareSafelyAsync(
        Func<ExportViewModel, string> produce,
        string extension,
        string contentType,
        string title,
        FieldPermission requiredPermission)
    {
        try
        {
            await ShareTextAsync(produce, extension, contentType, title, requiredPermission);
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"{title} failed: {ex.Message}";
        }
    }

    private async Task ShareTextAsync(
        Func<ExportViewModel, string> produce,
        string extension,
        string contentType,
        string title,
        FieldPermission requiredPermission)
    {
        if (BindingContext is not ExportViewModel vm)
        {
            return;
        }

        var resource = requiredPermission == FieldPermission.GenerateReports
            ? vm.LatestRecord?.RecordId ?? vm.FileBaseName
            : vm.FileBaseName;

        try
        {
            await _authorization.RequireAsync(requiredPermission, resource);
        }
        catch (PermissionDeniedException)
        {
            StatusLabel.Text = $"Permission denied — {requiredPermission} is required for {title}.";
            return;
        }

        if (!vm.HasRecords)
        {
            StatusLabel.Text = "No records to export yet — capture one first.";
            return;
        }

        string? path = null;
        try
        {
            // Remove any prior export created on this page and expired leftovers before writing a new file.
            DeleteFileQuietly(_lastExportPath);
            _lastExportPath = null;
            CleanupStaleExports();

            var text = produce(vm);
            var exportDir = Path.Combine(FileSystem.CacheDirectory, ExportSubdirectory);
            Directory.CreateDirectory(exportDir);
            path = Path.Combine(exportDir, $"{vm.FileBaseName}-{Guid.NewGuid():N}.{extension}");
            await File.WriteAllTextAsync(path, text);

            await Share.Default.RequestAsync(new ShareFileRequest
            {
                Title = title,
                File = new ShareFile(path, contentType),
            });

            var recordCount = requiredPermission == FieldPermission.GenerateReports ? 1 : vm.RecordCount;
            await RecordAuditBestEffortAsync(() => _audit.DataExportedAsync(
                CurrentAuditUserId(),
                resource,
                $"format={extension};records={recordCount}"));

            // Retain only the active shared file briefly while the OS share target reads it;
            // the next export or page reappear cleans it up.
            _lastExportPath = path;
            StatusLabel.Text = $"{title} ready — {text.Length} characters shared.";
        }
        catch (Exception ex)
        {
            DeleteFileQuietly(path);
            StatusLabel.Text = $"{title} failed: {ex.Message}";
        }
    }

    private string CurrentAuditUserId() => _sessionStore.Current?.UserId ?? "(anonymous)";

    private static async Task RecordAuditBestEffortAsync(Func<Task> write)
    {
        try
        {
            await write();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"[ExportPage audit] {ex.GetType().Name}");
        }
    }

    private void CleanupStaleExports()
    {
        try
        {
            var exportDir = Path.Combine(FileSystem.CacheDirectory, ExportSubdirectory);
            if (!Directory.Exists(exportDir))
            {
                return;
            }

            var cutoff = DateTime.UtcNow - StaleExportMaxAge;
            foreach (var file in Directory.EnumerateFiles(exportDir))
            {
                if (string.Equals(file, _lastExportPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteFileQuietly(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
