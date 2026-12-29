using System.IO.Compression;
using System.Resources;
using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using NSubstitute;
using Shouldly;
using SkiaSharp;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class DownloadedGalleryTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jqioAAAAASUVORK5CYII=");

    [Fact]
    public async Task Local_folder_lists_supported_media_newest_first_and_ignores_non_media_and_deep_subfolders()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("booruluma-offline-gallery-");
        try
        {
            var older = Path.Combine(directory.FullName, "old.png");
            var newer = Path.Combine(directory.FullName, "new.mp4");
            var avif = Path.Combine(directory.FullName, "mid.avif");
            var webm = Path.Combine(directory.FullName, "clip.webm");
            var ignoredText = Path.Combine(directory.FullName, "notes.txt");
            var ignoredJson = Path.Combine(directory.FullName, "history.json");
            var ignoredTemp = Path.Combine(directory.FullName, "partial.download");

            await File.WriteAllBytesAsync(older, OnePixelPng, token);
            await File.WriteAllBytesAsync(avif, [1, 2, 3], token);
            await File.WriteAllBytesAsync(webm, [1, 2, 3], token);
            await File.WriteAllBytesAsync(newer, [1, 2, 3], token);
            await File.WriteAllTextAsync(ignoredText, "ignore me", token);
            await File.WriteAllTextAsync(ignoredJson, "{}", token);
            await File.WriteAllTextAsync(ignoredTemp, "tmp", token);

            var albumDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "hitomi.la-500 album"));
            var page1 = Path.Combine(albumDir.FullName, "hitomi.la-500-1.png");
            var page2 = Path.Combine(albumDir.FullName, "hitomi.la-500-2.png");
            var page10 = Path.Combine(albumDir.FullName, "hitomi.la-500-10.png");
            await File.WriteAllBytesAsync(page10, OnePixelPng, token);
            await File.WriteAllBytesAsync(page2, OnePixelPng, token);
            await File.WriteAllBytesAsync(page1, OnePixelPng, token);
            await File.WriteAllTextAsync(Path.Combine(albumDir.FullName, "readme.txt"), "skip", token);

            // Second-level subfolder must never be scanned.
            var deepDir = Directory.CreateDirectory(Path.Combine(albumDir.FullName, "nested"));
            await File.WriteAllBytesAsync(Path.Combine(deepDir.FullName, "deep.png"), OnePixelPng, token);

            // Empty and non-media subfolders must be skipped.
            Directory.CreateDirectory(Path.Combine(directory.FullName, "empty-folder"));
            var textOnlyDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "docs"));
            await File.WriteAllTextAsync(Path.Combine(textOnlyDir.FullName, "info.txt"), "x", token);

            var baseTime = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(older, baseTime.AddMinutes(1));
            File.SetLastWriteTimeUtc(avif, baseTime.AddMinutes(2));
            File.SetLastWriteTimeUtc(webm, baseTime.AddMinutes(3));
            File.SetLastWriteTimeUtc(page1, baseTime.AddMinutes(4));
            File.SetLastWriteTimeUtc(page2, baseTime.AddMinutes(4));
            File.SetLastWriteTimeUtc(page10, baseTime.AddMinutes(5));
            Directory.SetLastWriteTimeUtc(albumDir.FullName, baseTime.AddMinutes(4));
            File.SetLastWriteTimeUtc(newer, baseTime.AddMinutes(6));

            using var snapshot = await DownloadedGallery.ReadLocalAsync(directory.FullName, token);

            snapshot.Items.Count.ShouldBe(5);
            snapshot.Items[0].Cover.Name.ShouldBe("new.mp4");
            snapshot.Items[0].IsVideo.ShouldBeTrue();
            snapshot.Items[0].IsAlbum.ShouldBeFalse();

            snapshot.Items[1].IsAlbum.ShouldBeTrue();
            snapshot.Items[1].PageCount.ShouldBe(3);
            snapshot.Items[1].Pages.Select(p => p.Name)
                .ShouldBe(["hitomi.la-500-1.png", "hitomi.la-500-2.png", "hitomi.la-500-10.png"]);
            snapshot.Items[1].Cover.Name.ShouldBe("hitomi.la-500-1.png");

            snapshot.Items[2].Cover.Name.ShouldBe("clip.webm");
            snapshot.Items[2].IsVideo.ShouldBeTrue();
            snapshot.Items[3].Cover.Name.ShouldBe("mid.avif");
            snapshot.Items[3].IsVideo.ShouldBeFalse();
            snapshot.Items[4].Cover.Name.ShouldBe("old.png");
            snapshot.Items[4].IsVideo.ShouldBeFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Storage_folder_reads_content_uris_orders_by_date_and_releases_handles()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Substitute.For<IStorageFolder>();
        var ignoredFile = CreateMockFile("notes.txt", "content://authority/tree/notes.txt", DateTimeOffset.UtcNow);
        var olderImage = CreateMockFile("first.webp", "content://authority/tree/first.webp",
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var newerVideo = CreateMockFile("second.mp4", "content://authority/tree/second.mp4",
            new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero));

        var albumFolder = Substitute.For<IStorageFolder>();
        albumFolder.Name.Returns("pixiv.net-42");
        albumFolder.GetBasicPropertiesAsync().Returns(new StorageItemProperties(
            null, null, new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero)));
        var p2 = CreateMockFile("pixiv.net-42-2.png", "content://authority/tree/pixiv.net-42/p2.png",
            new DateTimeOffset(2026, 12, 1, 10, 31, 0, TimeSpan.Zero));
        var p1 = CreateMockFile("pixiv.net-42-1.png", "content://authority/tree/pixiv.net-42/p1.png",
            new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero));
        var nestedDir = Substitute.For<IStorageFolder>();
        nestedDir.Name.Returns("nested");
        albumFolder.GetItemsAsync().Returns(ToAsyncEnumerable<IStorageItem>(p2, p1, nestedDir));

        root.GetItemsAsync().Returns(ToAsyncEnumerable<IStorageItem>(ignoredFile, olderImage, albumFolder, newerVideo));

        using (var snapshot = await DownloadedGallery.ReadAsync(root, localPath: null, token))
        {
            // Ignored items and traversed folders are released immediately.
            ignoredFile.Received(1).Dispose();
            nestedDir.Received(1).Dispose();
            albumFolder.Received(1).Dispose();

            snapshot.Items.Count.ShouldBe(3);
            snapshot.Items[0].Cover.Name.ShouldBe("second.mp4");
            snapshot.Items[0].Cover.Uri.OriginalString.ShouldBe("content://authority/tree/second.mp4");
            snapshot.Items[0].IsVideo.ShouldBeTrue();

            snapshot.Items[1].IsAlbum.ShouldBeTrue();
            snapshot.Items[1].Pages.Select(p => p.Name).ShouldBe(["pixiv.net-42-1.png", "pixiv.net-42-2.png"]);

            snapshot.Items[2].Cover.Name.ShouldBe("first.webp");
        }

        // Disposing the snapshot releases every retained storage file handle.
        olderImage.Received(1).Dispose();
        newerVideo.Received(1).Dispose();
        p1.Received(1).Dispose();
        p2.Received(1).Dispose();
    }

    [Fact]
    public void Animated_webp_is_detected_and_opened_as_multi_frame_animation()
    {
        var webp = CreateAnimatedWebP(frame1Color: SKColors.Red, frame2Color: SKColors.Blue, delays: [15, 70]);

        GifAnimation.IsWebP(webp).ShouldBeTrue();
        GifAnimation.IsAnimatedFormat(webp).ShouldBeTrue();

        using var animation = GifAnimation.TryOpen(webp, decodeSize: 64);
        animation.ShouldNotBeNull();
    }

    [Fact]
    public void Downloaded_gallery_labels_are_localized_in_all_supported_languages()
    {
        var resources = new ResourceManager("KinoshitaProductions.BooruNav.Resources.Strings",
            typeof(LocalizationService).Assembly);
        var keys = new[]
        {
            "DownloadHistory_Title",
            "DownloadHistory_Short",
            "DownloadHistory_Empty",
            "Downloaded_Unavailable",
            "Downloaded_OpenImage",
            "Downloaded_OpenVideo",
            "Downloaded_OpenAlbum",
            "Downloaded_Previous",
            "Downloaded_Next",
            "Downloaded_VideoFailed"
        };

        var expectedTitles = new Dictionary<string, string>
        {
            ["en-US"] = "Downloaded",
            ["pt-BR"] = "Baixados",
            ["es-MX"] = "Descargados"
        };

        foreach (var culture in LocalizationService.Instance.AvailableLanguages)
        {
            resources.GetString("DownloadHistory_Title", culture).ShouldBe(expectedTitles[culture.Name]);
            resources.GetString("DownloadHistory_Short", culture).ShouldBe(expectedTitles[culture.Name]);
            foreach (var key in keys)
                resources.GetString(key, culture).ShouldNotBeNullOrWhiteSpace();
        }
    }

    private static IStorageFile CreateMockFile(string name, string uri, DateTimeOffset modified)
    {
        var file = Substitute.For<IStorageFile>();
        file.Name.Returns(name);
        file.Path.Returns(new Uri(uri));
        file.GetBasicPropertiesAsync().Returns(new StorageItemProperties(1024, modified, modified));
        return file;
    }

    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(params T[] items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.Yield();
        }
    }

    private static byte[] CreateAnimatedWebP(SKColor frame1Color, SKColor frame2Color, int[] delays)
    {
        using var zipStream = new MemoryStream();
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteFrame(archive, "000000.png", frame1Color);
            WriteFrame(archive, "000001.png", frame2Color);
        }
        return Ugoira.ToWebP(zipStream.ToArray(), delays, CancellationToken.None);

        static void WriteFrame(ZipArchive archive, string name, SKColor color)
        {
            using var bitmap = new SKBitmap(2, 2);
            bitmap.Erase(color);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var entry = archive.CreateEntry(name);
            using var output = entry.Open();
            encoded.SaveTo(output);
        }
    }
}
