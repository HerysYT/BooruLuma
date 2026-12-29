using System.Globalization;
using System.IO.Compression;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using SkiaSharp;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public sealed class DownloadHistoryViewTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jqioAAAAASUVORK5CYII=");

    [AvaloniaFact]
    public async Task Offline_grid_shows_thumbnails_video_and_album_badges_without_metadata_or_delete_buttons()
    {
        var directory = CreateTempDirectory();
        try
        {
            var imagePath = Path.Combine(directory, "safebooru-12345.png");
            var videoPath = Path.Combine(directory, "safebooru-67890.mp4");
            await File.WriteAllBytesAsync(imagePath, CreatePng(16, 16, SKColors.CornflowerBlue));
            await File.WriteAllBytesAsync(videoPath, [0, 1, 2, 3]);
            var albumDir = Directory.CreateDirectory(Path.Combine(directory, "hitomi.la-999 test"));
            await File.WriteAllBytesAsync(Path.Combine(albumDir.FullName, "hitomi.la-999-1.png"), CreatePng(16, 16, SKColors.Orange));
            await File.WriteAllBytesAsync(Path.Combine(albumDir.FullName, "hitomi.la-999-2.png"), CreatePng(16, 16, SKColors.Green));
            await File.WriteAllBytesAsync(Path.Combine(albumDir.FullName, "hitomi.la-999-3.png"), CreatePng(16, 16, SKColors.Purple));

            var baseTime = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(imagePath, baseTime.AddMinutes(3));
            File.SetLastWriteTimeUtc(videoPath, baseTime.AddMinutes(2));
            Directory.SetLastWriteTimeUtc(albumDir.FullName, baseTime.AddMinutes(1));
            foreach (var page in Directory.EnumerateFiles(albumDir.FullName))
                File.SetLastWriteTimeUtc(page, baseTime.AddMinutes(1));

            var history = new DownloadHistoryView();
            var window = new Window { Width = 600, Height = 700, Content = history };
            window.Show();
            try
            {
                await history.ShowAsync(
                    _ => Task.FromResult<DownloadedGalleryFolder?>(new(null, directory)),
                    openFolder: () => Task.CompletedTask);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var tiles = history.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("downloaded-tile")).ToArray();
                tiles.Length.ShouldBe(3);

                // Every tile and action button meets >= 48px touch target and has an accessibility name.
                foreach (var button in history.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                {
                    button.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
                    button.Bounds.Width.ShouldBeGreaterThanOrEqualTo(48);
                    AutomationProperties.GetName(button).ShouldNotBeNullOrWhiteSpace();
                }

                // No file names, dates, site names, failure/saved summaries, or clear/delete buttons are rendered.
                var texts = history.GetVisualDescendants().OfType<TextBlock>()
                    .Where(block => block.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(block.Text))
                    .Select(block => block.Text!).ToArray();
                texts.ShouldNotContain(text => text.Contains("safebooru", StringComparison.OrdinalIgnoreCase));
                texts.ShouldNotContain(text => text.Contains("hitomi", StringComparison.OrdinalIgnoreCase));
                texts.ShouldNotContain(text => text.Contains(".png", StringComparison.OrdinalIgnoreCase));
                texts.ShouldNotContain(text => text.Contains(".mp4", StringComparison.OrdinalIgnoreCase));
                history.GetVisualDescendants().OfType<Button>()
                    .ShouldNotContain(button => button.Name == "ClearDownloadHistoryButton");

                // Video badge and album page count badge are present.
                tiles[1].GetVisualDescendants().OfType<Border>().ShouldContain(border => border.Name == "VideoBadge");
                tiles[2].GetVisualDescendants().OfType<TextBlock>()
                    .ShouldContain(block => block.Name == "AlbumPageCount" && block.Text == "3");

                // Thumbnails decode lazily for visible image tiles.
                await WaitForAsync(() => tiles[0].GetVisualDescendants().OfType<Image>().Any(img => img.Source is Bitmap));
            }
            finally
            {
                history.Close();
                window.Close();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(320, 480)]
    [InlineData(1100, 760)]
    public async Task Header_controls_fit_and_new_downloads_appear_while_open(int width, int height)
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new DownloadHistoryStore(Path.Combine(directory, "history.json"));
            var history = new DownloadHistoryView();
            var window = new Window { Width = width, Height = height, Content = history };
            window.Show();
            try
            {
                await history.ShowAsync(
                    _ => Task.FromResult<DownloadedGalleryFolder?>(new(null, directory)),
                    openFolder: () => Task.CompletedTask,
                    historyStore: store);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var buttons = history.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Name is "OpenDownloadedFolderButton" or "CloseDownloadHistoryButton" or
                        "RefreshDownloadHistoryButton").ToArray();
                buttons.Length.ShouldBe(3);
                foreach (var button in buttons)
                {
                    button.IsEffectivelyVisible.ShouldBeTrue();
                    button.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
                    button.Bounds.Width.ShouldBeGreaterThanOrEqualTo(48);
                    var point = button.TranslatePoint(default, history)!.Value;
                    point.X.ShouldBeGreaterThanOrEqualTo(0);
                    point.Y.ShouldBeGreaterThanOrEqualTo(0);
                    (point.X + button.Bounds.Width).ShouldBeLessThanOrEqualTo(history.Bounds.Width + 1);
                    (point.Y + button.Bounds.Height).ShouldBeLessThanOrEqualTo(history.Bounds.Height + 1);
                }

                // Empty folder shows a simple message.
                var emptyText = history.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Name == "DownloadedEmptyMessage");
                emptyText.IsVisible.ShouldBeTrue();
                emptyText.Text.ShouldBe(LocalizationService.Instance.Get("DownloadHistory_Empty"));

                // When a new file lands and history notifies, the grid refreshes automatically.
                await File.WriteAllBytesAsync(Path.Combine(directory, "fresh.png"), OnePixelPng);
                await store.AppendAsync(new DownloadHistoryEntry(DateTimeOffset.UtcNow, "Fixture", "fresh.png",
                    false, DownloadHistoryOutcome.Succeeded, 1, 0, 0));

                await WaitForAsync(() => history.GetVisualDescendants().OfType<Button>()
                    .Any(button => button.Classes.Contains("downloaded-tile")));
                emptyText.IsVisible.ShouldBeFalse();
            }
            finally
            {
                history.Close();
                window.Close();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Viewer_supports_zoom_animated_webp_video_playback_navigation_and_layered_escape()
    {
        var directory = CreateTempDirectory();
        var previousFactory = VideoPlayback.CreateSession;
        var startedSessions = new List<FakeVideoSession>();
        VideoPlayback.CreateSession = () =>
        {
            var session = new FakeVideoSession();
            startedSessions.Add(session);
            return session;
        };

        try
        {
            var staticPath = Path.Combine(directory, "img1.png");
            var animPath = Path.Combine(directory, "anim2.webp");
            var videoPath = Path.Combine(directory, "vid3.mp4");
            await File.WriteAllBytesAsync(staticPath, CreatePng(200, 200, SKColors.Red));
            await File.WriteAllBytesAsync(animPath, CreateAnimatedWebP(SKColors.Lime, SKColors.Yellow, [25, 25]));
            await File.WriteAllBytesAsync(videoPath, [0, 0, 0, 1]);

            var baseTime = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(staticPath, baseTime.AddMinutes(3));
            File.SetLastWriteTimeUtc(animPath, baseTime.AddMinutes(2));
            File.SetLastWriteTimeUtc(videoPath, baseTime.AddMinutes(1));

            var history = new DownloadHistoryView();
            var window = new Window { Width = 720, Height = 640, Content = history };
            window.Show();
            try
            {
                await history.ShowAsync(_ => Task.FromResult<DownloadedGalleryFolder?>(new(null, directory)));
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var tiles = history.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("downloaded-tile")).ToArray();
                tiles.Length.ShouldBe(3);

                // Tap first image -> opens full-screen viewer with zoom.
                tiles[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                history.IsViewerOpen.ShouldBeTrue();
                await WaitForAsync(() => history.ViewerImage.CurrentBitmap is not null);
                window.UpdateLayout();

                // Zoomed image ignores horizontal swipe; unzoomed image swipes back and forth.
                history.ViewerImage.ToggleZoom(new Point(100, 100));
                history.ViewerImage.IsZoomed.ShouldBeTrue();
                history.ApplyViewerSwipe(new Vector(80, 0)).ShouldBeFalse();
                history.ViewerImage.ToggleZoom(new Point(100, 100));
                history.ViewerImage.IsZoomed.ShouldBeFalse();

                // Navigate to animated WebP via swipe -> frames animate.
                history.ApplyViewerSwipe(new Vector(80, 0)).ShouldBeTrue();
                Dispatcher.UIThread.RunJobs();
                await WaitForAsync(() => history.ViewerImage.CurrentBitmap is not null);
                var firstFrame = history.ViewerImage.CurrentBitmap;
                await WaitForAsync(() => history.ViewerImage.CurrentBitmap is { } current && !ReferenceEquals(current, firstFrame));

                // Navigate back to static image via Left arrow, then forward via Right arrow.
                history.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left });
                Dispatcher.UIThread.RunJobs();
                history.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
                Dispatcher.UIThread.RunJobs();

                // Navigate to local video via Next button -> starts VideoPlayback with local file URI.
                var nextButton = history.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "NextDownloadedButton");
                nextButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForAsync(() => startedSessions.Count == 1 && startedSessions[0].StartedSource is not null);
                startedSessions[0].StartedSource!.IsFile.ShouldBeTrue();
                startedSessions[0].StartedSource!.LocalPath.ShouldBe(videoPath);

                // First Escape closes the viewer and disposes the video session, keeping the grid open.
                history.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                Dispatcher.UIThread.RunJobs();
                history.IsViewerOpen.ShouldBeFalse();
                history.IsVisible.ShouldBeTrue();
                await WaitForAsync(() => startedSessions[0].Disposed);

                // Second Escape closes the grid itself.
                history.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                Dispatcher.UIThread.RunJobs();
                history.IsVisible.ShouldBeFalse();
            }
            finally
            {
                history.Close();
                window.Close();
            }
        }
        finally
        {
            VideoPlayback.CreateSession = previousFactory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Tapping_album_opens_its_pages_in_order_and_back_returns_to_grid()
    {
        var directory = CreateTempDirectory();
        try
        {
            var albumDir = Directory.CreateDirectory(Path.Combine(directory, "pixiv.net-77"));
            await File.WriteAllBytesAsync(Path.Combine(albumDir.FullName, "pixiv.net-77-1.png"), CreatePng(10, 10, SKColors.Red));
            await File.WriteAllBytesAsync(Path.Combine(albumDir.FullName, "pixiv.net-77-2.png"), CreatePng(10, 10, SKColors.Green));
            await File.WriteAllBytesAsync(Path.Combine(albumDir.FullName, "pixiv.net-77-10.png"), CreatePng(10, 10, SKColors.Blue));

            var history = new DownloadHistoryView();
            var window = new Window { Width = 600, Height = 640, Content = history };
            window.Show();
            try
            {
                await history.ShowAsync(_ => Task.FromResult<DownloadedGalleryFolder?>(new(null, directory)));
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var albumTile = history.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Classes.Contains("downloaded-tile"));
                albumTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var position = history.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Name == "DownloadedViewerPosition");
                position.IsVisible.ShouldBeTrue();
                position.Text.ShouldBe("1 / 3");

                history.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
                Dispatcher.UIThread.RunJobs();
                position.Text.ShouldBe("2 / 3");

                history.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
                Dispatcher.UIThread.RunJobs();
                position.Text.ShouldBe("3 / 3");

                // Cannot go past last page; Left goes back to page 2.
                history.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
                Dispatcher.UIThread.RunJobs();
                position.Text.ShouldBe("3 / 3");

                history.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left });
                Dispatcher.UIThread.RunJobs();
                position.Text.ShouldBe("2 / 3");

                // Back returns to grid without closing the gallery.
                history.HandleBack().ShouldBeTrue();
                history.IsViewerOpen.ShouldBeFalse();
                history.IsVisible.ShouldBeTrue();
            }
            finally
            {
                history.Close();
                window.Close();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Inaccessible_folder_shows_simple_message_and_main_view_button_uses_localized_downloaded_label()
    {
        var originalLanguage = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.SetLanguage(CultureInfo.GetCultureInfo("pt-BR"));
            using var client = new NozomiClient();
            var model = new MainViewModel(client, LocalizationService.Instance);
            var view = new MainView { DataContext = model };
            var window = new Window { Width = 960, Height = 640, Content = view };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var openButton = view.FindControl<Button>("OpenDownloadsButton").ShouldNotBeNull();
                AutomationProperties.GetName(openButton).ShouldBe("Baixados");
                openButton.GetVisualDescendants().OfType<TextBlock>()
                    .ShouldContain(block => block.Text == "Baixados");

                var overlay = view.FindControl<DownloadHistoryView>("DownloadHistoryOverlay").ShouldNotBeNull();
                await overlay.ShowAsync(_ => throw new UnauthorizedAccessException("denied"));
                Dispatcher.UIThread.RunJobs();

                var message = overlay.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Name == "DownloadedEmptyMessage");
                message.IsVisible.ShouldBeTrue();
                message.Text.ShouldBe(LocalizationService.Instance.Get("Downloaded_Unavailable"));
                overlay.Close();
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            LocalizationService.Instance.SetLanguage(originalLanguage);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "BooruLuma-Downloaded-UI-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte[] CreatePng(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] CreateAnimatedWebP(SKColor first, SKColor second, int[] delays)
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "000000.png", first);
            Write(archive, "000001.png", second);
        }
        return Ugoira.ToWebP(zip.ToArray(), delays, CancellationToken.None);

        static void Write(ZipArchive archive, string name, SKColor color)
        {
            var entry = archive.CreateEntry(name);
            using var output = entry.Open();
            var png = CreatePng(8, 8, color);
            output.Write(png, 0, png.Length);
        }
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15, timeout.Token);
        }
    }

    private sealed class FakeVideoSession : IVideoPlaybackSession
    {
        public Control Surface { get; } = new Border();
        public event Action<VideoPlaybackState>? StateChanged;
        public Uri? StartedSource { get; private set; }
        public int LastVolume { get; private set; }
        public bool Paused { get; private set; }
        public bool Disposed { get; private set; }

        public Task StartAsync(Uri source, int volume)
        {
            StartedSource = source;
            LastVolume = volume;
            StateChanged?.Invoke(new VideoPlaybackState(VideoPlaybackPhase.Playing, TimeSpan.Zero, TimeSpan.FromSeconds(10)));
            return Task.CompletedTask;
        }

        public Task SetVolumeAsync(int volume)
        {
            LastVolume = volume;
            return Task.CompletedTask;
        }

        public Task SetPausedAsync(bool paused)
        {
            Paused = paused;
            StateChanged?.Invoke(new VideoPlaybackState(paused ? VideoPlaybackPhase.Paused : VideoPlaybackPhase.Playing,
                TimeSpan.Zero, TimeSpan.FromSeconds(10)));
            return Task.CompletedTask;
        }

        public Task SeekAsync(double position) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
