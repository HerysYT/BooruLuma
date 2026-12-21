using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace KinoshitaProductions.BooruNav.Gallery;

public sealed class ImageLoader(HttpClient client) : IDisposable
{
    private const int CacheLimit = 12 * 1024 * 1024;
    private const int ThumbnailLimit = 2 * 1024 * 1024;
    private const int PreviewCacheLimit = 8 * 1024 * 1024;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _thumbnailSlots = new(6);
    private readonly SemaphoreSlim _previewSlots = new(2);
    private readonly SemaphoreSlim _prefetchSlot = new(1);
    private readonly CancellationTokenSource _shutdown = new();
    // A full preview must not inherit the stricter byte limit of a thumbnail for the same URL.
    private readonly Dictionary<(Uri Url, bool Thumbnail), Download> _downloads = new();
    private readonly Dictionary<Uri, LinkedListNode<(Uri Url, byte[] Data)>> _cached = new();
    private readonly LinkedList<(Uri Url, byte[] Data)> _recent = new();
    private (Uri Url, byte[] Data)? _lastPreview;
    private int _cacheSize;
    private bool _disposed;

    public async Task<Bitmap> LoadAsync(Uri url, int width, int height, int decodeSize,
        bool thumbnail, CancellationToken cancellationToken)
    {
        byte[] data = await GetBytesAsync(url, thumbnail, cancellationToken).ConfigureAwait(false);
        var bitmap = await DecodeCachedAsync(url, data, thumbnail ? 0 : width, thumbnail ? 0 : height,
            decodeSize, cancellationToken).ConfigureAwait(false);
        if (!thumbnail)
            RememberPreview(url, data);
        return bitmap;
    }

    internal async Task<(Bitmap Bitmap, GifAnimation? Animation)> LoadAnimatedPreviewAsync(Uri url, int width,
        int height, int decodeSize, CancellationToken token)
    {
        byte[] data = await GetBytesAsync(url, false, token).ConfigureAwait(false);
        if (GifAnimation.IsGif(data))
        {
            var first = await Task.Run(() => OpenAnimation(data, decodeSize), token).ConfigureAwait(false);
            if (first is { } animated)
            {
                if (token.IsCancellationRequested)
                {
                    animated.Bitmap.Dispose();
                    animated.Animation.Dispose();
                    token.ThrowIfCancellationRequested();
                }

                RememberPreview(url, data);
                return animated;
            }
        }

        var bitmap = await DecodeCachedAsync(url, data, width, height, decodeSize, token).ConfigureAwait(false);
        RememberPreview(url, data);
        return (bitmap, null);
    }

    private static (Bitmap Bitmap, GifAnimation Animation)? OpenAnimation(byte[] data, int decodeSize)
    {
        if (GifAnimation.TryOpen(data, decodeSize) is not { } animation)
            return null;
        try
        {
            return (animation.DecodeNext(), animation);
        }
        catch (InvalidDataException)
        {
            animation.Dispose();
            return null;
        }
        catch
        {
            animation.Dispose();
            throw;
        }
    }

    private void RememberPreview(Uri url, byte[] data)
    {
        if (data.Length <= PreviewCacheLimit)
        {
            lock (_sync)
            {
                if (!_disposed)
                    _lastPreview = (url, data);
            }
        }
    }

    internal Stream? TryOpenCachedPreview(Uri url)
    {
        lock (_sync)
            return _lastPreview is { } preview && preview.Url == url
                ? new MemoryStream(preview.Data, writable: false)
                : null;
    }

    public async Task<Bitmap?> LoadCachedThumbnailAsync(Uri url, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return TryGet(url) is { } data
            ? await DecodeCachedAsync(url, data, 0, 0, 360, cancellationToken).ConfigureAwait(false)
            : null;
    }

    // Cache-only access for explicit similarity checks. Callers must treat the bytes as immutable.
    internal byte[]? TryGetCachedThumbnailBytes(Uri url) => TryGet(url);

    public async Task PrefetchThumbnailAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGet(uri) is not null || !await _prefetchSlot.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return;
        try
        {
            using var bitmap = await LoadAsync(uri, 0, 0, 64, true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or ArgumentException)
        {
            // Prefetch is optional. The visible control can retry and display a useful error later.
        }
        finally
        {
            _prefetchSlot.Release();
        }
    }

