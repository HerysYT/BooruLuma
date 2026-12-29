using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using KinoshitaProductions.BooruNav.Controls;
using KinoshitaProductions.BooruNav.Gallery;
using Shouldly;

namespace KinoshitaProductions.BooruNav.UiTests;

public sealed class ImageResilienceTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jqioAAAAASUVORK5CYII=");

    [AvaloniaFact]
    public async Task ImageLoader_header_timeout_retries_on_new_connection_and_slow_body_completes()
    {
        using var handler = new HeaderTimeoutThenSlowBodyHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var loader = new ImageLoader(http)
        {
            HeaderTimeout = TimeSpan.FromMilliseconds(60),
            StallTimeout = TimeSpan.FromMilliseconds(200),
            RetryBaseDelay = TimeSpan.FromMilliseconds(1)
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var bitmap = await loader.LoadAsync(new Uri("https://fixture.invalid/slow.png"), 0, 0, 64, false, timeout.Token);

        bitmap.PixelSize.Width.ShouldBe(64);
        handler.Attempts.ShouldBe(2);
        handler.ConnectionCloseFlags.ShouldBe([null, true]);
    }

    [AvaloniaFact]
    public async Task ImageLoader_user_cancellation_stops_header_wait_immediately()
    {
        using var handler = new HangingHeaderHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var loader = new ImageLoader(http)
        {
            HeaderTimeout = TimeSpan.FromSeconds(10),
            RetryBaseDelay = TimeSpan.FromMilliseconds(1)
        };
        using var user = new CancellationTokenSource();

        var watch = Stopwatch.StartNew();
        var pending = loader.LoadAsync(new Uri("https://fixture.invalid/hang.png"), 0, 0, 64, false, user.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        user.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => pending);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        handler.Attempts.ShouldBe(1);
    }

    [AvaloniaFact]
    public async Task ImageLoader_body_stall_retries_and_recovers()
    {
        using var handler = new StallingBodyThenSuccessHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var loader = new ImageLoader(http)
        {
            HeaderTimeout = TimeSpan.FromSeconds(5),
            StallTimeout = TimeSpan.FromMilliseconds(60),
            RetryBaseDelay = TimeSpan.FromMilliseconds(1)
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var bitmap = await loader.LoadAsync(new Uri("https://fixture.invalid/stall.png"), 0, 0, 64, false, timeout.Token);

        bitmap.PixelSize.Width.ShouldBe(64);
        handler.Attempts.ShouldBe(2);
        handler.ConnectionCloseFlags.ShouldBe([null, true]);
    }

    [AvaloniaFact]
    public async Task RemoteImage_keeps_retrying_transient_failures_while_visible_even_with_fallback()
    {
        var originalDelays = RemoteImage.RetryDelays;
        RemoteImage.RetryDelays = [TimeSpan.FromMilliseconds(15), TimeSpan.FromMilliseconds(15)];
        using var handler = new CountingStatusHandler(failCount: 4, HttpStatusCode.Forbidden);
        using var http = new HttpClient(handler, disposeHandler: false);
        using var loader = new ImageLoader(http) { RetryBaseDelay = TimeSpan.FromMilliseconds(1) };
        var remote = new RemoteImage(loader);
        var window = new Window { Content = remote };
        window.Show();
        try
        {
            var image = remote.Children.OfType<Image>().Single();
            var retryButton = remote.Children.OfType<Button>().Single();
            var sawRetryButton = false;
            retryButton.PropertyChanged += (_, e) =>
            {
                if (e.Property == Avalonia.Visual.IsVisibleProperty && retryButton.IsVisible)
                    sawRetryButton = true;
            };

            remote.Request = new ImageRequest(
                new Uri("https://fixture.invalid/main.png"),
                new Uri("https://fixture.invalid/fallback.png"));

            await WaitForAsync(() => image.Source is not null);
            // The other picture fills the empty screen, and the main one still replaces it later.
            await WaitForAsync(() => handler.MainRequests == 5 && !retryButton.IsVisible);
            sawRetryButton.ShouldBeTrue();
            handler.FallbackRequests.ShouldBe(1);
        }
        finally
        {
            window.Close();
            RemoteImage.RetryDelays = originalDelays;
        }
    }

    [AvaloniaFact]
    public async Task RemoteImage_stops_immediately_on_permanent_errors()
    {
        var originalDelays = RemoteImage.RetryDelays;
        RemoteImage.RetryDelays = [TimeSpan.FromMilliseconds(15)];
        try
        {
            foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.Gone, HttpStatusCode.PartialContent })
            {
                using var handler = new PermanentStatusHandler(status);
                using var http = new HttpClient(handler, disposeHandler: false);
                using var loader = new ImageLoader(http) { RetryBaseDelay = TimeSpan.FromMilliseconds(1) };
                var remote = new RemoteImage(loader);
                var window = new Window { Content = remote };
                window.Show();
                try
                {
                    var retryButton = remote.Children.OfType<Button>().Single();
                    remote.Request = new ImageRequest(new Uri("https://fixture.invalid/gone.png"));

                    await WaitForAsync(() => retryButton.IsVisible);
                    await Task.Delay(75);
                    handler.Requests.ShouldBe(1);
                }
                finally
                {
                    window.Close();
                }
            }
        }
        finally
        {
            RemoteImage.RetryDelays = originalDelays;
        }
    }

    [AvaloniaFact]
    public async Task RemoteImage_falls_back_when_primary_image_is_missing()
    {
        var originalDelays = RemoteImage.RetryDelays;
        RemoteImage.RetryDelays = [TimeSpan.FromMilliseconds(15)];
        using var handler = new MissingPrimaryHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var loader = new ImageLoader(http) { RetryBaseDelay = TimeSpan.FromMilliseconds(1) };
        var remote = new RemoteImage(loader);
        var window = new Window { Content = remote };
        window.Show();
        try
        {
            var image = remote.Children.OfType<Image>().Single();
            remote.Request = new ImageRequest(
                new Uri("https://fixture.invalid/missing.png"),
                new Uri("https://fixture.invalid/fallback.png"));

            await WaitForAsync(() => image.Source is not null);
            handler.PrimaryRequests.ShouldBe(1);
            handler.FallbackRequests.ShouldBe(1);
        }
        finally
        {
            window.Close();
            RemoteImage.RetryDelays = originalDelays;
        }
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class HeaderTimeoutThenSlowBodyHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public List<bool?> ConnectionCloseFlags { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var attempt = ++Attempts;
            ConnectionCloseFlags.Add(request.Headers.ConnectionClose);
            if (attempt == 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);

            var content = new StreamContent(new TrickleStream(OnePixelPng, chunkSize: 16, delayPerChunk: TimeSpan.FromMilliseconds(60)));
            content.Headers.ContentLength = OnePixelPng.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class HangingHeaderHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Attempts++;
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StallingBodyThenSuccessHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public List<bool?> ConnectionCloseFlags { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var attempt = ++Attempts;
            ConnectionCloseFlags.Add(request.Headers.ConnectionClose);
            if (attempt == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new StallingStream())
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(OnePixelPng)
            });
        }
    }

    private sealed class CountingStatusHandler(int failCount, HttpStatusCode failureStatus) : HttpMessageHandler
    {
        public int MainRequests { get; private set; }
        public int FallbackRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/fallback.png")
            {
                FallbackRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(OnePixelPng)
                });
            }

            var count = ++MainRequests;
            if (count <= failCount)
                return Task.FromResult(new HttpResponseMessage(failureStatus));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(OnePixelPng)
            });
        }
    }

    private sealed class PermanentStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(OnePixelPng) };
            if (status == HttpStatusCode.PartialContent)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, OnePixelPng.Length - 1, OnePixelPng.Length + 10);
            return Task.FromResult(response);
        }
    }

    private sealed class MissingPrimaryHandler : HttpMessageHandler
    {
        public int PrimaryRequests { get; private set; }
        public int FallbackRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/missing.png")
            {
                PrimaryRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            FallbackRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(OnePixelPng)
            });
        }
    }

    private sealed class TrickleStream(byte[] bytes, int chunkSize, TimeSpan delayPerChunk) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= bytes.Length) return 0;
            await Task.Delay(delayPerChunk, cancellationToken);
            var count = Math.Min(chunkSize, Math.Min(buffer.Length, bytes.Length - _position));
            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
