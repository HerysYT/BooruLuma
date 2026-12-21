using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using SkiaSharp;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

// End to end: posts with different files whose thumbnails show the same picture end up in one tile.
public class VisualDuplicateGalleryTests
{
    [AvaloniaFact]
    public async Task Same_picture_uploaded_twice_becomes_one_tile_with_a_copies_badge()
    {
        var previous = BooruNav.App.Services;
        var handler = new Handler();
        using var http = new HttpClient(handler);
        using var images = new ImageLoader(http);
        using var nozomi = new NozomiClient(http);
        SetServices(new Services(previous, images));
        try
        {
            var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
            model.SetGroupDuplicates(true);
            await model.SearchAsync();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Tiles(model).Length != 2 && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }

            var tiles = Tiles(model);
            tiles.Select(tile => tile.Post.Id).ShouldBe([2u, 3u]);
            tiles[0].HasCopies.ShouldBeTrue();
            model.GetCopies(tiles[0].Post).Select(post => post.Id).ShouldBe([2u, 1u]);
        }
        finally { SetServices(previous); }
    }

    private static GalleryTile[] Tiles(MainViewModel model) => model.Rows.SelectMany(row => row.Tiles).ToArray();

    private static void SetServices(IServiceProvider services) =>
        typeof(BooruNav.App).GetProperty(nameof(BooruNav.App.Services), BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, services);

    private static byte[] Picture(int size, bool moved, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(size, size);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint
            {
                Shader = SKShader.CreateLinearGradient(new(0, 0), new(size, size),
                    [SKColors.MidnightBlue, SKColors.Orange], SKShaderTileMode.Clamp)
            };
            canvas.DrawRect(0, 0, size, size, paint);
            using var dot = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawCircle(size * (moved ? 0.75f : 0.3f), size * 0.35f, size * 0.18f, dot);
        }
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(format, 85).ToArray();
    }

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            byte[]? image = path switch
            {
                "/t1.jpg" => Picture(150, false, SKEncodedImageFormat.Jpeg),
                "/t2.png" => Picture(250, false, SKEncodedImageFormat.Png),
                "/t3.jpg" => Picture(150, true, SKEncodedImageFormat.Jpeg),
                _ => null
            };
            if (image is not null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) });
            if (request.RequestUri.Host == "img.invalid")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var page = request.RequestUri.Query.Contains("pid=0") ? new[]
            {
                Post(1, "a.jpg", "t1.jpg", 1000), Post(2, "b.png", "t2.png", 2000), Post(3, "c.jpg", "t3.jpg", 1000)
            } : [];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(page), Encoding.UTF8, "application/json")
            });
        }

        private static object Post(int id, string file, string thumb, int size) => new
        {
            id, file_url = "https://img.invalid/" + file, preview_url = "https://img.invalid/" + thumb,
            width = size, height = size, rating = "s"
        };
    }

    private sealed class Services(IServiceProvider previous, ImageLoader images) : IServiceProvider
    {
        public object? GetService(Type type)
        {
            if (type == typeof(DownloadFolderStore)) return null;
            return type == typeof(ImageLoader) ? images : previous.GetService(type);
        }
    }
}