    private async Task<byte[]> GetBytesAsync(Uri url, bool thumbnail, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = (url, thumbnail);
        Download download;
        bool start = false;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!thumbnail && _lastPreview is { } preview && preview.Url == url)
                return preview.Data;
            if (TryGet(url) is { } cached)
                return cached;
            if (!_downloads.TryGetValue(key, out download!))
            {
                download = new Download(thumbnail, _shutdown.Token);
                _downloads.Add(key, download);
                start = true;
            }
            download.Waiters++;
        }
        if (start)
            _ = RunDownloadAsync(key, download);
        try
        {
            byte[] data = await download.Completion.Task.WaitAsync(token).ConfigureAwait(false);
            if (thumbnail && data.Length > ThumbnailLimit)
                throw new InvalidDataException("Image exceeds the thumbnail download limit.");
            return data;
        }
        finally
        {
            lock (_sync)
            {
                download.Waiters--;
                if (download.Waiters == 0 && !download.Completion.Task.IsCompleted)
                {
                    if (_downloads.TryGetValue(key, out var current) && ReferenceEquals(current, download))
                        _downloads.Remove(key);
                    download.Cancellation.Cancel();
                }
            }
        }
    }

    private async Task RunDownloadAsync((Uri Url, bool Thumbnail) key, Download download)
    {
        Uri url = key.Url;
        var slots = key.Thumbnail ? _thumbnailSlots : _previewSlots;
        bool acquired = false;
        try
        {
            await slots.WaitAsync(download.Cancellation.Token).ConfigureAwait(false);
            acquired = true;
            download.Cancellation.CancelAfter(TimeSpan.FromSeconds(25));
            byte[] data = await DownloadAsync(url, download.Limit, download.Cancellation.Token).ConfigureAwait(false);
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                download.Cancellation.Token.ThrowIfCancellationRequested();
                if (key.Thumbnail)
                    Remember(url, data);
                download.Completion.TrySetResult(data);
            }
        }
        catch (OperationCanceledException)
        {
            download.Completion.TrySetCanceled();
        }
        catch (Exception error)
        {
            download.Completion.TrySetException(error);
            _ = download.Completion.Task.Exception;
        }
        finally
        {
            if (acquired)
                slots.Release();
            lock (_sync)
            {
                if (_downloads.TryGetValue(key, out var current) && ReferenceEquals(current, download))
                    _downloads.Remove(key);
                download.Cancellation.Dispose();
            }
        }
    }

    private async Task<Bitmap> DecodeCachedAsync(Uri url, byte[] data, int width, int height,
        int decodeSize, CancellationToken token)
    {
        try
        {
            return await DecodeAsync(data, width, height, decodeSize, token).ConfigureAwait(false);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (_cached.TryGetValue(url, out var node) && ReferenceEquals(node.Value.Data, data))
                {
                    _cached.Remove(url);
                    _recent.Remove(node);
                    _cacheSize -= data.Length;
                }
            }
            throw;
        }
    }

    private static async Task<Bitmap> DecodeAsync(byte[] data, int width, int height,
        int decodeSize, CancellationToken cancellationToken)
    {
        // A cache hit can complete on the UI thread. Decode off the UI thread in all cases.
        var bitmap = await Task.Run(() =>
        {
            using var stream = new MemoryStream(data, writable: false);
            return height > width
                ? Bitmap.DecodeToHeight(stream, Math.Min(height, decodeSize), BitmapInterpolationMode.MediumQuality)
                : Bitmap.DecodeToWidth(stream, width > 0 ? Math.Min(width, decodeSize) : decodeSize,
                    BitmapInterpolationMode.MediumQuality);
        }, cancellationToken).ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested)
        {
            bitmap.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return bitmap;
    }

    private async Task<byte[]> DownloadAsync(Uri url, int limit, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                if (attempt < 2 && (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= 500))
                {
                    var retry = response.Headers.RetryAfter;
                    var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromMilliseconds(250 * (attempt + 1));
                    if (delay <= TimeSpan.FromSeconds(3))
                    {
                        response.Dispose();
                        await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, token).ConfigureAwait(false);
                        continue;
                    }
                }
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not null)
                    throw new InvalidDataException("Image request received only part of the file.");
                return await ReadImageAsync(response.Content, limit, token).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (attempt < 2 && error.StatusCode is null)
            {
                await Task.Delay(250 * (attempt + 1), token).ConfigureAwait(false);
            }
            catch (IOException) when (attempt < 2)
            {
                await Task.Delay(250 * (attempt + 1), token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]> ReadImageAsync(HttpContent content, int limit, CancellationToken token)
    {
        var length = content.Headers.ContentLength;
        if (length > limit)
            throw new InvalidDataException("Image exceeds the download limit.");
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var copy = new MemoryStream(length is > 0 ? (int)length.Value : 0);
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                if (copy.Length + read > limit)
                    throw new InvalidDataException("Image exceeds the download limit.");
                copy.Write(buffer, 0, read);
            }
            if (length.HasValue && copy.Length != length.Value)
                throw new HttpRequestException("Image download ended before its declared length.");
            return copy.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private byte[]? TryGet(Uri url)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_cached.TryGetValue(url, out var node))
                return null;
            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value.Data;
        }
    }

    private void Remember(Uri url, byte[] data)
    {
        if (_cached.ContainsKey(url))
            return;
        _cached.Add(url, _recent.AddFirst((url, data)));
        _cacheSize += data.Length;
        while ((_cacheSize > CacheLimit || _cached.Count > 256) && _recent.Last is { } last)
        {
            _cached.Remove(last.Value.Url);
            _recent.RemoveLast();
            _cacheSize -= last.Value.Data.Length;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _cached.Clear();
            _recent.Clear();
            _lastPreview = null;
            _cacheSize = 0;
        }
        _shutdown.Cancel();
        client.Dispose();
        _shutdown.Dispose();
    }

    private sealed class Download(bool thumbnail, CancellationToken shutdown)
    {
        public int Limit { get; } = thumbnail ? ThumbnailLimit : 48 * 1024 * 1024;
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        public TaskCompletionSource<byte[]> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters { get; set; }
    }
}
