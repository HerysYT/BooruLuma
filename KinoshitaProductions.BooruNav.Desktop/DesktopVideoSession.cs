using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using LibVLCSharp.Shared;
using VlcMedia = LibVLCSharp.Shared.Media;

namespace KinoshitaProductions.BooruNav.Desktop;

internal sealed class DesktopVideoSession : IVideoPlaybackSession
{
    // Keep one engine for the process. Plug-in discovery runs off the UI
    // thread, including the first video after starting the application.
    private static readonly Lazy<Task<LibVLC>> Engine = new(() => Task.Run(() =>
    {
        Core.Initialize();
        // D3D11VA can lose decoded pictures when a clip seeks or its embedded surface is replaced.
        // Keep hardware presentation, but decode independently of the surface and graphics driver.
        var engine = new LibVLC("--no-video-title-show", "--network-caching=500",
            "--no-snapshot-preview", "--avcodec-hw=none");
        engine.SetUserAgent("BooruLuma", NozomiClient.UserAgent);
        return engine;
    }));

    private readonly SemaphoreSlim _nativeGate = new(1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<IntPtr> _handle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _disposeGate = new();
    private MediaPlayer? _player;
    private VlcMedia? _media;
    private Uri? _source;
    // The original, while a lighter copy from the site is playing.
    private Uri? _original;
    private Task? _disposeTask;
    private Task? _pollTask;
    private int _started;
    private int _disposed;
    private volatile int _volume;
    private volatile bool _pauseRequested;
    private volatile bool _failed;
    private double _bufferProgress;
    private bool _displayedFrame;
    private long _firstFrameWait;
    private double _seekPosition;

    public Control Surface { get; }
    public event Action<VideoPlaybackState>? StateChanged;

    public DesktopVideoSession()
    {
        Surface = new VideoSurface(handle => _handle.TrySetResult(handle), () => DisposeAsync().AsTask());
    }

    public Task StartAsync(NozomiMedia media, int volume)
    {
        if (media.VideoPreview is not { } preview) return StartAsync(media.MediaUrl, volume);
        _original = media.MediaUrl;
        return StartAsync(preview.Url, volume);
    }

    public async Task StartAsync(Uri source, int volume)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsAbsoluteUri || source.Scheme is not ("https" or "http" or "file"))
            throw new ArgumentException("O endereço do vídeo é inválido.", nameof(source));
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0 || Volatile.Read(ref _disposed) != 0)
            return;

        _source = source;
        _volume = Math.Clamp(volume, 0, 100);
        Publish(new(VideoPlaybackPhase.Loading));
        await InitializeAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) == 0)
            _pollTask = PollAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var handle = await _handle.Task.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            var engine = await Engine.Value.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            await RunNativeAsync(() =>
            {
                if (_player is not null) return;
                var player = new MediaPlayer(engine);
                VlcMedia? media = null;
                try
                {
                    media = CreateMedia(engine, _source!);
                    player.Hwnd = handle;
                    player.EnableMouseInput = false;
                    player.EnableKeyInput = false;
                    player.Media = media;
                    player.Buffering += OnBuffering;
                    player.Playing += OnPlaying;
                    player.EncounteredError += OnError;
                }
                catch
                {
                    player.Dispose();
                    media?.Dispose();
                    throw;
                }
                _player = player;
                _media = media;
                Play();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { Fail(error); }
    }

    private static VlcMedia CreateMedia(LibVLC engine, Uri source)
    {
        var media = new VlcMedia(engine, source);
        media.AddOption(":avcodec-hw=none");
        if (source.Scheme is "https" or "http")
        {
            media.AddOption($":http-referrer={MediaRefererHandler.For(source)}");
            media.AddOption(":http-reconnect");
            media.AddOption(":http-timeout=15");
        }
        return media;
    }

    public Task SetVolumeAsync(int volume)
    {
        _volume = Math.Clamp(volume, 0, 100);
        return RunNativeAsync(ApplyVolume);
    }

    public async Task SetPausedAsync(bool paused)
    {
        _pauseRequested = paused;
        if (_player is null && _failed && !paused)
        {
            await InitializeAsync().ConfigureAwait(false);
            return;
        }
        await RunNativeAsync(() =>
        {
            if (_player is null) return;
            if (!_pauseRequested && (_failed || _player.State is VLCState.Ended or VLCState.Error or VLCState.Stopped))
                Play();
            else
                _player.SetPause(_pauseRequested);
        }).ConfigureAwait(false);
    }

    public Task SeekAsync(double position)
    {
        if (!double.IsFinite(position)) return Task.CompletedTask;
        Volatile.Write(ref _seekPosition, Math.Clamp(position, 0, 1));
        return RunNativeAsync(() =>
        {
            if (_player?.IsSeekable == true)
                _player.Position = (float)Volatile.Read(ref _seekPosition);
        });
    }

    private void Play()
    {
        if (_player is null) return;
        _failed = false;
        _displayedFrame = false;
        _firstFrameWait = 0;
        Volatile.Write(ref _bufferProgress, 0);
        Publish(new(VideoPlaybackPhase.Loading));
        if (_player.State is VLCState.Ended or VLCState.Error)
            _player.Stop();
        // Mute can be ignored before the audio output exists. Start with
        // zero volume too, then reapply the preference when output starts.
        ApplyVolume();
        if (!_player.Play()) _failed = true;
        if (_pauseRequested) _player.SetPause(true);
    }

    private void ApplyVolume()
    {
        if (_player is null) return;
        var volume = _volume;
        if (_player.Volume != volume) _player.Volume = volume;
        if (_player.Mute != (volume == 0)) _player.Mute = volume == 0;
    }

    private async Task PollAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(200, _lifetime.Token).ConfigureAwait(false);
                await RunNativeAsync(() =>
                {
                    // Restart outside VLC callbacks, which execute on the native input thread.
                    if (_failed && _original is { } original && _player is { } player)
                    {
                        _original = null;
                        _source = original;
                        var previous = _media;
                        player.Media = _media = CreateMedia(Engine.Value.Result, original);
                        previous?.Dispose();
                        Play();
                    }
                    else if (!_pauseRequested && !_failed && _displayedFrame && _player?.State == VLCState.Ended)
                        Play();
                    else
                        ApplyVolume();
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private Task RunNativeAsync(Action action) => Task.Run(async () =>
    {
        await _nativeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            action();
            PublishSnapshot();
        }
        catch (Exception error) { Fail(error); }
        finally { _nativeGate.Release(); }
    });

    private void PublishSnapshot()
    {
        if (_player is null) return;
        var state = _player.State;
        var buffer = Volatile.Read(ref _bufferProgress);
        if (!_failed && !_displayedFrame && state is (VLCState.Playing or VLCState.Ended))
        {
            _displayedFrame = _media?.Statistics.DisplayedPictures > 0;
            if (!_displayedFrame)
            {
                if (_firstFrameWait == 0)
                    _firstFrameWait = Stopwatch.GetTimestamp();
                if (state == VLCState.Ended || Stopwatch.GetElapsedTime(_firstFrameWait) >= TimeSpan.FromSeconds(8))
                {
                    _failed = true;
                    _player.Stop();
                }
            }
        }
        var phase = _failed ? _original is null ? VideoPlaybackPhase.Failed : VideoPlaybackPhase.Loading : state switch
        {
            VLCState.Playing => buffer < 1 || !_displayedFrame ? VideoPlaybackPhase.Loading : VideoPlaybackPhase.Playing,
            VLCState.Paused => VideoPlaybackPhase.Paused,
            VLCState.Ended => VideoPlaybackPhase.Ended,
            VLCState.Error => VideoPlaybackPhase.Failed,
            _ => VideoPlaybackPhase.Loading
        };
        Publish(new(phase, TimeSpan.FromMilliseconds(Math.Max(0, _player.Time)),
            TimeSpan.FromMilliseconds(Math.Max(0, _player.Length)),
            phase == VideoPlaybackPhase.Loading && buffer is > 0 and < 1 ? buffer : null));
    }

    private void Publish(VideoPlaybackState state)
    {
        if (Volatile.Read(ref _disposed) == 0) StateChanged?.Invoke(state);
    }

    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs e) =>
        Volatile.Write(ref _bufferProgress, Math.Clamp(e.Cache / 100d, 0, 1));

    private void OnPlaying(object? sender, EventArgs e) => Volatile.Write(ref _bufferProgress, 1);

    // Callbacks only change managed state. Stop inside a native callback
    // would join the input thread that is delivering the callback.
    private void OnError(object? sender, EventArgs e) => _failed = true;

    private void Fail(Exception error)
    {
        Trace.TraceWarning("Video operation failed: {0}", error.GetType().Name);
        _failed = true;
        Publish(new(VideoPlaybackPhase.Failed));
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            Interlocked.Exchange(ref _disposed, 1);
            _lifetime.Cancel();
            _disposeTask = ReleaseAsync();
            return new(_disposeTask);
        }
    }

    private Task ReleaseAsync() => Task.Run(async () =>
    {
        await _nativeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_player is not null)
            {
                _player.Buffering -= OnBuffering;
                _player.Playing -= OnPlaying;
                _player.EncounteredError -= OnError;
                try { _player.Stop(); }
                finally
                {
                    _player.Hwnd = IntPtr.Zero;
                    _player.Dispose();
                    _player = null;
                }
            }
        }
        finally
        {
            _media?.Dispose();
            _media = null;
            _nativeGate.Release();
        }
        if (_pollTask is not null) await _pollTask.ConfigureAwait(false);
    });
}
