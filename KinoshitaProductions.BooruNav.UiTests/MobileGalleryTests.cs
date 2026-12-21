using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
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

public class MobileGalleryTests
{
    [AvaloniaFact]
    public async Task Phone_can_enable_duplicate_groups_and_open_a_lower_resolution_copy()
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture(varySizes: true, includeCopies: true));
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        view.Classes.Add("mobile");
        var window = new Window { Width = 320, Height = 760, Content = view };
        window.Show();
        try
        {
            var filter = view.FindControl<Button>("RatingButton").ShouldNotBeNull();
            Click(window, filter);
            var flyout = filter.Flyout.ShouldBeOfType<Flyout>();
            // The option is no longer offered in the filter panel.
            ((Control)flyout.Content!).GetLogicalDescendants().OfType<CheckBox>()
                .ShouldNotContain(check => check.Name == "GroupDuplicates");
            model.SetGroupDuplicates(true);
            flyout.Hide();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var action = view.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("copies-action") && button.IsEffectivelyVisible);
            model.ToggleBulkSelection();
            Dispatcher.UIThread.RunJobs();
            action.IsEffectivelyVisible.ShouldBeFalse();
            model.ToggleBulkSelection();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertReachable(action, view);
            Click(window, action);
            model.SelectedPost.ShouldBeNull();
            var overlay = view.FindControl<Grid>("CopiesOverlay").ShouldNotBeNull();
            overlay.IsEffectivelyVisible.ShouldBeTrue();
            var copies = view.FindControl<ListBox>("CopiesResults").ShouldNotBeNull();
            copies.Items.Count.ShouldBe(2);
            window.UpdateLayout();
            var rows = copies.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("copy-result")).ToArray();
            rows.Length.ShouldBe(2);
            Click(window, rows[1]);
            overlay.IsVisible.ShouldBeFalse();
            model.SelectedPost.ShouldNotBeNull().Id.ShouldBe(2u);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(320)]
    [InlineData(900)]
    public async Task Aspect_checkboxes_filter_loaded_results_and_restore_unknown_sizes(int width)
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture(varySizes: true));
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        view.Classes.Set("mobile", width < 600);
        var window = new Window { Width = width, Height = 760, Content = view };
        window.Show();
        try
        {
            var filter = view.FindControl<Button>("RatingButton").ShouldNotBeNull();
            Click(window, filter);
            var flyout = filter.Flyout.ShouldBeOfType<Flyout>();
            flyout.IsOpen.ShouldBeTrue();
            var options = ((Control)flyout.Content!).GetLogicalDescendants().OfType<CheckBox>()
                .Where(check => check.Name?.StartsWith("Aspect", StringComparison.Ordinal) == true)
                .ToDictionary(check => check.Name!);
            options.Count.ShouldBe(3);
            options.Values.All(check => check.IsChecked == true).ShouldBeTrue();
            foreach (var check in options.Values)
                AssertReachable(check, view);

            uint[] VisibleIds() => model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ToArray();
            VisibleIds().ShouldBe([1u, 2u, 3u, 4u]);
            Click(window, options["AspectLandscape"]);
            model.AspectFilter.ShouldBe(GalleryAspectFilter.Square | GalleryAspectFilter.Portrait);
            VisibleIds().ShouldBe([1u, 2u]);
            Click(window, options["AspectSquare"]);
            VisibleIds().ShouldBe([2u]);
            Click(window, options["AspectPortrait"]);
            model.AspectFilter.ShouldBe(GalleryAspectFilter.None);
            VisibleIds().ShouldBeEmpty();
            model.Status.ShouldBe(LocalizationService.Instance.Get("Gallery_AspectPick"));

            Click(window, options["AspectPortrait"]);
            Click(window, options["AspectLandscape"]);
            Click(window, options["AspectSquare"]);
            VisibleIds().ShouldBe([1u, 2u, 3u, 4u]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Aspect_filter_continues_automatically_after_a_page_without_matches()
    {
        using var nozomi = new NozomiClient();
        using var pages = new AspectPages();
        using var http = new HttpClient(pages);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        model.SetAspectFilter(GalleryAspectFilter.None);
        await model.SearchAsync();
        pages.Requests.ShouldBe(0);

        model.SetAspectFilter(GalleryAspectFilter.Portrait);
        await model.LoadNextAsync();
        model.Rows.SelectMany(row => row.Tiles).Single().Post.Id.ShouldBe(31u);
        model.CanShowMore.ShouldBeFalse();

        model.SetAspectFilter(GalleryAspectFilter.All);
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(31);
        pages.Requests.ShouldBe(2);
    }

    [AvaloniaTheory]
    [InlineData(320)]
    [InlineData(360)]
    public async Task Phone_navigation_is_reachable_and_returns_to_gallery_after_viewing_media(int width)
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture());
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        view.Classes.Add("mobile");
        var window = new Window { Width = width, Height = 760, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            model.Columns.ShouldBe(2);
            var navigation = view.FindControl<Border>("GalleryBottomNavigation").ShouldNotBeNull();
            var header = view.FindControl<Border>("GalleryHeader").ShouldNotBeNull();
            var gallery = view.FindControl<ScrollViewer>("GalleryScroll").ShouldNotBeNull();
            navigation.IsEffectivelyVisible.ShouldBeTrue();
            header.Bounds.Height.ShouldBeLessThanOrEqualTo(125);
            gallery.Bounds.Height.ShouldBeGreaterThan(450);
            var favorites = view.FindControl<Button>("FavoritesTab").ShouldNotBeNull();
            var explore = view.FindControl<Button>("ExploreTab").ShouldNotBeNull();
            foreach (var name in new[] { "ExploreTab", "FavoritesTab", "AddBooruButton", "MobileGalleryOptionsButton", "RatingButton" })
            {
                var control = view.FindControl<Button>(name).ShouldNotBeNull();
                AssertReachable(control, view);
                control.Bounds.Width.ShouldBeGreaterThanOrEqualTo(48);
                control.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
            }
            var search = view.FindControl<TextBox>("SearchBox").ShouldNotBeNull();
            AssertReachable(search, view);
            search.Bounds.Width.ShouldBeGreaterThan(120);
            foreach (var name in new[] { "ManageBooruButton", "OpenSearchLibraryButton" })
                view.FindControl<Button>(name).ShouldNotBeNull().IsEffectivelyVisible.ShouldBeFalse();

            var selector = view.FindControl<ComboBox>("BooruSelector").ShouldNotBeNull();
            var add = view.FindControl<Button>("AddBooruButton").ShouldNotBeNull();
            var galleryOptions = view.FindControl<Button>("MobileGalleryOptionsButton").ShouldNotBeNull();
            var selectorPosition = selector.TranslatePoint(default, view).ShouldNotBeNull();
            var addPosition = add.TranslatePoint(default, view).ShouldNotBeNull();
            var optionsPosition = galleryOptions.TranslatePoint(default, view).ShouldNotBeNull();
            addPosition.Y.ShouldBe(selectorPosition.Y);
            optionsPosition.Y.ShouldBe(addPosition.Y);
            addPosition.X.ShouldBeGreaterThanOrEqualTo(selectorPosition.X + selector.Bounds.Width);
            optionsPosition.X.ShouldBeGreaterThanOrEqualTo(addPosition.X + add.Bounds.Width);
            galleryOptions.Content.ShouldBeOfType<PathIcon>();

            Click(window, add);
            var editor = window.OwnedWindows.Single();
            editor.GetLogicalDescendants().OfType<TextBox>().Single(control => control.Name == "BooruAddressInput")
                .IsEffectivelyVisible.ShouldBeTrue();
            editor.Close();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            selector.IsEffectivelyEnabled.ShouldBeTrue();

            var connect = view.FindControl<Button>("ConnectAfterLoadButton").ShouldNotBeNull();
            connect.IsEffectivelyVisible.ShouldBeFalse();
            model.RequiresCredentials = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertReachable(connect, view);
            connect.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
            model.RequiresCredentials = false;

            Click(window, favorites);
            model.IsFavoritesView.ShouldBeTrue();
            navigation.IsEffectivelyVisible.ShouldBeTrue();
            view.FindControl<StackPanel>("FavoriteTools").ShouldNotBeNull().IsEffectivelyVisible.ShouldBeFalse();
            Click(window, explore);
            model.IsFavoritesView.ShouldBeFalse();
            var selected = model.Rows[0].Tiles[0].Post;
            model.ShowPreview(selected);
            Dispatcher.UIThread.RunJobs();
            navigation.IsEffectivelyVisible.ShouldBeFalse();
            var actions = view.FindControl<Grid>("PhonePreviewActions").ShouldNotBeNull();
            AssertReachable(actions, view);
            var firstY = 0d;
            foreach (var name in new[] { "PreviousPostButton", "DownloadButton", "FavoriteButton", "NextPostButton" })
            {
                var action = view.FindControl<Button>(name).ShouldNotBeNull();
                AssertReachable(action, view);
                action.Bounds.Width.ShouldBeGreaterThanOrEqualTo(48);
                action.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
                var y = action.TranslatePoint(default, view).ShouldNotBeNull().Y;
                y.ShouldBeGreaterThan(view.Bounds.Height - 100);
                if (firstY == 0) firstY = y;
                y.ShouldBe(firstY);
            }
            var next = view.FindControl<Button>("NextPostButton").ShouldNotBeNull();
            Click(window, next);
            model.SelectedPost.ShouldNotBeSameAs(selected);
            Click(window, view.FindControl<Button>("PreviousPostButton").ShouldNotBeNull());
            model.SelectedPost.ShouldBeSameAs(selected);
            var options = view.FindControl<Button>("PreviewOptionsButton").ShouldNotBeNull();
            AssertReachable(options, view);
            options.TranslatePoint(default, view).ShouldNotBeNull().Y.ShouldBeLessThan(70);
            var cancelDownload = view.FindControl<Button>("PreviewCancelDownloadButton").ShouldNotBeNull();
            cancelDownload.IsEffectivelyVisible.ShouldBeFalse();
            model.ActionMessage = "Download in progress";
            model.IsDownloading = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertReachable(cancelDownload, view);
            cancelDownload.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
            model.IsDownloading = false;
            model.ActionMessage = null;
            var close = view.FindControl<Button>("PreviewCloseButton").ShouldNotBeNull();
            AssertReachable(close, view);
            close.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
            Click(window, close);
            model.HasSelection.ShouldBeFalse();
            navigation.IsEffectivelyVisible.ShouldBeTrue();
            model.Rows[0].Tiles[0].Post.ShouldBeSameAs(selected);
            AssertReachable(favorites, view);
        }
        finally
        {
            foreach (var child in window.OwnedWindows.ToArray()) child.Close();
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(320)]
    [InlineData(360)]
    public async Task Phone_options_open_selection_actions_at_the_bottom_and_cancel_restores_navigation(int width)
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture());
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        view.Classes.Add("mobile");
        var window = new Window { Width = width, Height = 760, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var options = view.FindControl<Button>("MobileGalleryOptionsButton").ShouldNotBeNull();
            Click(window, options);
            var menu = options.Flyout.ShouldBeOfType<MenuFlyout>();
            menu.IsOpen.ShouldBeTrue();
            var menuActions = menu.Items.OfType<MenuItem>().ToArray();
            menuActions.ShouldContain(item => Equals(item.Header, LocalizationService.Instance["Booru_Settings"]));
            menuActions.ShouldNotContain(item => Equals(item.Header, LocalizationService.Instance["Booru_Add"]));
            var select = menu.Items.OfType<MenuItem>().Single(item => item.Name == "PhoneSelectMenuItem");
            select.IsEffectivelyVisible.ShouldBeTrue();
            select.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            model.IsBulkSelecting.ShouldBeTrue();
            var bar = view.FindControl<Border>("BulkSelectionBar").ShouldNotBeNull();
            AssertReachable(bar, view);
            bar.TranslatePoint(default, view).ShouldNotBeNull().Y.ShouldBeGreaterThan(650);
            var navigation = view.FindControl<Border>("GalleryBottomNavigation").ShouldNotBeNull();
            navigation.IsEffectivelyVisible.ShouldBeFalse();
            model.ToggleBulkPost(model.Rows[0].Tiles[0]);
            Dispatcher.UIThread.RunJobs();
            view.FindControl<Button>("BulkSaveSelectedButton").ShouldNotBeNull().IsEnabled.ShouldBeTrue();
            var cancel = view.FindControl<Button>("ClearBulkSelectionButton").ShouldNotBeNull();
            AssertReachable(cancel, view);
            Click(window, cancel);
            model.IsBulkSelecting.ShouldBeFalse();
            model.BulkSelectedCount.ShouldBe(0);
            bar.IsEffectivelyVisible.ShouldBeFalse();
            navigation.IsEffectivelyVisible.ShouldBeTrue();
            Click(window, options);
            menu.IsOpen.ShouldBeTrue();
            menu.Items.OfType<MenuItem>().Single(item =>
                    Equals(item.Header, LocalizationService.Instance["Bulk_Title"]))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var downloads = view.FindControl<Button>("BulkDownloadButton").ShouldNotBeNull().Flyout.ShouldNotBeNull();
            downloads.IsOpen.ShouldBeTrue();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            downloads.IsOpen.ShouldBeFalse();
            model.IsBulkSelecting.ShouldBeFalse();
            navigation.IsEffectivelyVisible.ShouldBeTrue();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Resizing_a_mobile_window_reflows_tiles_and_keeps_navigation_usable()
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new GalleryFixture());
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        view.Classes.Add("mobile");
        var window = new Window { Width = 320, Height = 760, Content = view };
        window.Show();
        try
        {
            var ids = model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ToArray();
            model.Columns.ShouldBe(2);
            window.Width = 540;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            model.Columns.ShouldBe(3);
            model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldBe(ids);
            AssertReachable(view.FindControl<Button>("FavoritesTab").ShouldNotBeNull(), view);

            window.Width = 900;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            view.Classes.Contains("phone").ShouldBeFalse();
            view.FindControl<Border>("GalleryBottomNavigation").ShouldNotBeNull().IsEffectivelyVisible.ShouldBeFalse();
            view.FindControl<Button>("NextPostButton").ShouldNotBeNull().Parent.ShouldBeSameAs(
                view.FindControl<StackPanel>("DesktopPreviewNavigation").ShouldNotBeNull());
            view.FindControl<Button>("DownloadButton").ShouldNotBeNull().Parent.ShouldBeSameAs(
                view.FindControl<Avalonia.Controls.Primitives.UniformGrid>("PreviewActions").ShouldNotBeNull());
            var favorites = view.FindControl<Button>("FavoritesTab").ShouldNotBeNull();
            AssertReachable(favorites, view);
            Click(window, favorites);
            model.IsFavoritesView.ShouldBeTrue();

            window.Width = 320;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            view.FindControl<Border>("GalleryBottomNavigation").ShouldNotBeNull().IsEffectivelyVisible.ShouldBeTrue();
            AssertReachable(favorites, view);
            Click(window, view.FindControl<Button>("ExploreTab").ShouldNotBeNull());
            model.IsFavoritesView.ShouldBeFalse();
            model.Columns.ShouldBe(2);
            model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldBe(ids);
            var next = view.FindControl<Button>("NextPostButton").ShouldNotBeNull();
            next.Parent.ShouldBeSameAs(view.FindControl<Grid>("PhonePreviewActions").ShouldNotBeNull());
            model.ShowPreview(model.Rows[0].Tiles[0].Post);
            Dispatcher.UIThread.RunJobs();
            AssertReachable(next, view);
            Click(window, next);
            model.SelectedPost.ShouldNotBeNull().Id.ShouldBe(ids[1]);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertReachable(Control control, MainView view)
    {
        control.IsEffectivelyVisible.ShouldBeTrue();
        var position = control.TranslatePoint(default, view).ShouldNotBeNull();
        position.X.ShouldBeGreaterThanOrEqualTo(0);
        position.Y.ShouldBeGreaterThanOrEqualTo(0);
        (position.X + control.Bounds.Width).ShouldBeLessThanOrEqualTo(view.Bounds.Width + 1);
        (position.Y + control.Bounds.Height).ShouldBeLessThanOrEqualTo(view.Bounds.Height + 1);
    }

    private static void Click(Window window, Control control)
    {
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            .ShouldNotBeNull();
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class GalleryFixture(bool varySizes = false, bool includeCopies = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sizes = new[] { (640, 640), (480, 640), (640, 480), (0, 0) };
            var posts = Enumerable.Range(1, varySizes ? sizes.Length : 12).Select(id => new
            {
                id, file_url = $"https://media.invalid/{id}.jpg",
                md5 = includeCopies && id <= 2 ? "0123456789abcdef0123456789abcdef" : "",
                rating = "s", width = varySizes ? sizes[id - 1].Item1 : 640,
                height = varySizes ? sizes[id - 1].Item2 : 480, tags = "landscape"
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { post = posts }))
            });
        }
    }

    private sealed class AspectPages : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var first = request.RequestUri!.Query.Split('&').Contains("pid=0");
            var posts = Enumerable.Range(first ? 1 : 31, first ? 30 : 1).Select(id => new
            {
                id, file_url = $"https://media.invalid/{id}.png",
                rating = "s", width = 800, height = first ? 500 : 1200
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { post = posts }))
            });
        }
    }
}
