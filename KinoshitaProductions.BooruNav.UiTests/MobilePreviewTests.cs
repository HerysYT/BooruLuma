using System.Net;
using System.Net.Http;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public class MobilePreviewTests
{
    [AvaloniaTheory]
    [InlineData(360, true)]
    [InlineData(1200, false)]
    public async Task Selected_media_fills_the_view_with_controls_above_and_below(int width, bool mobile)
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture());
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        if (mobile)
            view.Classes.Add("mobile");
        var window = new Window { Width = width, Height = 760, Content = view };
        window.Show();
        try
        {
            model.ShowPreview(model.Rows[0].Tiles[0].Post);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var preview = view.FindControl<Border>("PostPreview").ShouldNotBeNull();
            var image = view.FindControl<Border>("PreviewImageSurface").ShouldNotBeNull();
            var close = view.FindControl<Button>("PreviewCloseButton").ShouldNotBeNull();
            var download = view.FindControl<Button>("DownloadButton").ShouldNotBeNull();
            preview.Bounds.Width.ShouldBe(view.Bounds.Width, 1);
            preview.Bounds.Height.ShouldBe(view.Bounds.Height, 1);
            view.FindControl<Border>("GalleryHeader")!.IsVisible.ShouldBeFalse();
            view.FindControl<ScrollViewer>("GalleryScroll")!.IsEnabled.ShouldBeFalse();
            image.Bounds.Width.ShouldBeGreaterThan(width - 40);
            image.Bounds.Height.ShouldBeGreaterThan(300);
            close.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);
            download.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);

            var mediaTop = image.TranslatePoint(default, view).ShouldNotBeNull().Y;
            var mediaBottom = mediaTop + image.Bounds.Height;
            var closeTop = close.TranslatePoint(default, view).ShouldNotBeNull().Y;
            var downloadTop = download.TranslatePoint(default, view).ShouldNotBeNull().Y;
            (closeTop + close.Bounds.Height).ShouldBeLessThanOrEqualTo(mediaTop);
            downloadTop.ShouldBeGreaterThanOrEqualTo(mediaBottom);

            var closeCenter = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), window)
                .ShouldNotBeNull();
            window.MouseDown(closeCenter, MouseButton.Left);
            window.MouseUp(closeCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            model.HasSelection.ShouldBeFalse();
            view.FindControl<Border>("GalleryHeader")!.IsVisible.ShouldBeTrue();
            view.FindControl<ScrollViewer>("GalleryScroll")!.IsEnabled.ShouldBeTrue();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Mobile_tag_block_editor_cycles_modes_saves_both_lists_and_restores_focus_on_back()
    {
        var directory = Directory.CreateTempSubdirectory("booruchan-tag-block-");
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture());
        var store = new TagBlockStore(Path.Combine(directory.FullName, "tag-blocks.json"));
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http),
            tagBlocks: store);
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        view.Classes.Add("mobile");
        var window = new Window { Width = 360, Height = 700, Content = view };
        window.Show();
        try
        {
            var open = view.FindControl<Button>("MobileGalleryOptionsButton").ShouldNotBeNull();
            var overlay = view.FindControl<Grid>("TagBlocksOverlay").ShouldNotBeNull();
            var input = view.FindControl<TextBox>("TagRuleInput").ShouldNotBeNull();
            var scope = view.FindControl<ComboBox>("TagRuleScope").ShouldNotBeNull();
            var rules = view.FindControl<ItemsControl>("TagRuleItems").ShouldNotBeNull();
            var addRule = view.FindControl<Button>("AddTagRuleButton").ShouldNotBeNull();
            var count = view.FindControl<TextBlock>("ActiveTagBlockCount").ShouldNotBeNull();
            open.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);
            open.Focus();
            OpenTagBlocksFromPhoneMenu(window, open);
            overlay.IsVisible.ShouldBeTrue();
            input.Text = "-bara";
            Click(addRule);
            var tag = rules.GetVisualDescendants().OfType<Button>()
                .First(button => button.DataContext is TagRuleEditorItem { Tag: "bara" });
            var item = tag.DataContext.ShouldBeOfType<TagRuleEditorItem>();
            item.Mode.ShouldBe(TagRuleMode.Negative);
            Click(tag);
            item.Mode.ShouldBe(TagRuleMode.Positive);
            Click(tag);
            item.Mode.ShouldBe(TagRuleMode.Disabled);
            Click(tag);
            item.Mode.ShouldBe(TagRuleMode.Negative);

            scope.SelectedIndex = 1;
            input.Text = "-unused_tag";
            Click(addRule);
            Click(view.FindControl<Button>("SaveTagBlocksButton").ShouldNotBeNull());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (overlay.IsVisible)
                await Task.Delay(10, timeout.Token);
            model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldBe([11u]);
            count.Text.ShouldBe("2");

            OpenTagBlocksFromPhoneMenu(window, open);
            rules.Items.OfType<TagRuleEditorItem>().Select(entry => entry.Tag).ShouldBe(["bara"]);
            scope.SelectedIndex = 1;
            rules.Items.OfType<TagRuleEditorItem>().Select(entry => entry.Tag).ShouldBe(["unused_tag"]);
            input.Text = "-blue_sky";
            input.Focus();
            var back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            window.RaiseEvent(back);
            Dispatcher.UIThread.RunJobs();
            back.Handled.ShouldBeTrue();
            overlay.IsVisible.ShouldBeFalse();
            window.FocusManager.GetFocusedElement().ShouldBeSameAs(open);
            model.GetBlockedTags().ShouldBe(["bara"]);

            model.ShowPreview(model.Rows[0].Tiles[0].Post);
            Dispatcher.UIThread.RunJobs();
            Click(view.FindControl<Button>("PostTagsButton").ShouldNotBeNull());
            var chips = view.FindControl<ItemsControl>("PreviewTags").ShouldNotBeNull();
            var chip = chips.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("tag"));
            var menu = chip.ContextMenu.ShouldNotBeNull();
            menu.Open(chip);
            Dispatcher.UIThread.RunJobs();
            var add = menu.Items[0].ShouldBeOfType<MenuItem>();
            add.CommandParameter.ShouldBe("bara_rose");
            add.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Dispatcher.UIThread.RunJobs();
            overlay.IsVisible.ShouldBeTrue();
            scope.SelectedIndex.ShouldBe(1);
            rules.Items.OfType<TagRuleEditorItem>().Select(entry => entry.Tag).ShouldBe(["unused_tag", "bara_rose"]);
            model.GetBlockedTags(model.ActiveSite.Id).ShouldBe(["unused_tag"]);
        }
        finally
        {
            window.Close();
            directory.Delete(recursive: true);
        }

        static void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void OpenTagBlocksFromPhoneMenu(Window window, Button open)
    {
        var center = open.TranslatePoint(new Point(open.Bounds.Width / 2, open.Bounds.Height / 2), window)
            .ShouldNotBeNull();
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        var menu = open.Flyout.ShouldBeOfType<MenuFlyout>();
        menu.IsOpen.ShouldBeTrue();
        var tags = menu.Items.OfType<MenuItem>().Single(item => item.Name == "PhoneTagBlocksMenuItem");
        tags.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Mobile_search_library_saves_search_and_records_reused_query_only_after_opt_in()
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture());
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        model.Query = "round_glasses landscape";
        var view = new MainView { DataContext = model };
        view.Classes.Add("mobile");
        var window = new Window { Width = 360, Height = 700, Content = view };
        window.Show();
        try
        {
            var open = view.FindControl<Button>("OpenSearchLibraryButton").ShouldNotBeNull();
            var overlay = view.FindControl<Grid>("SearchLibraryOverlay").ShouldNotBeNull();
            var selector = view.FindControl<ComboBox>("SearchLibrarySection").ShouldNotBeNull();
            var entries = view.FindControl<ItemsControl>("SearchLibraryEntries").ShouldNotBeNull();
            open.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);
            Click(open);
            overlay.IsVisible.ShouldBeTrue();
            Click(view.FindControl<Button>("SaveCurrentSearchButton").ShouldNotBeNull());
            model.GetSavedSearches(model.ActiveSite.Id).ShouldBe(["round_glasses landscape"]);
            model.GetRecentSearches(model.ActiveSite.Id).ShouldBeEmpty();

            selector.SelectedIndex = 1;
            var history = view.FindControl<CheckBox>("SearchHistoryEnabledToggle").ShouldNotBeNull();
            history.IsChecked.ShouldBe(false);
            history.IsChecked = true;
            Click(history);
            model.IsSearchHistoryEnabled.ShouldBeTrue();

            selector.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
            var saved = entries.GetVisualDescendants().OfType<Button>().First(
                button => button.DataContext is SearchLibraryItem { Query: "round_glasses landscape" });
            model.Query = "";
            Click(saved);
            overlay.IsVisible.ShouldBeFalse();
            model.Query.ShouldBe("round_glasses landscape");
            model.GetRecentSearches(model.ActiveSite.Id).ShouldBe(["round_glasses landscape"]);

            await model.ClearSearchHistoryAsync();
            await model.RecordSearchAsync("removed-profile", "landscape");
            Click(open);
            selector.SelectedIndex = 1;
            var clear = view.FindControl<Button>("ClearSearchHistoryButton").ShouldNotBeNull();
            clear.IsEnabled.ShouldBeTrue();
            Click(clear);
            model.GetRecentSearches("removed-profile").ShouldBeEmpty();
            model.GetSavedSearches(model.ActiveSite.Id).ShouldBe(["round_glasses landscape"]);
        }
        finally { window.Close(); }

        static void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Mobile_viewer_hides_keyboard_hints_and_swipes_through_media_and_posts()
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture());
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SearchAsync();
        var firstPost = model.Rows[0].Tiles[0].Post;
        var secondPost = model.Rows[0].Tiles[1].Post;
        var multiImagePost = firstPost with
        {
            MediaItems = [firstPost.MediaItems[0], secondPost.MediaItems[0]],
            Tags = ["blue_sky", "highres", "artist_name"],
            TagCategories = new Dictionary<string, TagCategory>()
            {
                ["blue_sky"] = TagCategory.General,
                ["highres"] = TagCategory.Metadata,
                ["artist_name"] = TagCategory.Artist
            }
        };

        var view = new MainView { DataContext = model };
        view.Classes.Add("mobile");
        var window = new Window { Width = 360, Height = 700, Content = view };
        window.Show();
        try
        {
            var header = view.FindControl<Border>("GalleryHeader").ShouldNotBeNull();
            var download = view.FindControl<Button>("DownloadButton").ShouldNotBeNull();
            var favorite = view.FindControl<Button>("FavoriteButton").ShouldNotBeNull();
            var options = view.FindControl<Button>("PreviewOptionsButton").ShouldNotBeNull();
            var image = view.FindControl<Border>("PreviewImageSurface").ShouldNotBeNull();

            model.ShowPreview(multiImagePost);
            Dispatcher.UIThread.RunJobs();
            header.IsVisible.ShouldBeFalse();
            ToolTip.GetTip(download).ShouldBeNull();
            ToolTip.GetTip(favorite).ShouldBeNull();
            options.IsVisible.ShouldBeTrue();
            download.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);
            favorite.Bounds.Height.ShouldBeGreaterThanOrEqualTo(44);
            image.Bounds.Height.ShouldBeGreaterThan(150);
            view.FindControl<Button>("PostTagsButton").ShouldNotBeNull()
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var tags = view.FindControl<ItemsControl>("PreviewTags").ShouldNotBeNull();
            var chips = tags.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("tag")).ToArray();
            chips.Select(chip => chip.DataContext.ShouldBeOfType<PostTagViewModel>().Name)
                .ShouldBe(["artist_name", "blue_sky", "highres"]);
            chips.Select(chip => chip.Foreground).Distinct().Count().ShouldBe(3);

            // Finish the unchanged tag draft before exercising the image swipe surface.
            view.FindControl<Button>("ApplyPostTagsButton").ShouldNotBeNull()
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            model.ShowPreview(multiImagePost);
            Dispatcher.UIThread.RunJobs();

            image.GestureRecognizers.OfType<SwipeGestureRecognizer>().Single().IsMouseEnabled = true;
            var center = image.TranslatePoint(new Point(image.Bounds.Width / 2, image.Bounds.Height / 2), window)
                .ShouldNotBeNull();
            Swipe(new Vector(0, -90));
            model.MediaNumber.ShouldBe(1);
            Swipe(new Vector(-115, 0));
            model.SelectedPost.ShouldBeSameAs(multiImagePost);
            model.MediaNumber.ShouldBe(2);
            Swipe(new Vector(-115, 0));
            model.SelectedPost.ShouldBeSameAs(secondPost);
            Swipe(new Vector(115, 0));
            model.SelectedPost.ShouldBeSameAs(firstPost);

            var back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            window.RaiseEvent(back);
            Dispatcher.UIThread.RunJobs();
            back.Handled.ShouldBeTrue();
            model.HasSelection.ShouldBeFalse();
            header.IsVisible.ShouldBeTrue();

            void Swipe(Vector distance)
            {
                window.MouseMove(center);
                window.MouseDown(center, MouseButton.Left);
                window.MouseMove(center + distance / 2, RawInputModifiers.LeftMouseButton);
                window.MouseMove(center + distance, RawInputModifiers.LeftMouseButton);
                window.MouseUp(center + distance, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class GalleryFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string posts = """
                {"@attributes":{"count":2},"post":[
                  {"id":10,"file_url":"https://media.invalid/ten.jpg","rating":"s","width":800,"height":600,"tags":"bara"},
                  {"id":11,"file_url":"https://media.invalid/eleven.jpg","rating":"s","width":800,"height":600,"tags":"bara_rose"}
                ]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(posts) });
        }
    }
}
