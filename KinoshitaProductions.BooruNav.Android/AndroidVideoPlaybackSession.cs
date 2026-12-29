using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Android.Graphics;
using Android.OS;
using Android.Views;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using NativeSurface = Android.Views.Surface;

namespace KinoshitaProductions.BooruNav.Android;

internal sealed class AndroidVideoPlaybackSession : IVideoPlaybackSession
{
    private readonly object _queueGate = new();
    private readonly HandlerThread _thread = new("BooruChan video");
    private readonly Handler _handler;
    private readonly AndroidVideoSurface _surface;
    private readonly Timer _timer;
    private readonly CancellationTokenSource _lifetime = new();
    // Values of Player.STATE_IDLE, STATE_READY and REPEAT_MODE_ONE.
    private const int StateIdle = 1, StateReady = 3, RepeatModeOne = 1;
    private IExoPlayer? _player;
    private PlayerListener? _listener;
    private NativeSurface? _display;
    private Uri? _source;
    private NozomiMedia? _media;
    private CancellationTokenSource? _preparation;
    private bool _usingPreview;
    private bool _previewFailed;
    private bool _reductionAttempted;
    private bool _originalFailed;
    private long _readySince;
    private string? _statusKey;
    private volatile Task? _disposeTask;
    private bool _prepared;
    private bool _rendered;
    private bool _paused;
    private int _volume;
    private bool _foreground = MainActivity.IsForeground;
    private VideoPlaybackPhase _phase = VideoPlaybackPhase.Loading;
    private double? _bufferProgress;
    private int _pollQueued;

    public AndroidVideoPlaybackSession()
    {
        _thread.Start();
        _handler = new Handler(_thread.Looper!);
        _surface = new AndroidVideoSurface(this);
        _timer = new Timer(Poll, null, 250, 250);
        MainActivity.ForegroundChanged += OnForegroundChanged;
    }

    public Control Surface => _surface;
    public event Action<VideoPlaybackState>? StateChanged;

    public Task StartAsync(Uri source, int volume) =>
        StartAsync(new NozomiMedia(source, source, source, true, 0, 0, ""), volume);

    public Task StartAsync(NozomiMedia media, int volume) => RunAsync(() =>
    {
        _media = media;
        _previewFailed = false;
        _reductionAttempted = false;
        _originalFailed = false;
        _volume = Math.Clamp(volume, 0, 100);
        _paused = false;
        BeginPreparation();
    });

    private void BeginPreparation()
    {
        CancelPreparation();
        ReleasePlayer();
        _source = null;
        _usingPreview = false;
        _bufferProgress = null;
        _phase = VideoPlaybackPhase.Loading;
        if (_media is not { } media) return;
        _statusKey = null;
        // The first frame can arrive before the decoder reports its size and would show stretched.
        if (media is { Width: > 0, Height: > 0 }) _surface.SetVideoSize(media.Width, media.Height);
        if (!_previewFailed && media.VideoPreview is { Width: > 0, Height: > 0 } preview &&
            !VideoPlaybackSize.NeedsReduction(preview.Width, preview.Height))
        {
            _source = preview.Url;
            _usingPreview = true;
        }
        // Converting needs the whole file first, so it is only for videos that this device cannot decode.
        else if (_originalFailed && !_reductionAttempted)
        {
            _statusKey = "Player_PreparingVideo1080";
            Publish();
            if (!_foreground) return;
            var preparation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _preparation = preparation;
            _reductionAttempted = true;
            _ = PrepareReducedAsync(media, preparation);
            return;
        }
        else _source = media.MediaUrl;
        PreparePlayer();
    }

    private async Task PrepareReducedAsync(NozomiMedia media, CancellationTokenSource preparation)
    {
        try
        {
            var source = await Task.Run(() => AndroidVideoProxy.GetOrCreateAsync(media.MediaUrl, progress =>
            {
                _ = RunAsync(() =>
                {
                    if (!ReferenceEquals(_preparation, preparation) || preparation.IsCancellationRequested) return;
                    _bufferProgress = progress;
                    Publish();
                });
            }, preparation.Token)).ConfigureAwait(false);
            await RunAsync(() =>
            {
                if (!ReferenceEquals(_preparation, preparation) || preparation.IsCancellationRequested) return;
                _preparation = null;
                _statusKey = null;
                _source = source;
                PreparePlayer();
            }).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException) when (preparation.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("1080p preparation failed: {0}", error.GetType().Name);
            await RunAsync(() =>
            {
                if (!ReferenceEquals(_preparation, preparation) || preparation.IsCancellationRequested) return;
                _preparation = null;
                _statusKey = "Player_VideoOriginalFallback";
                _source = media.MediaUrl;
                PreparePlayer();
            }).ConfigureAwait(false);
        }
        finally { preparation.Dispose(); }
    }

