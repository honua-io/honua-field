// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using Honua.Field.App.Services;
using Honua.Field.Core.Records;
using Honua.Field.Core.Sync;

namespace Honua.Field.App.Views;

internal sealed class DownloadScopePage : ContentPage
{
    private const int PageSize = 25;
    private readonly OrdinaryRecordReplay _replay;
    private readonly OrdinaryReplayScope _identity;
    private readonly Switch _enabled = new() { AutomationId = "ScopeLayerEnabled" };
    private readonly Entry[] _bounds = new[] { "MinLatitude", "MinLongitude", "MaxLatitude", "MaxLongitude" }
        .Select(name => new Entry { AutomationId = "Scope" + name, Keyboard = Keyboard.Text }).ToArray();
    private readonly Button _save = new() { Text = "Save download scope", AutomationId = "ScopeSaveButton" };
    private readonly Label _status = new() { AutomationId = "ScopeStatus" };
    private readonly Label _cacheStatus = new() { AutomationId = "ScopeCacheStatus", FontAttributes = FontAttributes.Bold };
    private readonly VerticalStackLayout _rows = new() { AutomationId = "ScopeCachedRecords", Spacing = 10 };
    private readonly Button _more = new() { Text = "Load more", IsVisible = false };
    private CancellationTokenSource? _lifetime;
    private ScopedLayerDownload? _download;
    private long? _lastId;

    public DownloadScopePage(OrdinaryRecordReplay replay, OrdinaryReplayScope identity)
    {
        _replay = replay;
        _identity = identity;
        Title = "Download scope";
        var layout = new VerticalStackLayout { Padding = 16, Spacing = 8 };
        layout.Add(new Label { Text = $"{identity.Target.ServiceId} · Layer {identity.Target.LayerId}", FontAttributes = FontAttributes.Bold });
        var enabledRow = new HorizontalStackLayout { Spacing = 12 };
        enabledRow.Add(new Label { Text = "Download this layer", VerticalOptions = LayoutOptions.Center });
        enabledRow.Add(_enabled);
        layout.Add(enabledRow);
        layout.Add(new Label { Text = "Leave all four bounds blank to download the whole layer." });
        string[] names = ["South latitude", "West longitude", "North latitude", "East longitude"];
        for (var i = 0; i < names.Length; i++)
        {
            layout.Add(new Label { Text = names[i] });
            SemanticProperties.SetDescription(_bounds[i], names[i]);
            layout.Add(_bounds[i]);
        }
        layout.Add(_save);
        layout.Add(_status);
        layout.Add(_cacheStatus);
        layout.Add(_rows);
        layout.Add(_more);
        Content = new ScrollView { Content = layout };
        _save.Clicked += async (_, _) => await RunAsync(async ct =>
        {
            if (_download is null) return;
            await _download.SaveSelectionAsync(_enabled.IsToggled, ReadArea(), ct);
            await ShowRowsAsync(true, ct);
            _status.Text = "Download scope saved.";
        });
        _more.Clicked += async (_, _) => await RunAsync(ct => ShowRowsAsync(false, ct));
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _lifetime = new CancellationTokenSource();
        await RunAsync(async ct =>
        {
            var download = await _replay.OpenDownloadAsync(_identity, ct);
            EnsureCurrent(ct);
            _download = download;
            _enabled.IsToggled = download.Selection.Enabled;
            var area = download.Selection.Areas.FirstOrDefault();
            double?[] values = [area?.MinLatitude, area?.MinLongitude, area?.MaxLatitude, area?.MaxLongitude];
            for (var i = 0; i < _bounds.Length; i++)
                _bounds[i].Text = values[i]?.ToString("R", CultureInfo.InvariantCulture);
            await ShowRowsAsync(true, ct);
        });
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _download = null;
        _rows.Clear();
        _cacheStatus.Text = _status.Text = string.Empty;
    }

    private SyncAreaBounds? ReadArea()
    {
        if (_bounds.All(entry => string.IsNullOrWhiteSpace(entry.Text))) return null;
        var values = new double[4];
        for (var i = 0; i < values.Length; i++)
            if (!double.TryParse(_bounds[i].Text, NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                throw new ArgumentException("Enter all four bounds as decimal degrees.");
        return new(values[0], values[1], values[2], values[3]);
    }

    private async Task ShowRowsAsync(bool reset, CancellationToken ct)
    {
        if (_download is null) return;
        var rows = await _download.ReadFeaturesAsync(reset ? null : _lastId, PageSize + 1, ct);
        EnsureCurrent(ct);
        if (reset) _rows.Clear();
        foreach (var row in rows.Take(PageSize))
        {
            _rows.Add(new Label { Text = $"Object ID {row.ObjectId}", FontAttributes = FontAttributes.Bold });
            using var attributes = JsonDocument.Parse(row.Attributes);
            foreach (var property in attributes.RootElement.EnumerateObject())
                _rows.Add(new Label { Text = $"{property.Name}  {property.Value}" });
            if (row.Latitude.HasValue && row.Longitude.HasValue &&
                attributes.RootElement.TryGetProperty("condition", out var condition) &&
                condition.ValueKind == JsonValueKind.String)
            {
                var value = condition.GetString()!;
                var edit = new Button { Text = "Edit observation", AutomationId = $"EditObservation-{row.ObjectId}" };
                edit.Clicked += async (_, _) => await Navigation.PushAsync(new PointObservationPage(row, value, _replay, _identity));
                _rows.Add(edit);
            }
            _lastId = row.ObjectId;
        }
        _cacheStatus.Text = _rows.Count == 0 ? "No downloaded records." : "Downloaded records";
        _more.IsVisible = rows.Count > PageSize;
    }

    private void EnsureCurrent(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_replay.MatchesPullScope(_identity))
            throw new InvalidOperationException("The signed-in account or layer changed. Reopen Download scope.");
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_lifetime is null) return;
        var ct = _lifetime.Token;
        _save.IsEnabled = _more.IsEnabled = false;
        try
        {
            EnsureCurrent(ct);
            await action(ct);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            if (!_replay.MatchesPullScope(_identity))
            {
                _rows.Clear();
                _cacheStatus.Text = string.Empty;
                _download = null;
            }
            _status.Text = ex.Message;
        }
        finally
        {
            if (!ct.IsCancellationRequested) _save.IsEnabled = _more.IsEnabled = _download is not null;
        }
    }
}
