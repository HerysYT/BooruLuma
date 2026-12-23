using System;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using KinoshitaProductions.BooruNav.Controls;
using KinoshitaProductions.BooruNav.Gallery;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public sealed class ImageLoadingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly Uri Thumbnail = new("https://fixture.invalid/thumbnail.webp");

    [AvaloniaFact]
    public async Task Concurrent_controls_share_download_but_own_their_bitmaps_and_cancellation()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ImageHandler(async (_, _, token) =>
        {
            await release.Task.WaitAsync(token);
            return ImageResponse();
        });
        using var loader = new ImageLoader(new HttpClient(handler, false));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = loader.LoadAsync(Thumbnail, 0, 0, 360, true, cancelled.Token);
        await WaitForAsync(() => handler.Count == 1);
        var second = loader.LoadAsync(Thumbnail, 0, 0, 360, true, Token);
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => first);

        release.SetResult();
        using var bitmap = await second.WaitAsync(TimeSpan.FromSeconds(5), Token);
        using var cached = await loader.LoadAsync(Thumbnail, 0, 0, 360, true, Token);
        cached.ShouldNotBeSameAs(bitmap);
        handler.Count.ShouldBe(1);
    }

    [AvaloniaFact]
    public async Task Prefetch_and_visible_control_share_the_same_download_and_cache()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ImageHandler(async (_, _, token) =>
        {
            await release.Task.WaitAsync(token);
            return ImageResponse();
        });
        using var loader = new ImageLoader(new HttpClient(handler, false));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var prefetch = loader.PrefetchThumbnailAsync(Thumbnail, cancelled.Token);
        await WaitForAsync(() => handler.Count == 1);
        var visible = loader.LoadAsync(Thumbnail, 0, 0, 360, true, Token);
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => prefetch);
        release.SetResult();

        using var bitmap = await visible.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await loader.PrefetchThumbnailAsync(Thumbnail, Token);
        using var cached = await loader.LoadCachedThumbnailAsync(Thumbnail, Token);
        cached.ShouldNotBeNull();
        handler.Count.ShouldBe(1);
    }

    [AvaloniaFact]
    public async Task Full_preview_does_not_inherit_a_concurrent_thumbnail_download_limit()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] data = new byte[2 * 1024 * 1024 + 1];
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jqioAAAAASUVORK5CYII=")
            .CopyTo(data, 0);
        using var handler = new ImageHandler(async (_, _, token) =>
        {
            await release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        });
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var thumbnail = loader.LoadAsync(Thumbnail, 0, 0, 360, true, Token);
        var preview = loader.LoadAsync(Thumbnail, 0, 0, 1080, false, Token);
        try
        {
            await WaitForAsync(() => handler.Count == 2);
        }
        finally
        {
            release.TrySetResult();
        }
        await Should.ThrowAsync<InvalidDataException>(() => thumbnail);
        using var bitmap = await preview;
        handler.Count.ShouldBe(2);
    }

    [AvaloniaFact]
    public async Task Cancelling_the_last_waiter_stops_transport_and_allows_a_fresh_request()
    {
        var transportCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ImageHandler(async (call, _, token) =>
        {
            if (call == 1)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    transportCancelled.TrySetResult();
                    throw;
                }
            }
            return ImageResponse();
        });
        using var loader = new ImageLoader(new HttpClient(handler, false));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loading = loader.LoadAsync(Thumbnail, 0, 0, 360, true, cancelled.Token);
        await WaitForAsync(() => handler.Count == 1);
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => loading);
        await transportCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        using var bitmap = await loader.LoadAsync(Thumbnail, 0, 0, 360, true, Token);
        handler.Count.ShouldBe(2);
    }

    [AvaloniaFact]
    public async Task One_prefetch_leaves_five_download_slots_for_visible_images()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ImageHandler(async (_, _, token) =>
        {
            await release.Task.WaitAsync(token);
            return ImageResponse();
        });
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var prefetch = loader.PrefetchThumbnailAsync(Thumbnail, Token);
        await WaitForAsync(() => handler.Count == 1);
        await loader.PrefetchThumbnailAsync(new Uri("https://fixture.invalid/skipped"), Token);
        handler.Count.ShouldBe(1);
        var visible = Enumerable.Range(0, 5).Select(index => loader.LoadAsync(
            new Uri($"https://fixture.invalid/visible-{index}"), 0, 0, 360, true, Token)).ToArray();
        try
        {
            await WaitForAsync(() => handler.Count == 6);
        }
        finally
        {
            release.TrySetResult();
        }
        foreach (var bitmap in await Task.WhenAll(visible))
            bitmap.Dispose();
        await prefetch;
        handler.Count.ShouldBe(6);
    }

    [AvaloniaFact]
    public async Task Reopening_a_recent_preview_avoids_a_second_http_request()
    {
        using var handler = new ImageHandler((_, _, _) => Task.FromResult(ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var other = new Uri("https://fixture.invalid/another-image.webp");
        using var first = await loader.LoadAsync(Thumbnail, 0, 0, 1080, false, Token);
        using var second = await loader.LoadAsync(Thumbnail, 0, 0, 720, false, Token);
        handler.Count.ShouldBe(1);
        ReferenceEquals(first, second).ShouldBeFalse();

        using var different = await loader.LoadAsync(other, 0, 0, 1080, false, Token);
        using var previous = await loader.LoadAsync(Thumbnail, 0, 0, 1080, false, Token);
        handler.Count.ShouldBe(2);
    }

    [AvaloniaFact]
    public async Task Album_pages_downloaded_ahead_open_without_another_request()
    {
        using var handler = new ImageHandler((_, uri, _) => Task.FromResult(uri.AbsolutePath == "/2"
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        Uri Page(int number) => new("https://fixture.invalid/" + number);
        await loader.PrefetchPreviewsAsync([Page(1), Page(2), Page(3)], Token);
        handler.Count.ShouldBe(3);
        using var first = await loader.LoadAsync(Page(1), 0, 0, 360, false, Token);
        using var third = await loader.LoadAsync(Page(3), 0, 0, 360, false, Token);
        handler.Count.ShouldBe(3);
    }

    [AvaloniaFact]
    public async Task Partial_preview_is_rejected_even_when_the_image_can_be_decoded()
    {
        using var handler = new ImageHandler((_, _, _) =>
        {
            var response = ImageResponse();
            response.StatusCode = HttpStatusCode.PartialContent;
            return Task.FromResult(response);
        });
        using var loader = new ImageLoader(new HttpClient(handler, false));
        await Should.ThrowAsync<InvalidDataException>(() => loader.LoadAsync(Thumbnail, 0, 0, 1080, false, Token));
        handler.Count.ShouldBe(1);
    }

    [AvaloniaFact]
    public async Task Full_preview_starts_while_all_thumbnail_slots_are_occupied()
    {
        var releaseThumbnails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ImageHandler(async (_, uri, token) =>
        {
            if (uri.AbsolutePath.StartsWith("/thumbnail-", StringComparison.Ordinal))
                await releaseThumbnails.Task.WaitAsync(token);
            return ImageResponse();
        });
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var thumbnails = Enumerable.Range(0, 6).Select(index => loader.LoadAsync(
            new Uri($"https://fixture.invalid/thumbnail-{index}"), 0, 0, 360, true, Token)).ToArray();
        try
        {
            await WaitForAsync(() => handler.Count == 6);
            using var preview = await loader.LoadAsync(new Uri("https://fixture.invalid/full-preview"),
                0, 0, 1080, false, Token).WaitAsync(TimeSpan.FromSeconds(5), Token);

            handler.Count.ShouldBe(7);
            thumbnails.ShouldAllBe(task => !task.IsCompleted);
        }
        finally
        {
            releaseThumbnails.TrySetResult();
            foreach (var bitmap in await Task.WhenAll(thumbnails))
                bitmap.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task Transient_http_status_is_retried(int status)
    {
        using var handler = new ImageHandler((call, _, _) => Task.FromResult(call == 1
            ? new HttpResponseMessage((HttpStatusCode)status) : ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        using var bitmap = await loader.LoadAsync(Thumbnail, 0, 0, 360, true, Token);
        handler.Count.ShouldBe(2);
    }

    [AvaloniaFact]
    public async Task Transport_error_is_retried_and_persistent_failure_is_bounded()
    {
        using var handler = new ImageHandler((_, _, _) => throw new HttpRequestException("fixture transport failure"));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        await Should.ThrowAsync<HttpRequestException>(() => loader.LoadAsync(Thumbnail, 0, 0, 360, true, Token));
        handler.Count.ShouldBe(3);
    }

    [AvaloniaFact]
    public async Task Prefetch_absorbs_missing_and_oversized_media_without_poisoning_the_cache()
    {
        using var handler = new ImageHandler((call, _, _) => Task.FromResult(call switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.NotFound),
            2 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[2 * 1024 * 1024 + 1]) },
            _ => ImageResponse()
        }));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        await loader.PrefetchThumbnailAsync(Thumbnail, Token);
        await loader.PrefetchThumbnailAsync(Thumbnail, Token);
        using var absent = await loader.LoadCachedThumbnailAsync(Thumbnail, Token);
        absent.ShouldBeNull();
        using var visible = await loader.LoadAsync(Thumbnail, 0, 0, 360, true, Token);
        handler.Count.ShouldBe(3);
    }

    [AvaloniaFact]
    public async Task Retry_button_recovers_the_same_request_and_does_not_click_the_parent_tile()
    {
        using var handler = new ImageHandler((call, _, _) => Task.FromResult(call == 1
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var remote = new RemoteImage(loader) { IsThumbnail = true };
        int tileClicks = 0;
        var tile = new Button { Content = remote };
        tile.Click += (_, _) => tileClicks++;
        var window = new Window { Content = tile };
        window.Show();
        try
        {
            remote.Request = new ImageRequest(Thumbnail);
            var retry = remote.Children.OfType<Button>().Single();
            await WaitForAsync(() => retry.IsVisible);
            retry.Focusable.ShouldBeTrue();
            AutomationProperties.GetName(retry).ShouldNotBeNullOrWhiteSpace();
            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var image = remote.Children.OfType<Image>().Single();
            await WaitForAsync(() => image.Source is not null);
            retry.IsVisible.ShouldBeFalse();
            tileClicks.ShouldBe(0);
            handler.Count.ShouldBe(2);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Image_keeps_trying_by_itself_after_dropped_connections_and_refusals(bool thumbnail)
    {
        var delays = RemoteImage.RetryDelays;
        RemoteImage.RetryDelays = [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)];
        using var handler = new ImageHandler((call, _, _) => call switch
        {
            // A cut connection is already repeated three times by the loader itself.
            <= 3 => throw new IOException("fixture connection reset"),
            4 or 5 or 6 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)),
            _ => Task.FromResult(ImageResponse())
        });
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var remote = new RemoteImage(loader) { IsThumbnail = thumbnail };
        var window = new Window { Content = remote };
        window.Show();
        try
        {
            remote.Request = new ImageRequest(Thumbnail);
            var image = remote.Children.OfType<Image>().Single();
            await WaitForAsync(() => image.Source is not null);
            handler.Count.ShouldBe(7);
            remote.Children.OfType<Button>().Single().IsVisible.ShouldBeFalse();
            remote.Children.OfType<TextBlock>().Single().Text.ShouldBeNullOrEmpty();
        }
        finally
        {
            RemoteImage.RetryDelays = delays;
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Successfully_loaded_fallback_does_not_show_a_retry_over_the_image(bool thumbnail)
    {
        var fallback = new Uri("https://fixture.invalid/fallback.webp");
        using var handler = new ImageHandler((_, uri, _) => Task.FromResult(uri == Thumbnail
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var remote = new RemoteImage(loader) { IsThumbnail = thumbnail };
        var window = new Window { Content = remote };
        window.Show();
        try
        {
            remote.Request = new ImageRequest(Thumbnail, fallback);
            var image = remote.Children.OfType<Image>().Single();
            await WaitForAsync(() => image.Source is not null);

            remote.Children.OfType<Button>().Single().IsVisible.ShouldBeFalse();
            remote.Children.OfType<TextBlock>().Single().Text.ShouldBeNullOrEmpty();
            handler.Count.ShouldBe(2);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Failed_primary_keeps_a_cached_preview_without_a_retry_overlay()
    {
        var primaryResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallback = new Uri("https://fixture.invalid/cached-fallback.webp");
        using var handler = new ImageHandler((_, uri, token) => uri == Thumbnail
            ? primaryResponse.Task.WaitAsync(token) : Task.FromResult(ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        using var cached = await loader.LoadAsync(fallback, 0, 0, 360, true, Token);
        var remote = new RemoteImage(loader);
        var window = new Window { Content = remote };
        window.Show();
        try
        {
            remote.Request = new ImageRequest(Thumbnail, fallback);
            var image = remote.Children.OfType<Image>().Single();
            await WaitForAsync(() => image.Source is not null);
            primaryResponse.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            await WaitForAsync(() => primaryResponse.Task.IsCompleted && handler.Count == 2);
            // Let the primary failure reach the control after its cached preview is visible.
            await Task.Delay(50, Token);

            image.Source.ShouldNotBeNull();
            remote.Children.OfType<Button>().Single().IsVisible.ShouldBeFalse();
            remote.Children.OfType<TextBlock>().Single().Text.ShouldBeNullOrEmpty();
        }
        finally
        {
            primaryResponse.TrySetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Original_keeps_the_light_image_visible_until_it_arrives(bool fails)
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new Uri("https://fixture.invalid/original.png");
        using var handler = new ImageHandler((_, uri, token) => uri == original
            ? release.Task.WaitAsync(token) : Task.FromResult(ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var remote = new RemoteImage(loader) { Request = new ImageRequest(Thumbnail) };
        var window = new Window { Content = remote };
        window.Show();
        try
        {
            var image = remote.Children.OfType<Image>().Single();
            await WaitForAsync(() => image.Source is not null);
            var light = image.Source;
            remote.Request = new ImageRequest(original, Thumbnail, IsOriginal: true);
            image.Source.ShouldBeSameAs(light);
            var progress = remote.Children.OfType<ProgressBar>().Single();
            progress.IsVisible.ShouldBeTrue();

            release.SetResult(fails ? new HttpResponseMessage(HttpStatusCode.NotFound) : ImageResponse());
            await WaitForAsync(() => !progress.IsVisible);
            image.Source.ShouldNotBeNull();
            ReferenceEquals(image.Source, light).ShouldBe(fails);
            remote.Children.OfType<Button>().Single().IsVisible.ShouldBe(fails);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Animation_keeps_the_cover_then_its_still_picture_and_plays_every_frame()
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var still = new Uri("https://fixture.invalid/still.png");
        var zip = new Uri("https://fixture.invalid/frames.zip#ugoira=20,20");
        using var handler = new ImageHandler((_, uri, token) => uri.AbsolutePath == zip.AbsolutePath
            ? release.Task.WaitAsync(token) : Task.FromResult(ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var remote = new RemoteImage(loader) { Request = new ImageRequest(Thumbnail) };
        var window = new Window { Content = remote };
        window.Show();
        try
        {
            var image = remote.Children.OfType<Image>().Single();
            await WaitForAsync(() => image.Source is not null);
            var cover = image.Source;
            remote.Request = new ImageRequest(zip, still, AnimateGif: true) { Replaces = Thumbnail };
            image.Source.ShouldBeSameAs(cover);
            await WaitForAsync(() => !ReferenceEquals(image.Source, cover));
            remote.Children.OfType<ProgressBar>().Single().IsVisible.ShouldBeTrue();

            var frame = await ImageResponse().Content.ReadAsByteArrayAsync(Token);
            using var output = new MemoryStream();
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var name in new[] { "000000.png", "000001.png" })
                {
                    using var entry = archive.CreateEntry(name).Open();
                    entry.Write(frame);
                }
            var before = image.Source;
            release.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(output.ToArray()) });
            for (var step = 0; step < 3; step++)
            {
                await WaitForAsync(() => !ReferenceEquals(image.Source, before));
                before = image.Source;
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Zoom_keeps_the_touched_point_stays_inside_the_image_and_resets_with_the_next_image()
    {
        using var handler = new ImageHandler((_, _, _) => Task.FromResult(ImageResponse()));
        using var loader = new ImageLoader(new HttpClient(handler, false));
        var remote = new RemoteImage(loader) { Request = new ImageRequest(Thumbnail) };
        var zoom = new ZoomGestureRecognizer { Image = remote };
        var surface = new Border { Child = remote, Background = Avalonia.Media.Brushes.Black };
        surface.GestureRecognizers.Add(zoom);
        var window = new Window { Width = 400, Height = 400, Content = surface };
        window.Show();
        try
        {
            var image = remote.Children.OfType<Image>().Single();
            await WaitForAsync(() => image.Source is not null);
            Matrix Current() => image.RenderTransform?.Value ?? Matrix.Identity;

            remote.ZoomAt(new Point(300, 200), 2);
            // The point under the finger, 100 px right of the center, has not moved.
            (new Point(100, 0) * Current()).X.ShouldBe(200 - 100, 0.01);
            window.MouseDown(new Point(200, 200), MouseButton.Left);
            window.MouseMove(new Point(230, 200), RawInputModifiers.LeftMouseButton);
            Current().M31.ShouldBe(-70, 0.01);
            window.MouseMove(new Point(2000, 200), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(2000, 200), MouseButton.Left);
            Current().M31.ShouldBe(200, 0.01);

            remote.Request = new ImageRequest(new Uri("https://fixture.invalid/original.png"), Thumbnail, IsOriginal: true);
            remote.IsZoomed.ShouldBeTrue();
            remote.Request = new ImageRequest(new Uri("https://fixture.invalid/next.webp"));
            remote.IsZoomed.ShouldBeFalse();
        }
        finally
        {
            window.Close();
        }
    }

    private static HttpResponseMessage ImageResponse() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jqioAAAAASUVORK5CYII="))
    };

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!predicate())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class ImageHandler(Func<int, Uri, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            response(Interlocked.Increment(ref _count), request.RequestUri!, token);
    }
}
