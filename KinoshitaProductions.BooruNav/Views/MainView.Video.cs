using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.ViewModels;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private MainViewModel? _previewModel;
    private IVideoPlaybackSession? _videoSession;
    private Action<VideoPlaybackState>? _videoStateHandler;
    private Uri? _videoUri;
    private VideoPlaybackPhase _videoPhase;
    private bool _videoMuted;
    private bool _updatingVideoVolume;
    private int _lastAudibleVideoVolume = 50;
    private bool _updatingVideoSeek;
    private bool _togglingPlayback;
    private bool _videoPausedByUser;
    private bool _previewWasOpen;
    private bool _previewOptionsOpen;
    private readonly DispatcherTimer _previewSeekDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _previewVolumeUpdate = new() { Interval = TimeSpan.FromMilliseconds(45) };

    private void InitializePreviewVideoControls()
    {
        ResetPreviewVideoControls();
        _previewSeekDelay.Tick += async (_, _) =>
        {
            _previewSeekDelay.Stop();
            var position = PreviewVideoSeek.Value;
            await RunVideoCommandAsync(session => session.SeekAsync(position));
        };
        PreviewVideoSeek.PropertyChanged += (_, change) =>
        {
            if (change.Property != Slider.ValueProperty || _updatingVideoSeek || _videoSession is null)
                return;
            _previewSeekDelay.Stop();
            _previewSeekDelay.Start();
        };
        _previewVolumeUpdate.Tick += async (_, _) =>
        {
            _previewVolumeUpdate.Stop();
            await ApplyPreviewVolumeAsync();
        };
        PreviewVolumeSlider.PropertyChanged += (_, change) =>
        {
            if (change.Property != Slider.ValueProperty || _updatingVideoVolume ||
                _videoSession is null || _previewModel is not { } model || _videoPhase == VideoPlaybackPhase.Failed)
                return;

            _videoMuted = false;
            var volume = (int)Math.Round(PreviewVolumeSlider.Value);
            if (volume == model.VideoVolume)
                QueuePreviewVolume();
            else
                model.VideoVolume = volume;
        };
        if (PreviewOptionsButton.Flyout is { } options)
        {
            options.Opened += (_, _) =>
            {
                _previewOptionsOpen = true;
                RefreshPreviewVideoSurface();
            };
            options.Closed += (_, _) =>
            {
                _previewOptionsOpen = false;
                RefreshPreviewVideoSurface();
            };
        }
        foreach (var overlay in new Control[] { DownloadHistoryOverlay, SearchLibraryOverlay, TagBlocksOverlay, CopiesOverlay })
            overlay.PropertyChanged += (_, change) =>
            {
                if (change.Property == IsVisibleProperty)
                    RefreshPreviewVideoSurface();
            };
    }

    private void ObservePreview(MainViewModel? model)
    {
        if (ReferenceEquals(_previewModel, model))
            return;
        if (_previewModel is not null)
            _previewModel.PropertyChanged -= OnPreviewModelChanged;
        _previewModel = model;
        if (model is not null)
        {
            model.PropertyChanged += OnPreviewModelChanged;
            _ = model.InitializeVideoPreferencesAsync();
        }
        UpdatePreviewFocus();
        _ = UpdatePreviewVideoAsync();
    }

    private void OnPreviewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.HasSelection))
            UpdatePreviewFocus();
        if (e.PropertyName == nameof(MainViewModel.SelectedMedia))
            _ = UpdatePreviewVideoAsync();
        if (e.PropertyName == nameof(MainViewModel.ShowOriginal) && _previewModel is { ShowOriginal: true, SelectedMedia.IsVideo: true })
        {
            _videoUri = null;
            _ = UpdatePreviewVideoAsync();
        }
        if (e.PropertyName == nameof(MainViewModel.VideoVolume))
            QueuePreviewVolume();
    }

    private void UpdatePreviewFocus()
    {
        var showing = _previewModel?.HasSelection == true;
        if (showing == _previewWasOpen)
            return;
        _previewWasOpen = showing;
        var returnTo = _previewReturnFocus;
        if (!showing)
            _previewReturnFocus = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (_previewWasOpen != showing)
                return;
            if (showing)
            {
                DismissTagSuggestions();
                PostPreview.Focus();
            }
            else if (returnTo is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
                returnTo.Focus();
        }, DispatcherPriority.Loaded);
    }

    private async Task UpdatePreviewVideoAsync()
    {
        var model = _previewModel;
        var factory = VideoPlayback.CreateSession;
        var uri = model?.SelectedMedia is { IsVideo: true } media && factory is not null ? media.MediaUrl : null;
        if (uri == _videoUri)
            return;

        _videoUri = uri;
        ReleasePreviewVideo();
        if (uri is null || model is null || factory is null)
        {
            ResetPreviewVideoControls();
            return;
        }

        // Leave the UI and navigation available while preferences and the decoder are loaded.
        var loading = new VideoPlaybackState(VideoPlaybackPhase.Loading);
        ShowPreviewVideoState(loading);
        IVideoPlaybackSession? session = null;
        try
        {
            await model.InitializeVideoPreferencesAsync();
            if (uri != _videoUri || !ReferenceEquals(model, _previewModel) || _videoSession is not null)
                return;
            if (!uri.IsAbsoluteUri || (uri.Scheme is not ("https" or "http") && !uri.IsFile))
                throw new ArgumentException("Invalid video address.", nameof(uri));

            session = factory();
            _videoSession = session;
            _videoMuted = model.StartVideosMuted;
            var stateGate = new object();
            VideoPlaybackState? pendingState = null;
            var stateScheduled = false;
            _videoStateHandler = state =>
            {
                lock (stateGate)
                {
                    pendingState = state;
                    if (stateScheduled) return;
                    stateScheduled = true;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    VideoPlaybackState? latest;
                    lock (stateGate)
                    {
                        latest = pendingState;
                        stateScheduled = false;
                    }
                    if (ReferenceEquals(_videoSession, session) && latest is not null)
                        ShowPreviewVideoState(latest);
                }, DispatcherPriority.Background);
            };
            session.StateChanged += _videoStateHandler;
            PreviewVideoSurface.Content = session.Surface;
            RefreshPreviewVideoSurface();
            UpdatePreviewAudioControls();
            ShowPreviewVideoState(loading);
            var selected = model.SelectedMedia!;
            await session.StartAsync(model.ShowOriginal ? selected with { VideoPreview = null } : selected, _videoMuted ? 0 : model.VideoVolume);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to start video playback: {0}", error.GetType().Name);
            if (uri == _videoUri && ReferenceEquals(_videoSession, session))
                ShowPreviewVideoState(new VideoPlaybackState(VideoPlaybackPhase.Failed));
        }
    }

    private void ReleasePreviewVideo()
    {
        var session = _videoSession;
        _videoSession = null;
        _togglingPlayback = false;
        _videoPausedByUser = false;
        _previewSeekDelay.Stop();
        _previewVolumeUpdate.Stop();
        if (session is not null)
            session.StateChanged -= _videoStateHandler;
        _videoStateHandler = null;
        PreviewVideoSurface.IsVisible = false;
        PreviewVideoSurface.Content = null;
        if (session is not null)
            _ = DisposePreviewVideoAsync(session);
    }

    private static async Task DisposePreviewVideoAsync(IVideoPlaybackSession session)
    {
        try { await session.DisposeAsync(); }
        catch (Exception error) { Trace.TraceWarning("Unable to release video playback: {0}", error.GetType().Name); }
    }

    private async void OnPlayVideo(object? sender, RoutedEventArgs e)
    {
        if (Gallery?.SelectedMedia is not { IsVideo: true } media)
            return;
        if (VideoPlayback.CreateSession is null)
            await OpenInBrowserAsync(media.MediaUrl);
        else if (_videoSession is not null)
            await TogglePreviewPlaybackAsync();
        else if (_videoPhase == VideoPlaybackPhase.Failed)
        {
            _videoUri = null;
            await UpdatePreviewVideoAsync();
        }
    }

    private async Task TogglePreviewPlaybackAsync()
    {
        if (_videoSession is not { } session || _togglingPlayback)
            return;
        _togglingPlayback = true;
        var pause = !_videoPausedByUser && _videoPhase is (VideoPlaybackPhase.Playing or VideoPlaybackPhase.Loading);
        _videoPausedByUser = pause;
        SetPreviewPlayLabel(pause ? "Player_Play" : "Player_Pause");
        if (_videoPhase is VideoPlaybackPhase.Ended or VideoPlaybackPhase.Failed)
        {
            ShowPreviewVideoState(new VideoPlaybackState(VideoPlaybackPhase.Loading));
        }
        try { await RunVideoCommandAsync(player => player.SetPausedAsync(pause)); }
        finally
        {
            if (ReferenceEquals(_videoSession, session))
                _togglingPlayback = false;
        }
    }

    private async void OnToggleVideoMute(object? sender, RoutedEventArgs e)
    {
        if (_videoSession is null || _previewModel is not { } model || _videoPhase == VideoPlaybackPhase.Failed)
            return;

        _videoMuted = !(_videoMuted || model.VideoVolume == 0);
        if (!_videoMuted && model.VideoVolume == 0)
            model.VideoVolume = _lastAudibleVideoVolume;
        UpdatePreviewAudioControls();
        _previewVolumeUpdate.Stop();
        await ApplyPreviewVolumeAsync();
    }

    private void QueuePreviewVolume()
    {
        UpdatePreviewAudioControls();
        if (_videoSession is not null && _videoPhase != VideoPlaybackPhase.Failed && !_previewVolumeUpdate.IsEnabled)
            _previewVolumeUpdate.Start();
    }

    private Task ApplyPreviewVolumeAsync()
    {
        var volume = _videoMuted ? 0 : _previewModel?.VideoVolume ?? 0;
        return RunVideoCommandAsync(session => session.SetVolumeAsync(volume));
    }

    private async Task RunVideoCommandAsync(Func<IVideoPlaybackSession, Task> command)
    {
        if (_videoSession is not { } session)
            return;
        try { await command(session); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to control video playback: {0}", error.GetType().Name);
            if (ReferenceEquals(_videoSession, session))
                ShowPreviewVideoState(new VideoPlaybackState(VideoPlaybackPhase.Failed));
        }
    }

    private void ResetPreviewVideoControls()
    {
        PreviewPoster.IsVisible = true;
        PreviewVideoStatus.IsVisible = false;
        PreviewVideoProgress.IsIndeterminate = false;
        PreviewVideoSeek.IsEnabled = false;
        PreviewVideoTimeline.IsVisible = VideoPlayback.IsAvailable;
        UpdatePreviewAudioControls();
        PreviewPlayButton.IsEnabled = true;
        SetPreviewPlayLabel(VideoPlayback.IsAvailable ? "Player_Play" : "Player_OpenInBrowser");
    }

    private void ShowPreviewVideoState(VideoPlaybackState state)
    {
        var phaseChanged = _videoPhase != state.Phase;
        _videoPhase = state.Phase;
        var loading = state.Phase == VideoPlaybackPhase.Loading;
        var failed = state.Phase == VideoPlaybackPhase.Failed;
        RefreshPreviewVideoSurface();
        PreviewPlayButton.IsEnabled = _videoSession is not null || !loading;
        SetPreviewPlayLabel(!_videoPausedByUser && state.Phase is (VideoPlaybackPhase.Playing or VideoPlaybackPhase.Loading)
            ? "Player_Pause" : "Player_Play");
        PreviewVideoTimeline.IsVisible = true;
        if (phaseChanged) UpdatePreviewAudioControls();
        PreviewVideoSeek.IsEnabled = state.Duration > TimeSpan.Zero && !failed && !loading;
        if (!_previewSeekDelay.IsEnabled)
        {
            _updatingVideoSeek = true;
            PreviewVideoSeek.Value = state.Duration > TimeSpan.Zero
                ? Math.Clamp(state.Position.TotalMilliseconds / state.Duration.TotalMilliseconds, 0, 1) : 0;
            _updatingVideoSeek = false;
        }
        PreviewVideoTime.Text = $"{FormatVideoTime(state.Position)} / {FormatVideoTime(state.Duration)}";
        PreviewVideoStatus.IsVisible = loading || failed;
        PreviewVideoStatusText.Text = loading ? VideoText(state.StatusKey ?? "Player_VideoLoading")
            : failed ? VideoText("Player_VideoRetry") : "";
        PreviewVideoProgress.IsVisible = loading;
        PreviewVideoProgress.IsIndeterminate = loading && !state.BufferProgress.HasValue;
        PreviewVideoProgress.Value = state.BufferProgress is { } percent ? Math.Clamp(percent, 0, 1) * 100 : 0;
    }

    private void UpdatePreviewAudioControls()
    {
        var available = VideoPlayback.IsAvailable;
        var enabled = available && _videoSession is not null && _videoPhase != VideoPlaybackPhase.Failed;
        var volume = _previewModel?.VideoVolume ?? 100;
        if (_videoSession is not null && volume > 0)
            _lastAudibleVideoVolume = volume;

        var silent = _videoMuted || volume == 0;
        var label = VideoText(silent ? "Player_Unmute" : "Player_Mute");
        PreviewMuteButton.Classes.Set("audio-muted", silent);
        AutomationProperties.SetName(PreviewMuteButton, label);
        ToolTip.SetTip(PreviewMuteButton, label);
        PreviewMuteButton.IsVisible = PreviewVolumeSlider.IsVisible = available;
        PreviewMuteButton.IsEnabled = PreviewVolumeSlider.IsEnabled = enabled;
        _updatingVideoVolume = true;
        PreviewVolumeSlider.Value = volume;
        _updatingVideoVolume = false;
    }

    private void RefreshPreviewVideoSurface()
    {
        var show = _videoSession is not null && _videoPhase != VideoPlaybackPhase.Failed && !_previewOptionsOpen &&
            !DownloadHistoryOverlay.IsVisible && !SearchLibraryOverlay.IsVisible && !TagBlocksOverlay.IsVisible &&
            !CopiesOverlay.IsVisible;
        PreviewVideoSurface.IsVisible = show;
        // The Android surface is transparent until its first frame, so the cover fills the wait.
        PreviewPoster.IsVisible = !show || _videoPhase == VideoPlaybackPhase.Loading;
    }

    private void SetPreviewPlayLabel(string key)
    {
        var label = VideoText(key);
        PreviewPlayButton.Content = label;
        AutomationProperties.SetName(PreviewPlayButton, label);
    }

    private static string FormatVideoTime(TimeSpan time) =>
        time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");

    private static string VideoText(string key) => LocalizationService.Instance.Get(key);
}