    private void CancelPreparation()
    {
        var preparation = _preparation;
        _preparation = null;
        if (preparation is not null)
        {
            try { preparation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public Task SetVolumeAsync(int volume) => RunAsync(() =>
    {
        _volume = Math.Clamp(volume, 0, 100);
        if (_player is not null) _player.Volume = _volume / 100f;
    });

    public Task SetPausedAsync(bool paused) => RunAsync(() =>
    {
        _paused = paused;
        if (!paused && _phase == VideoPlaybackPhase.Failed)
            BeginPreparation();
        else
            ApplyPlayback();
    });

    public Task SeekAsync(double position) => RunAsync(() =>
    {
        if (!_prepared || _player is null || !double.IsFinite(position))
            return;
        _player.SeekTo((long)(Math.Clamp(position, 0, 1) * Math.Max(0, _player.Duration)));
    });

    private void PreparePlayer()
    {
        ReleasePlayer();
        _phase = VideoPlaybackPhase.Loading;
        _rendered = false;
        _readySince = 0;
        _bufferProgress = null;
        Publish();
        if (_source is null)
            return;

        var context = global::Android.App.Application.Context;
        var local = IsLocal(_source);
        DefaultDataSource.Factory dataSource;
        if (local)
        {
            dataSource = new DefaultDataSource.Factory(context);
        }
        else
        {
            var http = new DefaultHttpDataSource.Factory().SetUserAgent(NozomiClient.UserAgent)!
                .SetAllowCrossProtocolRedirects(true)!;
            http.SetDefaultRequestProperties(new Dictionary<string, string>
            {
                ["Referer"] = MediaRefererHandler.For(_source).AbsoluteUri
            });
            dataSource = new DefaultDataSource.Factory(context, http);
        }
        // Half a second is enough to start; the rest keeps downloading while it plays.
        var buffer = new DefaultLoadControl.Builder().SetBufferDurationsMs(15_000, 50_000, 500, 1_500)!
            .SetTargetBufferBytes(48 * 1024 * 1024)!.Build();
        var player = new ExoPlayerBuilder(context, new DefaultRenderersFactory(context).SetEnableDecoderFallback(true)!)
            .SetMediaSourceFactory(new DefaultMediaSourceFactory(dataSource))!
            .SetLoadControl(buffer)!.SetLooper(_thread.Looper)!.Build()!;
        _player = player;
        _listener = new PlayerListener(this, player);
        player.AddListener(_listener);
        player.SeekParameters = SeekParameters.ClosestSync;
        player.RepeatMode = RepeatModeOne;
        player.Volume = _volume / 100f;
        if (_display is not null)
            player.SetVideoSurface(_display);
        // Preserve SAF content:// document URIs verbatim so percent-encoded IDs are not altered.
        using var media = MediaItem.FromUri(local ? _source.OriginalString : _source.AbsoluteUri);
        player.SetMediaItem(media);
        player.Prepare();
        ApplyPlayback();
    }

    private void ApplyPlayback()
    {
        if (_player is null)
            return;
        var stopped = _paused || !_foreground;
        _player.PlayWhenReady = !stopped && _display is not null;
        _phase = stopped ? VideoPlaybackPhase.Paused
            : _rendered && _player.PlaybackState == StateReady ? VideoPlaybackPhase.Playing : VideoPlaybackPhase.Loading;
        Publish();
    }

    private void OnStateChanged(IExoPlayer player, int state) => Guard(() =>
    {
        if (!ReferenceEquals(player, _player)) return;
        if (state == StateReady) _prepared = true;
        if (state != StateIdle) ApplyPlayback();
    });

    private void OnError(IExoPlayer player) => Guard(() =>
    {
        if (!ReferenceEquals(player, _player)) return;
        if (_usingPreview)
        {
            _previewFailed = true;
            BeginPreparation();
            return;
        }
        if (TryReduce()) return;
        _prepared = false;
        _phase = VideoPlaybackPhase.Failed;
        Publish();
    });

    private static bool IsLocal(Uri? uri) =>
        uri is not null && (uri.IsFile || uri.Scheme.Equals("content", StringComparison.OrdinalIgnoreCase));

    private bool TryReduce()
    {
        if (_reductionAttempted || _source is null || IsLocal(_source) || _media is not { } media ||
            !VideoPlaybackSize.NeedsReduction(media.Width, media.Height)) return false;
        _originalFailed = true;
        BeginPreparation();
        return true;
    }

    // Some decoders accept a video that is too large for them and never show a frame, without reporting an error.
    private void CheckFirstFrame()
    {
        if (_rendered || _usingPreview || _player is not { PlaybackState: StateReady, PlayWhenReady: true })
            _readySince = 0;
        else if (_readySince == 0)
            _readySince = System.Environment.TickCount64;
        else if (System.Environment.TickCount64 - _readySince > 5_000)
        {
            _readySince = 0;
            TryReduce();
        }
    }

    private void OnFirstFrame(IExoPlayer player) => Guard(() =>
    {
        if (!ReferenceEquals(player, _player)) return;
        _rendered = true;
        ApplyPlayback();
    });

    private void OnVideoSize(IExoPlayer player, int width, int height) => Guard(() =>
    {
        if (!ReferenceEquals(player, _player) || width <= 0 || height <= 0) return;
        // Not every site reports the size of the original, and the fallback for slow decoders depends on it.
        if (!_usingPreview && !IsLocal(_source) && _media is { } media)
            _media = media with { Width = width, Height = height };
        _surface.SetVideoSize(width, height);
    });

    private sealed class PlayerListener(AndroidVideoPlaybackSession owner, IExoPlayer player)
        : Java.Lang.Object, IPlayerListener
    {
        public void OnPlaybackStateChanged(int state) => owner.OnStateChanged(player, state);
        public void OnPlayerError(PlaybackException? error)
        {
            System.Diagnostics.Trace.TraceWarning("Android video playback failed: {0}", error?.ErrorCodeName);
            owner.OnError(player);
        }
        public void OnRenderedFirstFrame() => owner.OnFirstFrame(player);
        public void OnVideoSizeChanged(VideoSize? size) => owner.OnVideoSize(player,
            (int)((size?.Width ?? 0) * (size?.PixelWidthHeightRatio ?? 1)), size?.Height ?? 0);
    }

    private void OnForegroundChanged(bool foreground) => _ = RunAsync(() =>
    {
        _foreground = foreground;
        if (!foreground) CancelPreparation();
        else if (_source is null && _media is not null && _preparation is null)
        {
            BeginPreparation();
            return;
        }
        if (_phase != VideoPlaybackPhase.Failed)
            ApplyPlayback();
    });

    private void Poll(object? state)
    {
        if (Interlocked.Exchange(ref _pollQueued, 1) != 0) return;
        _ = PollAsync();
    }

    private async Task PollAsync()
    {
        try
        {
            await RunAsync(() =>
            {
                CheckFirstFrame();
                Publish();
            });
        }
        finally { Interlocked.Exchange(ref _pollQueued, 0); }
    }

    private void Publish()
    {
        if (_disposeTask is not null) return;
        var position = _prepared ? Math.Max(0, _player?.CurrentPosition ?? 0) : 0;
        var duration = _prepared ? Math.Max(0, _player?.Duration ?? 0) : 0;
        if (_prepared && _player is not null) _bufferProgress = Math.Clamp(_player.BufferedPercentage / 100d, 0, 1);
        StateChanged?.Invoke(new VideoPlaybackState(_phase,
            TimeSpan.FromMilliseconds(position), TimeSpan.FromMilliseconds(duration), _bufferProgress, _statusKey));
    }

    private Task RunAsync(Action operation, bool runWhileClosing = false)
    {
        lock (_queueGate)
        {
            if (_disposeTask is not null) return Task.CompletedTask;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_handler.Post(() =>
            {
                try { Guard(operation, runWhileClosing); }
                finally { completion.TrySetResult(); }
            }))
                completion.TrySetResult();
            return completion.Task;
        }
    }

    private void Guard(Action operation, bool runWhileClosing = false)
    {
        if (_disposeTask is not null && !runWhileClosing) return;
        try { operation(); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Android video operation failed: {0}", error.GetType().Name);
            _prepared = false;
            _phase = VideoPlaybackPhase.Failed;
            Publish();
        }
    }

    internal void AttachTexture(SurfaceTexture texture)
    {
        _ = RunAsync(() =>
        {
            _player?.SetVideoSurface(null);
            _display?.Dispose();
            _display = new NativeSurface(texture);
            if (_preparation is not null || _source is null)
                return;
            if (_player is null || _phase == VideoPlaybackPhase.Failed)
                PreparePlayer();
            else
            {
                _player.SetVideoSurface(_display);
                ApplyPlayback();
            }
        });
    }

    internal async void DetachTexture(SurfaceTexture texture)
    {
        Task detached;
        lock (_queueGate)
            detached = _disposeTask ?? RunAsync(() =>
            {
                _player?.SetVideoSurface(null);
                _display?.Dispose();
                _display = null;
                if (_phase != VideoPlaybackPhase.Failed) ApplyPlayback();
            }, runWhileClosing: true);
        try { await detached; }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Android video detach failed: {0}", error.GetType().Name);
        }
        finally
        {
            texture.Release();
            texture.Dispose();
        }
    }

    private void ReleasePlayer()
    {
        _prepared = false;
        if (_player is not { } player) return;
        _player = null;
        try
        {
            if (_listener is not null) player.RemoveListener(_listener);
            player.Release();
        }
        finally
        {
            // The listener is not disposed here: this can run inside one of its own callbacks.
            _listener = null;
            player.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_queueGate)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            // Cancellation callbacks only schedule work. Native cleanup remains on the media thread.
            _lifetime.Cancel();
            MainActivity.ForegroundChanged -= OnForegroundChanged;
            _timer.Dispose();
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = Task.Run(async () =>
            {
                await released.Task;
                _thread.Join();
                _handler.Dispose();
                _thread.Dispose();
                _lifetime.Dispose();
            });
            void ReleaseNativeResources()
            {
                try { ReleasePlayer(); }
                catch (Exception error)
                {
                    System.Diagnostics.Trace.TraceWarning("Android video release failed: {0}", error.GetType().Name);
                }
                finally
                {
                    try { _display?.Dispose(); }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.TraceWarning("Android video surface release failed: {0}", error.GetType().Name);
                    }
                    finally
                    {
                        _display = null;
                        try { _thread.QuitSafely(); }
                        finally { released.TrySetResult(); }
                    }
                }
            }
            if (!_handler.Post(ReleaseNativeResources))
                _ = Task.Run(() =>
                {
                    // A stopped looper cannot accept cleanup. Wait out its last callback first.
                    _thread.Join();
                    ReleaseNativeResources();
                });
            return new ValueTask(_disposeTask);
        }
    }
}

