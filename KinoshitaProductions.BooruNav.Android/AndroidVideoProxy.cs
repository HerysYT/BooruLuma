using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.Media;
using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.Effect;
using AndroidX.Media3.Transformer;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Android;

internal static class AndroidVideoProxy
{
    private const long MaximumInputBytes = 1024L * 1024 * 1024;
    private const long MaximumCacheBytes = 512L * 1024 * 1024;
    private const long FreeSpaceReserve = 128L * 1024 * 1024;
    private static readonly SemaphoreSlim ConversionGate = new(1, 1);
    private static readonly HttpClient Client = new(new MediaRefererHandler(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }))
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static async Task<Uri> GetOrCreateAsync(Uri source, Action<double?> report, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        await ConversionGate.WaitAsync(token).ConfigureAwait(false);
        string? input = null;
        string? partial = null;
        try
        {
            var directory = Path.Combine(global::Android.App.Application.Context.CacheDir!.AbsolutePath, "video-1080p-v1");
            Directory.CreateDirectory(directory);
            var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.AbsoluteUri)));
            var completed = Path.Combine(directory, key + ".mp4");
            if (File.Exists(completed) && new FileInfo(completed).Length > 0)
            {
                File.SetLastWriteTimeUtc(completed, DateTime.UtcNow);
                return new Uri(completed);
            }

            PruneCache(directory, MaximumCacheBytes);
            // A process killed during preparation can leave only files in this private cache.
            foreach (var abandoned in Directory.EnumerateFiles(directory, "*.partial"))
                TryDelete(abandoned);
            input = Path.Combine(directory, key + ".input.partial");
            partial = Path.Combine(directory, key + ".mp4.partial");
            await DownloadAsync(source, input, report, token).ConfigureAwait(false);

            using var metadata = new MediaMetadataRetriever();
            metadata.SetDataSource(input);
            int.TryParse(metadata.ExtractMetadata(MetadataKey.VideoWidth), out int width);
            int.TryParse(metadata.ExtractMetadata(MetadataKey.VideoHeight), out int height);
            int.TryParse(metadata.ExtractMetadata(MetadataKey.VideoRotation), out int rotation);
            if (rotation % 180 != 0) (width, height) = (height, width);
            if (width <= 0 || height <= 0) throw new InvalidDataException("Unknown video dimensions.");
            var size = VideoPlaybackSize.Fit1080(width, height);

            await TranscodeAsync(input, partial, size.Width, size.Height,
                progress => report(progress.HasValue ? .3 + .7 * progress : null), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var outputSize = new FileInfo(partial).Length;
            if (outputSize == 0 || outputSize > MaximumCacheBytes)
                throw new InvalidDataException("The playback copy exceeds the cache limit.");
            PruneCache(directory, MaximumCacheBytes - outputSize);
            File.Move(partial, completed, overwrite: true);
            return new Uri(completed);
        }
        finally
        {
            if (input is not null) TryDelete(input);
            if (partial is not null) TryDelete(partial);
            ConversionGate.Release();
        }
    }

    private static async Task DownloadAsync(Uri source, string path, Action<double?> report, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;
        if (total > MaximumInputBytes) throw new IOException("The original video exceeds the preparation limit.");
        EnsureSpace(path, (total ?? 0) + MaximumCacheBytes + FreeSpaceReserve);
        await using var sourceStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        var buffer = new byte[81920];
        long written = 0;
        long nextReport = 0;
        while (true)
        {
            int length = await sourceStream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (length == 0) break;
            written += length;
            if (written > MaximumInputBytes) throw new IOException("The original video exceeds the preparation limit.");
            await output.WriteAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
            if (written < nextReport) continue;
            nextReport = written + 1024 * 1024;
            EnsureSpace(path, MaximumCacheBytes + FreeSpaceReserve);
            report(total is > 0 ? .3 * Math.Min(1, (double)written / total.Value) : null);
        }
    }

    private static async Task TranscodeAsync(string input, string output, int width, int height,
        Action<double?> report, CancellationToken token)
    {
        using var thread = new HandlerThread("BooruChan 1080p");
        thread.Start();
        using var handler = new Handler(thread.Looper!);
        Transformer? transformer = null;
        using var listener = new ExportListener();
        using var progress = new ProgressHolder();
        Task OnThread(Action action)
        {
            var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!handler.Post(() =>
            {
                try { action(); result.TrySetResult(); }
                catch (Exception error) { result.TrySetException(error); }
            })) result.TrySetException(new InvalidOperationException("The video conversion thread has stopped."));
            return result.Task;
        }

        try
        {
            await OnThread(() =>
            {
                token.ThrowIfCancellationRequested();
                using var media = MediaItem.FromUri(new Uri(input).AbsoluteUri);
                using var presentation = AndroidX.Media3.Effect.Presentation.CreateForWidthAndHeight(width, height,
                    AndroidX.Media3.Effect.Presentation.LayoutScaleToFit);
                using var effects = new Effects([], [presentation]);
                using var itemBuilder = new EditedMediaItem.Builder(media);
                using var item = itemBuilder.SetEffects(effects).Build();
                using var encoderBuilder = new DefaultEncoderFactory.Builder(global::Android.App.Application.Context);
                using var encoder = encoderBuilder.SetEnableFallback(true).Build();
                using var builder = new Transformer.Builder(global::Android.App.Application.Context);
                transformer = builder.SetLooper(thread.Looper!).SetVideoMimeType("video/avc")
                    .SetAudioMimeType("audio/mp4a-latm").SetEncoderFactory(encoder).AddListener(listener).Build();
                transformer.Start(item, output);
            }).ConfigureAwait(false);

            while (!listener.Completion.Task.IsCompleted)
            {
                await Task.WhenAny(listener.Completion.Task, Task.Delay(500, token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (listener.Completion.Task.IsCompleted) break;
                await OnThread(() =>
                {
                    int state = transformer!.GetProgress(progress);
                    report(state == Transformer.ProgressStateAvailable ? progress.Progress / 100d : null);
                    if (File.Exists(output) && new FileInfo(output).Length > MaximumCacheBytes)
                        throw new IOException("The playback copy exceeds the cache limit.");
                    EnsureSpace(output, FreeSpaceReserve);
                }).ConfigureAwait(false);
            }
            await listener.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await OnThread(() =>
                {
                    if (transformer is null) return;
                    try { transformer.Cancel(); }
                    finally { transformer.Dispose(); }
                }).ConfigureAwait(false);
            }
            finally
            {
                thread.QuitSafely();
                await Task.Run(() => thread.Join()).ConfigureAwait(false);
            }
        }
    }

    private static void EnsureSpace(string path, long required)
    {
        using var stats = new StatFs(Path.GetDirectoryName(path)!);
        if (stats.AvailableBytes < required) throw new IOException("Insufficient space for video preparation.");
    }

    private static void PruneCache(string directory, long limit)
    {
        var files = new DirectoryInfo(directory).EnumerateFiles("*.mp4").OrderBy(file => file.LastWriteTimeUtc).ToArray();
        long total = files.Sum(file => file.Length);
        foreach (var file in files)
        {
            if (total <= limit) break;
            long length = file.Length;
            file.Delete();
            total -= length;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class ExportListener : Java.Lang.Object, Transformer.IListener
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnCompleted(Composition composition, ExportResult result) => Completion.TrySetResult();
        public void OnError(Composition composition, ExportResult result, ExportException exception) =>
            Completion.TrySetException(new InvalidOperationException("Unable to prepare 1080p playback.", exception));
        public void OnFallbackApplied(Composition composition, TransformationRequest original, TransformationRequest fallback) { }
    }
}
