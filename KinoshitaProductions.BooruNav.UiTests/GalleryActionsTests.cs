using System.Net;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Controls;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public class GalleryActionsTests
{
    [AvaloniaFact]
    public async Task Gallery_selection_exposes_queue_action_and_can_be_cleared_on_desktop_and_mobile()
    {
        foreach (var mobile in new[] { false, true })
        {
            using var fixture = new GalleryFixture();
            var model = fixture.CreateModel();
            await model.SearchAsync();
            var view = new MainView { DataContext = model };
            if (mobile) view.Classes.Add("mobile");
            var window = new Window { Width = mobile ? 390 : 1100, Height = 760, Content = view };
            window.Show();
            try
            {
                var select = view.FindControl<Button>(mobile ? "MobileGalleryOptionsButton" : "BulkSelectButton").ShouldNotBeNull();
                var bar = view.FindControl<Control>("BulkSelectionBar").ShouldNotBeNull();
                var download = view.FindControl<Button>("BulkSaveSelectedButton").ShouldNotBeNull();
                select.IsEffectivelyVisible.ShouldBeTrue();
                select.GetVisualDescendants().OfType<PathIcon>().ShouldNotBeEmpty();
                AutomationProperties.GetName(select).ShouldNotBeNullOrWhiteSpace();
                bar.IsVisible.ShouldBeFalse();
                if (mobile)
                {
                    var center = select.TranslatePoint(new Point(select.Bounds.Width / 2, select.Bounds.Height / 2), window)
                        .ShouldNotBeNull();
                    window.MouseDown(center, MouseButton.Left);
                    window.MouseUp(center, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    var menu = select.Flyout.ShouldBeOfType<MenuFlyout>();
                    menu.IsOpen.ShouldBeTrue();
                    menu.Items.OfType<MenuItem>().Single(item => item.Name == "PhoneSelectMenuItem")
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    menu.Hide();
                    Dispatcher.UIThread.RunJobs();
                }
                else
                    Click(select);
                model.IsBulkSelecting.ShouldBeTrue();
                bar.IsVisible.ShouldBeTrue();
                download.IsEnabled.ShouldBeFalse();

                var tile = view.FindControl<ScrollViewer>("GalleryScroll").ShouldNotBeNull()
                    .GetVisualDescendants().OfType<Button>().First(button => button.Classes.Contains("tile"));
                Click(tile);
                model.BulkSelectedCount.ShouldBe(1);
                model.HasSelection.ShouldBeFalse();
                tile.DataContext.ShouldBeOfType<GalleryTile>().IsBulkSelected.ShouldBeTrue();
                download.IsEnabled.ShouldBeTrue();

                download.Flyout.ShouldBeNull();
                download.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                    text.Text == LocalizationService.Instance["Library_Download"]).ShouldBeTrue();
                model.IsDownloading.ShouldBeFalse();
                if (mobile)
                {
                    download.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);
                    download.Bounds.Right.ShouldBeLessThanOrEqualTo(view.Bounds.Width);
                }

                Click(view.FindControl<Button>("SelectAllLoadedButton").ShouldNotBeNull());
                model.BulkSelectedCount.ShouldBe(2);

                Click(view.FindControl<Button>("ClearBulkSelectionButton").ShouldNotBeNull());
                model.IsBulkSelecting.ShouldBeFalse();
                model.BulkSelectedCount.ShouldBe(0);
                tile.DataContext.ShouldBeOfType<GalleryTile>().IsBulkSelected.ShouldBeFalse();
                bar.IsVisible.ShouldBeFalse();
                if (mobile)
                    select.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaFact]
    public async Task Holding_a_tile_starts_selection_and_release_does_not_open_preview()
    {
        using var fixture = new GalleryFixture();
        var model = fixture.CreateModel();
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        view.Classes.Add("mobile");
        var window = new Window { Width = 390, Height = 760, Content = view };
        window.Show();
        try
        {
            var tile = view.FindControl<ScrollViewer>("GalleryScroll").ShouldNotBeNull()
                .GetVisualDescendants().OfType<Button>().First(button => button.Classes.Contains("tile"));
            var holding = (HoldingRoutedEventArgs)Activator.CreateInstance(typeof(HoldingRoutedEventArgs),
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                [HoldingState.Started, default(Point), PointerType.Touch, null], null)!;
            tile.RaiseEvent(holding);
            Dispatcher.UIThread.RunJobs();
            model.IsBulkSelecting.ShouldBeTrue();
            model.BulkSelectedCount.ShouldBe(1);

            Click(tile);
            model.BulkSelectedCount.ShouldBe(1);
            model.HasSelection.ShouldBeFalse();

            // Start fresh pointer gestures after releasing the held image, as a phone tap does.
            var secondTile = view.FindControl<ScrollViewer>("GalleryScroll").ShouldNotBeNull()
                .GetVisualDescendants().OfType<Button>().Last(button => button.Classes.Contains("tile"));
            Tap(secondTile);
            model.BulkSelectedCount.ShouldBe(2);
            model.HasSelection.ShouldBeFalse();
            Tap(tile);
            model.BulkSelectedCount.ShouldBe(1);
            tile.DataContext.ShouldBeOfType<GalleryTile>().IsBulkSelected.ShouldBeFalse();
            Tap(tile);
            model.BulkSelectedCount.ShouldBe(2);
            Tap(secondTile);
            model.BulkSelectedCount.ShouldBe(1);

            var saved = model.Rows[0].Tiles[1];
            saved.IsDownloaded = true;
            model.SelectAllBulkPosts();
            model.BulkSelectedCount.ShouldBe(1);
            model.ToggleBulkPost(saved);
            saved.IsBulkSelected.ShouldBeFalse();
            model.Rows[0].Tiles[0].IsDownloaded = true;
            model.PruneBulkSelection();
            model.BulkSelectedCount.ShouldBe(0);
            model.IsBulkSelecting.ShouldBeTrue();
        }
        finally { window.Close(); }

        void Tap(Control control)
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
                .ShouldNotBeNull();
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Preview_icon_actions_keep_accessible_names_and_open_the_tag_panel_on_desktop_and_mobile()
    {
        foreach (var mobile in new[] { false, true })
        {
            using var fixture = new GalleryFixture();
            var model = fixture.CreateModel();
            await model.SearchAsync();
            var post = model.Rows[0].Tiles[0].Post;
            var view = new MainView { DataContext = model };
            if (mobile) view.Classes.Add("mobile");
            var window = new Window { Width = mobile ? 390 : 1100, Height = 760, Content = view };
            window.Show();
            try
            {
                model.ShowPreview(post);
                Dispatcher.UIThread.RunJobs();
                foreach (var name in new[] { "DownloadButton", "FavoriteButton", "PreviewOptionsButton" })
                {
                    var button = view.FindControl<Button>(name).ShouldNotBeNull();
                    button.IsEffectivelyVisible.ShouldBeTrue();
                    button.GetVisualDescendants().OfType<PathIcon>().ShouldNotBeEmpty();
                    AutomationProperties.GetName(button).ShouldNotBeNullOrWhiteSpace();
                    if (mobile) button.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);
                }

                var panel = view.FindControl<Control>("PostTagPanel").ShouldNotBeNull();
                var tags = view.FindControl<ItemsControl>("PreviewTags").ShouldNotBeNull();
                panel.IsEffectivelyVisible.ShouldBeFalse();
                var openTags = view.FindControl<Button>("PostTagsButton").ShouldNotBeNull();
                openTags.IsEffectivelyVisible.ShouldBeTrue();
                AutomationProperties.GetName(openTags).ShouldNotBeNullOrWhiteSpace();
                Click(openTags);
                panel.IsEffectivelyVisible.ShouldBeTrue();
                panel.Bounds.Height.ShouldBeGreaterThan(40);
                tags.Items.OfType<PostTagGroup>().SelectMany(group => group.Tags).Select(tag => tag.Name)
                    .ShouldBe(["demo_artist", "landscape", "round_glasses", "highres"]);
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaFact]
    public async Task Post_tags_cycle_without_searching_and_apply_together_when_returning_to_the_gallery()
    {
        foreach (var mobile in new[] { false, true })
        {
            using var fixture = new GalleryFixture();
            var model = fixture.CreateModel();
            await model.SearchAsync();
            var post = model.Rows[0].Tiles[0].Post;
            var view = new MainView { DataContext = model };
            if (mobile) view.Classes.Add("mobile");
            var window = new Window { Width = mobile ? 390 : 1100, Height = 760, Content = view };
            window.Show();
            try
            {
                model.ShowPreview(post);
                Dispatcher.UIThread.RunJobs();
                Click(view.FindControl<Button>("PostTagsButton").ShouldNotBeNull());
                var tags = view.FindControl<ItemsControl>("PreviewTags").ShouldNotBeNull();
                Button Chip(string name) => tags.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.DataContext is PostTagViewModel item && item.Name == name);
                var neutral = Chip("demo_artist");
                var queryBefore = model.Query;
                var requestsBefore = fixture.Transport.SearchRequests;
                foreach (var mode in new[] { PostTagFilterMode.Include, PostTagFilterMode.Block, PostTagFilterMode.Neutral })
                {
                    Click(neutral);
                    neutral.DataContext.ShouldBeOfType<PostTagViewModel>().Mode.ShouldBe(mode);
                    model.Query.ShouldBe(queryBefore);
                    model.GetBlockedTags(model.ActiveSite.Id).ShouldBeEmpty();
                    fixture.Transport.SearchRequests.ShouldBe(requestsBefore);
                }

                Click(view.FindControl<Button>("ApplyPostTagsButton").ShouldNotBeNull());
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var panel = view.FindControl<Control>("PostTagPanel").ShouldNotBeNull();
                while (panel.IsEffectivelyVisible)
                    await Task.Delay(10, deadline.Token);
                fixture.Transport.SearchRequests.ShouldBe(requestsBefore);
                model.Query.ShouldBe(queryBefore);
                model.GetBlockedTags(model.ActiveSite.Id).ShouldBeEmpty();
                model.ShowPreview(post);
                Dispatcher.UIThread.RunJobs();
                Click(view.FindControl<Button>("PostTagsButton").ShouldNotBeNull());

                Click(Chip("round_glasses"));
                Click(Chip("highres"));
                Click(Chip("highres"));
                model.Query.ShouldBe(queryBefore);
                model.GetBlockedTags(model.ActiveSite.Id).ShouldBeEmpty();
                fixture.Transport.SearchRequests.ShouldBe(requestsBefore);

                if (mobile)
                {
                    var back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
                    window.RaiseEvent(back);
                    back.Handled.ShouldBeTrue();
                }
                else
                    Click(view.FindControl<Button>("ApplyPostTagsButton").ShouldNotBeNull());

                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                while (fixture.Transport.SearchRequests <= requestsBefore || model.IsLoading)
                    await Task.Delay(10, deadline.Token);
                Dispatcher.UIThread.RunJobs();

                model.Query.ShouldBe("round_glasses");
                model.GetBlockedTags(model.ActiveSite.Id).ShouldBe(["highres"]);
                model.GetBlockedTags().ShouldBeEmpty();
                view.FindControl<Control>("PostTagPanel").ShouldNotBeNull().IsEffectivelyVisible.ShouldBeFalse();
                fixture.Transport.SearchRequests.ShouldBe(requestsBefore + 1);
                var saved = await fixture.TagBlocks.LoadAsync(TestContext.Current.CancellationToken);
                saved.GetTags(model.ActiveSite.Id).ShouldBe(["highres"]);
            }
            finally { window.Close(); }
        }
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class GalleryFixture : IDisposable
    {
        private readonly IServiceProvider _previous = BooruNav.App.Services;
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("booruchan-post-tags-");
        public DemoTransport Transport { get; } = new();
        private readonly HttpClient _http;
        private readonly ImageLoader _images;
        private readonly NozomiClient _nozomi;
        public TagBlockStore TagBlocks { get; }

        public GalleryFixture()
        {
            _http = new HttpClient(Transport);
            TagBlocks = new TagBlockStore(Path.Combine(_directory.FullName, "tag-blocks.json"));
            _images = new ImageLoader(_http);
            _nozomi = new NozomiClient(_http);
            typeof(BooruNav.App).GetProperty(nameof(BooruNav.App.Services), BindingFlags.Public | BindingFlags.Static)!
                .SetValue(null, new ImageServices(_previous, _images));
        }

        public MainViewModel CreateModel() => new(_nozomi, LocalizationService.Instance,
            remote: new RemoteBooruClient(_http), tagBlocks: TagBlocks);

        public void Dispose()
        {
            typeof(BooruNav.App).GetProperty(nameof(BooruNav.App.Services), BindingFlags.Public | BindingFlags.Static)!
                .SetValue(null, _previous);
            _nozomi.Dispose();
            _images.Dispose();
            _http.Dispose();
            _directory.Delete(recursive: true);
        }
    }

    private sealed class ImageServices(IServiceProvider previous, ImageLoader images) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ImageLoader) ? images : previous.GetService(serviceType);
    }

    private sealed class DemoTransport : HttpMessageHandler
    {
        public int SearchRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } uri && uri.Query.Contains("s=post", StringComparison.Ordinal) &&
                uri.Query.Contains("q=index", StringComparison.Ordinal))
                SearchRequests++;
            const string posts = """
                {"@attributes":{"count":2},"post":[
                  {"id":10,"file_url":"https://demo.invalid/ten.png","rating":"s","width":800,"height":600,
                   "tags":"demo_artist highres landscape round_glasses","tag_string_artist":"demo_artist","tag_string_meta":"highres"},
                  {"id":11,"file_url":"https://demo.invalid/eleven.png","rating":"s","width":800,"height":600,"tags":"landscape"}
                ]}
                """;
            const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a7YsAAAAASUVORK5CYII=";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri?.Host == "demo.invalid"
                    ? new ByteArrayContent(Convert.FromBase64String(png))
                    : new StringContent(posts)
            });
        }
    }
}