internal sealed class AndroidVideoSurface(AndroidVideoPlaybackSession session) : NativeControlHost
{
    private TextureView? _view;
    private int _videoWidth;
    private int _videoHeight;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var context = (parent as AndroidViewControlHandle)?.View.Context ?? global::Android.App.Application.Context;
        _view = new TextureView(context);
        _view.SetOpaque(false);
        _view.SurfaceTextureListener = new TextureListener(this, session);
        return new AndroidViewControlHandle(_view);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        base.DestroyNativeControlCore(control);
        _view = null;
    }

    public void SetVideoSize(int width, int height) => Dispatcher.UIThread.Post(() =>
    {
        _videoWidth = width;
        _videoHeight = height;
        FitVideo();
    });

    private void FitVideo()
    {
        if (_view is not { Width: > 0, Height: > 0 } view || _videoWidth <= 0 || _videoHeight <= 0) return;
        var scale = Math.Min((float)view.Width / _videoWidth, (float)view.Height / _videoHeight);
        using var transform = new Matrix();
        transform.SetScale(_videoWidth * scale / view.Width, _videoHeight * scale / view.Height,
            view.Width / 2f, view.Height / 2f);
        view.SetTransform(transform);
    }

    private sealed class TextureListener(AndroidVideoSurface host, AndroidVideoPlaybackSession owner)
        : Java.Lang.Object, TextureView.ISurfaceTextureListener
    {
        public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height)
        {
            host.FitVideo();
            owner.AttachTexture(surface);
        }

        public bool OnSurfaceTextureDestroyed(SurfaceTexture surface)
        {
            // The media thread detaches first, then releases this texture.
            owner.DetachTexture(surface);
            return false;
        }

        public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height) => host.FitVideo();
        public void OnSurfaceTextureUpdated(SurfaceTexture surface) { }
    }
}
