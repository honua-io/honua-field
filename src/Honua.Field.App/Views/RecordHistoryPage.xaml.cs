// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Presentation.History;
#if HONUA_ANDROID_FCM
using Honua.Field.Core.Enterprise;
#endif

namespace Honua.Field.App.Views;

/// <summary>
/// Edit-history and undo/revert screen (BACKLOG #38 / #101). Displays durable edit
/// versions newest-first and triggers undo-last-change or revert-to-version via
/// <see cref="RecordHistoryViewModel"/>.
/// </summary>
public partial class RecordHistoryPage : ContentPage
{
    private readonly RecordHistoryViewModel _viewModel;

    /// <summary>Creates the edit-history page over its tested view-model.</summary>
    /// <param name="viewModel">History and revert view-model for the selected record.</param>
    public RecordHistoryPage(RecordHistoryViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        BindingContext = _viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
#if HONUA_ANDROID_FCM
        if (_pushSessions is not null)
        {
            _pushSessions.Changed += OnPushAccountChanged;
            if (!CheckPushAccount())
            {
                return;
            }
        }
#endif
        try
        {
            await _viewModel.LoadAsync();
#if HONUA_ANDROID_FCM
            if (_pushSessions is not null && CheckPushAccount())
            {
                BindingContext = _viewModel;
            }
#endif
        }
        catch (Exception ex)
        {
#if HONUA_ANDROID_FCM
            if (_pushSessions is not null)
            {
                System.Diagnostics.Debug.WriteLine($"[Open push record history] {ex.GetType().Name}");
                return;
            }
#endif
            await DisplayAlert("Edit history", $"Could not load edit history: {ex.Message}", "OK");
        }
    }

#if HONUA_ANDROID_FCM
    private IAuthSessionStore? _pushSessions;
    private Func<bool>? _canShowPushRecord;

    internal void RestrictToPushAccount(IAuthSessionStore sessions, Func<bool> canShow)
    {
        _pushSessions = sessions;
        _canShowPushRecord = canShow;
        BindingContext = null;
        CheckPushAccount();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        if (_pushSessions is not null)
        {
            _pushSessions.Changed -= OnPushAccountChanged;
        }
    }

    private void OnPushAccountChanged(object? sender, EventArgs args)
    {
        if (_canShowPushRecord?.Invoke() != true)
        {
            _canShowPushRecord = null;
            Dispatcher.Dispatch(() => CheckPushAccount());
        }
    }

    private bool CheckPushAccount()
    {
        if (_canShowPushRecord?.Invoke() == true)
        {
            return true;
        }

        _canShowPushRecord = null;
        BindingContext = null;
        Content = new Label { Text = "This record is unavailable." };
        return false;
    }
#endif

    private async void OnRevertVersionClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: RecordEditVersionViewModel version })
        {
            return;
        }

        try
        {
            await _viewModel.RevertToVersionAsync(version);
        }
        catch (Exception ex)
        {
            await DisplayAlert("Edit history", $"Revert failed: {ex.Message}", "OK");
        }
    }
}
