// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Plugin.Maui.Audio;

namespace Honua.Field.App.Capture;

/// <summary>
/// Records an audio clip (BACKLOG C2) using Plugin.Maui.Audio and returns the
/// saved file path to the caller. Shown modally via <see cref="CaptureAsync"/>.
/// </summary>
public partial class AudioRecorderPage : ContentPage
{
    private readonly IAudioManager _audioManager;
    private readonly TaskCompletionSource<AudioCaptureResult?> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _elapsed = new();

    private IAudioRecorder? _recorder;
    private string? _savedPath;
    private TimeSpan _recordedDuration;
    private bool _isRecording;
    private bool _closing;
    private bool _saved;
    private bool _requestingPermission;

    private AudioRecorderPage(IAudioManager audioManager)
    {
        _audioManager = audioManager;
        InitializeComponent();
    }

    /// <summary>
    /// Presents the recorder modally and returns the recorded audio path, or
    /// <see langword="null"/> if cancelled / nothing was recorded. Use
    /// <see cref="CaptureResultAsync"/> to also retrieve the clip duration.
    /// </summary>
    /// <param name="navigation">The navigation stack to present on.</param>
    /// <returns>The recorded clip path, or null.</returns>
    public static async Task<string?> CaptureAsync(INavigation navigation)
    {
        var result = await CaptureResultAsync(navigation);
        return result?.AudioPath;
    }

    /// <summary>
    /// Presents the recorder modally and returns both the saved audio path and
    /// its recorded duration, or <see langword="null"/> if cancelled.
    /// </summary>
    /// <param name="navigation">The navigation stack to present on.</param>
    /// <returns>The audio capture result, or null.</returns>
    public static async Task<AudioCaptureResult?> CaptureResultAsync(INavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);

        var page = new AudioRecorderPage(AudioManager.Current);
        await navigation.PushModalAsync(page);
        return await page._result.Task;
    }

    protected override bool OnBackButtonPressed()
    {
        CompleteAsCancelled();
        return base.OnBackButtonPressed();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        if (!_requestingPermission)
        {
            CompleteAsCancelled();
        }
    }

    private async void OnToggleRecord(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        try
        {
            if (!_isRecording)
            {
                PermissionStatus status;
                _requestingPermission = true;
                try
                {
                    status = await Permissions.RequestAsync<Permissions.Microphone>();
                }
                finally
                {
                    _requestingPermission = false;
                }

                if (_closing)
                {
                    return;
                }

                if (status != PermissionStatus.Granted)
                {
                    StatusLabel.Text = "Microphone permission denied.";
                    return;
                }

                DeleteUncommittedRecording();
                SaveButton.IsEnabled = false;
                var recorder = _audioManager.CreateRecorder();
                await recorder.StartAsync();
                if (_closing)
                {
                    // The modal was dismissed while the recorder was starting: never leave the mic live.
                    try
                    {
                        await recorder.StopAsync();
                    }
                    catch (Exception)
                    {
                    }

                    return;
                }

                _recorder = recorder;
                _elapsed.Restart();
                _isRecording = true;
                RecordButton.Text = "■ Stop";
                StatusLabel.Text = "Recording…";
            }
            else
            {
                _isRecording = false;
                _elapsed.Stop();
                RecordButton.Text = "● Record";

                var recorder = _recorder;
                _recorder = null;
                if (recorder is null)
                {
                    return;
                }

                var source = await recorder.StopAsync();
                _recordedDuration = _elapsed.Elapsed;
                DeleteUncommittedRecording();
                var path = CaptureFiles.NewPath(".wav");
                try
                {
                    using var input = source.GetAudioStream();
                    using var output = File.Create(path);
                    await input.CopyToAsync(output);
                }
                catch
                {
                    DeleteFileQuietly(path);
                    throw;
                }

                if (_closing)
                {
                    DeleteFileQuietly(path);
                    return;
                }

                _savedPath = path;
                SaveButton.IsEnabled = true;
                StatusLabel.Text = $"Recorded {_recordedDuration.TotalSeconds:F0}s. Tap Save to attach.";
            }
        }
        catch (Exception ex)
        {
            _isRecording = false;
            _elapsed.Stop();
            RecordButton.Text = "● Record";
            StatusLabel.Text = $"Audio recording failed: {ex.Message}";
        }
    }

    private async void OnSave(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        _saved = _savedPath is not null;
        var outcome = _savedPath is not null
            ? new AudioCaptureResult(_savedPath, _recordedDuration)
            : null;
        _result.TrySetResult(outcome);
        try
        {
            await Navigation.PopModalAsync();
        }
        catch (Exception)
        {
            // Modal was already dismissed.
        }
    }

    private async void OnCancel(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        await StopRecorderSafelyAsync();
        DeleteUncommittedRecording();
        _result.TrySetResult(null);
        try
        {
            await Navigation.PopModalAsync();
        }
        catch (Exception)
        {
            // Modal was already dismissed.
        }
    }

    private void CompleteAsCancelled()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        DeleteUncommittedRecording();
        _result.TrySetResult(null);
        _ = StopRecorderSafelyAsync();
    }

    private async Task StopRecorderSafelyAsync()
    {
        var wasRecording = _isRecording;
        _isRecording = false;
        _elapsed.Stop();
        var recorder = _recorder;
        _recorder = null;
        if (wasRecording && recorder is not null)
        {
            try
            {
                await recorder.StopAsync();
            }
            catch (Exception)
            {
                // Ignore stop errors while tearing down the cancelled modal.
            }
        }
    }

    private void DeleteUncommittedRecording()
    {
        if (_saved)
        {
            return;
        }

        var path = _savedPath;
        _savedPath = null;
        DeleteFileQuietly(path);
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

/// <summary>
/// The outcome of an <see cref="AudioRecorderPage"/> session: the recorded WAV
/// file path and its elapsed duration.
/// </summary>
/// <param name="AudioPath">Host-local path to the recorded WAV clip.</param>
/// <param name="Duration">Elapsed recording duration.</param>
public sealed record AudioCaptureResult(string AudioPath, TimeSpan Duration);
