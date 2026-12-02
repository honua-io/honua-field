// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Honua.Field.App.Services;
using Honua.Field.Core.Records;
using Honua.Field.Core.Sync;

namespace Honua.Field.App.Views;

internal sealed class PointObservationPage : ContentPage
{
    private readonly Entry _condition = new() { AutomationId = "ObservationCondition" };
    private readonly Entry _latitude = new() { AutomationId = "ObservationLatitude" };
    private readonly Entry _longitude = new() { AutomationId = "ObservationLongitude" };
    private readonly Label _status = new() { AutomationId = "ObservationStatus" };
    private readonly Button _save = new() { Text = "Save to Outbox", AutomationId = "ObservationSave" };
    private CancellationTokenSource? _lifetime;

    public PointObservationPage(DownloadedFeature row, string condition, OrdinaryRecordReplay replay, OrdinaryReplayScope scope)
    {
        Title = "Inventory observation";
        _condition.Text = condition;
        _latitude.Text = row.Latitude?.ToString("R", CultureInfo.InvariantCulture);
        _longitude.Text = row.Longitude?.ToString("R", CultureInfo.InvariantCulture);
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 8, Padding = 16,
                Children =
                {
                    new Label { Text = $"{scope.Target.ServiceId} · Layer {scope.Target.LayerId} · Object ID {row.ObjectId}" },
                    new Label { Text = "Observed condition" }, _condition,
                    new Label { Text = "Latitude (WGS84)" }, _latitude,
                    new Label { Text = "Longitude (WGS84)" }, _longitude,
                    _save, _status
                }
            }
        };
        _save.Clicked += async (_, _) =>
        {
            if (_lifetime is null || !_save.IsEnabled) return;
            var ct = _lifetime.Token;
            _save.IsEnabled = false;
            try
            {
                if (!double.TryParse(_latitude.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
                    || !double.TryParse(_longitude.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude))
                {
                    throw new ArgumentException("Enter latitude and longitude in decimal degrees.");
                }

                await replay.QueuePointObservationAsync(scope, row, _condition.Text ?? "", latitude, longitude, ct);
                if (!ct.IsCancellationRequested) _status.Text = "Observation saved to Outbox.";
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                _status.Text = ex.Message;
                _save.IsEnabled = replay.MatchesPullScope(scope);
            }
        };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _lifetime = new CancellationTokenSource();
    }

    protected override void OnDisappearing()
    {
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        base.OnDisappearing();
    }
}
