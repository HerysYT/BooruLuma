using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public class BooruEditorTests
{
    [AvaloniaFact]
    public async Task New_booru_detects_a_public_api_and_saves_from_just_the_domain()
    {
        foreach (var engine in new[] { BooruEngine.Dapi, BooruEngine.Danbooru })
        {
            using var fixture = new EditorFixture(engine);
            var model = fixture.CreateModel();
            var view = new MainView { DataContext = model };
            var owner = new Window { Width = 1100, Height = 760, Content = view };
            owner.Show();
            try
            {
                var editor = await OpenEditorAsync(view, owner);
                FindEditorControl<ComboBox>(editor, "BooruEngineInput").ShouldNotBeNull().SelectedIndex.ShouldBe(0);
                FindEditorControl<Expander>(editor, "BooruAuthenticationOptions").ShouldNotBeNull().IsExpanded.ShouldBeFalse();
                FindEditorControl<TextBox>(editor, "BooruUserInput").ShouldNotBeNull().Text.ShouldBeNullOrEmpty();
                FindEditorControl<TextBox>(editor, "BooruKeyInput").ShouldNotBeNull().Text.ShouldBeNullOrEmpty();
                FindEditorControl<TextBox>(editor, "BooruAddressInput").ShouldNotBeNull().Text = "public.example";
                Click(FindEditorControl<Button>(editor, "BooruSaveButton").ShouldNotBeNull());

                await UntilAsync(() => model.ActiveSite.Id == "https://public.example/" && !model.IsLoading);
                owner.OwnedWindows.ShouldBeEmpty();
                model.ActiveSite.Engine.ShouldBe(engine);
                model.ActiveSite.Name.ShouldBe("public.example");
                model.ActiveSite.UserId.ShouldBeNullOrEmpty();
                model.ActiveSite.ApiKey.ShouldBeNullOrEmpty();
                model.RequiresCredentials.ShouldBeFalse();
                fixture.Transport.Requests.ShouldNotBeEmpty();
                fixture.Transport.Requests.All(request => request.Uri.Scheme == Uri.UriSchemeHttps && !request.HasAuthorization &&
                    !request.Uri.Query.Contains("api_key", StringComparison.OrdinalIgnoreCase) &&
                    !request.Uri.Query.Contains("user_id", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();
            }
            finally
            {
                foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
                owner.Close();
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(1400)]
    [InlineData(1100)]
    [InlineData(600)]
    public void Toolbar_controls_do_not_cover_each_other(int width)
    {
        using var fixture = new EditorFixture(BooruEngine.Dapi);
        var view = new MainView { DataContext = fixture.CreateModel() };
        var owner = new Window { Width = width, Height = 760, Content = view };
        owner.Show();
        try
        {
            owner.UpdateLayout();
            var bar = view.FindControl<Grid>("SourceBar").ShouldNotBeNull();
            var areas = bar.Children.Where(child => child.IsVisible).Select(child => child.Bounds).ToArray();
            areas.Length.ShouldBeGreaterThanOrEqualTo(5);
            for (var index = 0; index < areas.Length; index++)
                areas.Skip(index + 1).ShouldAllBe(other => !other.Intersects(areas[index]));
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task Built_in_domain_shows_which_booru_is_already_in_the_list()
    {
        using var fixture = new EditorFixture(BooruEngine.Dapi);
        var model = fixture.CreateModel();
        var view = new MainView { DataContext = model };
        var owner = new Window { Width = 1100, Height = 760, Content = view };
        owner.Show();
        try
        {
            var editor = await OpenEditorAsync(view, owner);
            FindEditorControl<TextBox>(editor, "BooruAddressInput").ShouldNotBeNull().Text = "gelbooru.com";
            Click(FindEditorControl<Button>(editor, "BooruSaveButton").ShouldNotBeNull());

            editor.IsVisible.ShouldBeTrue();
            FindEditorControl<TextBlock>(editor, "BooruEditorStatus").ShouldNotBeNull().Text.ShouldNotBeNull().ShouldContain("Gelbooru");
            model.Sites.Count(site => site.Id == BooruSite.Gelbooru.Id).ShouldBe(1);
            fixture.Transport.Requests.ShouldNotContain(request => request.Uri.Host == "gelbooru.com");
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task A_protected_api_reveals_optional_authentication_and_can_be_saved_without_a_key()
    {
        using var fixture = new EditorFixture(BooruEngine.Dapi, requiresCredentials: true);
        var model = fixture.CreateModel();
        var view = new MainView { DataContext = model };
        var owner = new Window { Width = 1100, Height = 760, Content = view };
        owner.Show();
        try
        {
            var editor = await OpenEditorAsync(view, owner);
            FindEditorControl<TextBox>(editor, "BooruAddressInput").ShouldNotBeNull().Text = "https://public.example/";
            Click(FindEditorControl<Button>(editor, "BooruTestButton").ShouldNotBeNull());
            var auth = FindEditorControl<Expander>(editor, "BooruAuthenticationOptions").ShouldNotBeNull();
            await UntilAsync(() => auth.IsExpanded && FindEditorControl<Button>(editor, "BooruTestButton")!.IsEnabled);
            FindEditorControl<TextBlock>(editor, "BooruEditorStatus").ShouldNotBeNull().Text.ShouldNotBeNullOrWhiteSpace();
            model.Sites.ShouldNotContain(site => site.Id == "https://public.example/");

            Click(FindEditorControl<Button>(editor, "BooruSaveButton").ShouldNotBeNull());
            await UntilAsync(() => model.ActiveSite.Id == "https://public.example/" && !model.IsLoading);
            model.ActiveSite.Engine.ShouldBe(BooruEngine.Dapi);
            model.ActiveSite.ApiKey.ShouldBeNullOrEmpty();
            model.RequiresCredentials.ShouldBeTrue();
            owner.OwnedWindows.ShouldBeEmpty();
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task An_unrecognized_site_keeps_the_editor_open_and_exposes_manual_api_options()
    {
        using var fixture = new EditorFixture(null);
        var model = fixture.CreateModel();
        var view = new MainView { DataContext = model };
        var owner = new Window { Width = 1100, Height = 760, Content = view };
        owner.Show();
        try
        {
            var editor = await OpenEditorAsync(view, owner);
            FindEditorControl<TextBox>(editor, "BooruAddressInput").ShouldNotBeNull().Text = "https://public.example/";
            Click(FindEditorControl<Button>(editor, "BooruSaveButton").ShouldNotBeNull());
            var options = FindEditorControl<Expander>(editor, "BooruApiOptions").ShouldNotBeNull();
            await UntilAsync(() => options.IsExpanded && FindEditorControl<Button>(editor, "BooruSaveButton")!.IsEnabled);
            editor.IsVisible.ShouldBeTrue();
            model.Sites.ShouldNotContain(site => site.Id == "https://public.example/");
            FindEditorControl<TextBlock>(editor, "BooruEditorStatus").ShouldNotBeNull().Text.ShouldNotBeNullOrWhiteSpace();
            FindEditorControl<ComboBox>(editor, "BooruEngineInput").ShouldNotBeNull().SelectedIndex.ShouldBe(0);
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task Nozomi_shows_a_content_notice_and_can_be_added_and_removed_manually()
    {
        using var fixture = new EditorFixture(BooruEngine.Dapi);
        var model = fixture.CreateModel();
        var view = new MainView { DataContext = model };
        var owner = new Window { Width = 1100, Height = 760, Content = view };
        owner.Show();
        try
        {
            model.Sites.ShouldNotContain(BooruSite.Nozomi);
            var editor = await OpenEditorAsync(view, owner);
            var notice = FindEditorControl<TextBlock>(editor, "NozomiContentNotice");
            notice.IsVisible.ShouldBeFalse();

            FindEditorControl<TextBox>(editor, "BooruAddressInput").Text = "nozomi.la";
            Dispatcher.UIThread.RunJobs();
            notice.IsVisible.ShouldBeTrue();
            FindEditorControl<Expander>(editor, "BooruApiOptions").IsVisible.ShouldBeFalse();
            FindEditorControl<Button>(editor, "BooruTestButton").IsVisible.ShouldBeFalse();
            fixture.Transport.Requests.ShouldNotContain(request => request.Uri.Host.EndsWith(".nozomi.la", StringComparison.Ordinal));

            Click(FindEditorControl<Button>(editor, "BooruSaveButton"));
            await UntilAsync(() => model.ActiveSite == BooruSite.Nozomi && !model.IsLoading);
            model.Sites.ShouldContain(BooruSite.Nozomi);
            model.SupportsRatings.ShouldBeFalse();

            Click(view.FindControl<Button>("ManageBooruButton").ShouldNotBeNull());
            await UntilAsync(() => owner.OwnedWindows.Count == 1);
            Click(FindEditorControl<Button>(owner.OwnedWindows.Single(), "BooruRemoveButton"));
            await UntilAsync(() => model.ActiveSite == BooruSite.Safebooru && !model.IsLoading);
            model.Sites.ShouldNotContain(BooruSite.Nozomi);
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("hitomi.la")]
    [InlineData("www.hitomi.la")]
    public async Task Hitomi_is_optional_and_saves_a_canonical_gallery_without_credentials(string domain)
    {
        using var fixture = new EditorFixture(BooruEngine.Dapi);
        var model = fixture.CreateModel();
        var view = new MainView { DataContext = model };
        var owner = new Window { Width = 1100, Height = 760, Content = view };
        owner.Show();
        try
        {
            model.Sites.ShouldNotContain(BooruSite.Hitomi);
            var editor = await OpenEditorAsync(view, owner);
            FindEditorControl<TextBox>(editor, "BooruUserInput").Text = "unused-user";
            FindEditorControl<TextBox>(editor, "BooruKeyInput").Text = "unused-key";
            FindEditorControl<TextBox>(editor, "BooruAddressInput").Text = domain;
            Dispatcher.UIThread.RunJobs();
            var notice = FindEditorControl<TextBlock>(editor, "NozomiContentNotice");
            notice.IsVisible.ShouldBeTrue();
            notice.Text.ShouldNotBeNull().ShouldContain("Hitomi");
            FindEditorControl<Expander>(editor, "BooruAuthenticationOptions").IsVisible.ShouldBeFalse();
            FindEditorControl<Expander>(editor, "BooruApiOptions").IsVisible.ShouldBeFalse();
            FindEditorControl<Button>(editor, "BooruTestButton").IsVisible.ShouldBeFalse();
            fixture.Transport.Requests.ShouldBeEmpty();

            Click(FindEditorControl<Button>(editor, "BooruSaveButton"));
            await UntilAsync(() => model.ActiveSite.Engine == BooruEngine.Hitomi && !model.IsLoading);
            model.ActiveSite.ShouldBe(BooruSite.Hitomi);
            model.ActiveSite.ApiKey.ShouldBeNull();
            model.ActiveSite.UserId.ShouldBeNull();
            model.SupportsRatings.ShouldBeFalse();
            ContentRatings.GetSelection(model.ActiveSite).ShouldBe(ContentRatingFilter.All);
            model.Sites.Count(site => site.Engine == BooruEngine.Hitomi).ShouldBe(1);

            editor = await OpenEditorAsync(view, owner);
            FindEditorControl<TextBox>(editor, "BooruAddressInput").Text = "www.hitomi.la";
            Click(FindEditorControl<Button>(editor, "BooruSaveButton"));
            FindEditorControl<TextBlock>(editor, "BooruEditorStatus").Text.ShouldNotBeNull().ShouldContain("Hitomi.la");
            editor.Close();

            Click(view.FindControl<Button>("ManageBooruButton").ShouldNotBeNull());
            await UntilAsync(() => owner.OwnedWindows.Count == 1);
            Click(FindEditorControl<Button>(owner.OwnedWindows.Single(), "BooruRemoveButton"));
            await UntilAsync(() => model.ActiveSite == BooruSite.Safebooru && !model.IsLoading);
            model.Sites.ShouldNotContain(BooruSite.Hitomi);
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("nhentai.net", null)]
    [InlineData("www.nhentai.net", "fixture-optional-api-key")]
    public async Task Nhentai_is_optional_and_accepts_an_api_key_without_a_user_id(string domain, string? apiKey)
    {
        using var fixture = new EditorFixture(BooruEngine.Dapi);
        var model = fixture.CreateModel();
        var view = new MainView { DataContext = model };
        var owner = new Window { Width = 1100, Height = 760, Content = view };
        owner.Show();
        try
        {
            model.Sites.ShouldNotContain(BooruSite.Nhentai);
            var editor = await OpenEditorAsync(view, owner);
            var address = FindEditorControl<TextBox>(editor, "BooruAddressInput");
            address.Text = "https://previous.example/";
            FindEditorControl<TextBox>(editor, "BooruUserInput").Text = "previous-user";
            FindEditorControl<TextBox>(editor, "BooruKeyInput").Text = "previous-key";
            FindEditorControl<TextBox>(editor, "BooruCombinedInput").Text = "&api_key=previous-key&user_id=previous-user";
            address.Text = domain;
            Dispatcher.UIThread.RunJobs();
            var notice = FindEditorControl<TextBlock>(editor, "NozomiContentNotice");
            notice.IsVisible.ShouldBeTrue();
            notice.Text.ShouldNotBeNull().ShouldContain("nhentai.net");
            FindEditorControl<TextBox>(editor, "BooruUserInput").IsVisible.ShouldBeFalse();
            FindEditorControl<TextBox>(editor, "BooruUserInput").Text.ShouldBeNullOrEmpty();
            FindEditorControl<TextBox>(editor, "BooruCombinedInput").Text.ShouldBeNullOrEmpty();
            var key = FindEditorControl<TextBox>(editor, "BooruKeyInput");
            key.Text.ShouldBeNullOrEmpty();
            key.Text = apiKey;
            FindEditorControl<Expander>(editor, "BooruAuthenticationOptions").IsVisible.ShouldBeTrue();
            FindEditorControl<Expander>(editor, "BooruApiOptions").IsVisible.ShouldBeFalse();
            FindEditorControl<Button>(editor, "BooruTestButton").IsVisible.ShouldBeTrue();
            fixture.Transport.Requests.ShouldBeEmpty();

            Click(FindEditorControl<Button>(editor, "BooruSaveButton"));
            await UntilAsync(() => model.ActiveSite.Engine == BooruEngine.Nhentai && !model.IsLoading);
            model.ActiveSite.Id.ShouldBe(BooruSite.Nhentai.Id);
            model.ActiveSite.UserId.ShouldBeNull();
            model.ActiveSite.ApiKey.ShouldBe(apiKey);
            model.SupportsRatings.ShouldBeFalse();
            ContentRatings.GetSelection(model.ActiveSite).ShouldBe(ContentRatingFilter.All);

            Click(view.FindControl<Button>("ManageBooruButton").ShouldNotBeNull());
            await UntilAsync(() => owner.OwnedWindows.Count == 1);
            editor = owner.OwnedWindows.Single();
            FindEditorControl<TextBox>(editor, "BooruKeyInput").Text.ShouldBe(apiKey);
            FindEditorControl<TextBox>(editor, "BooruUserInput").IsVisible.ShouldBeFalse();
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task Known_boorus_are_available_as_presets_without_activating_them()
    {
        using var fixture = new EditorFixture(BooruEngine.Dapi);
        var model = fixture.CreateModel();
        var view = new MainView { DataContext = model };
        var owner = new Window { Width = 950, Height = 740, Content = view };
        owner.Show();
        try
        {
            model.Sites.ShouldNotContain(BooruSite.E621);
            model.Sites.ShouldNotContain(BooruSite.Rule34);
            var editor = await OpenEditorAsync(view, owner);
            var presets = FindEditorControl<ComboBox>(editor, "BooruPresetInput");
            var offered = presets.ItemsSource!.Cast<BooruSite>().ToArray();
            offered.ShouldContain(BooruSite.E926);
            offered.ShouldContain(BooruSite.Yandere);

            presets.SelectedItem = BooruSite.E621;
            FindEditorControl<TextBox>(editor, "BooruAddressInput").Text.ShouldBe("e621.net");
            FindEditorControl<KinoshitaProductions.BooruNav.Controls.RatingPicker>(editor, "BooruRatingInput")
                .Selection.ShouldBe(ContentRatingFilter.Safe);
            FindEditorControl<Expander>(editor, "BooruApiOptions").IsVisible.ShouldBeFalse();

            presets.SelectedItem = BooruSite.Rule34;
            FindEditorControl<TextBox>(editor, "BooruAddressInput").Text.ShouldBe("rule34.xxx");
            FindEditorControl<Expander>(editor, "BooruAuthenticationOptions").IsExpanded.ShouldBeTrue();
            FindEditorControl<TextBlock>(editor, "NozomiContentNotice").Text.ShouldNotBeNull().ShouldContain("Rule34");
            fixture.Transport.Requests.ShouldBeEmpty();
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task Pixiv_login_is_available_in_its_editor_and_saves_after_verification()
    {
        using var fixture = new EditorFixture(BooruEngine.Dapi);
        var model = fixture.CreateModel();
        var view = new MainView { DataContext = model };
        var owner = new Window { Width = 950, Height = 740, Content = view };
        var previousSignIn = App.SignInToPixiv;
        App.SignInToPixiv = _ => Task.FromResult<string?>("42_synthetic-session");
        owner.Show();
        try
        {
            var editor = await OpenEditorAsync(view, owner);
            var address = FindEditorControl<TextBox>(editor, "BooruAddressInput");
            var login = FindEditorControl<Button>(editor, "PixivLoginButton");
            var disconnect = FindEditorControl<Button>(editor, "PixivDisconnectButton");
            address.Text = "pixiv.net";
            await UntilAsync(() => login.IsEffectivelyVisible);
            disconnect.IsVisible.ShouldBeFalse();
            Click(login);
            await UntilAsync(() => disconnect.IsEffectivelyVisible);
            FindEditorControl<KinoshitaProductions.BooruNav.Controls.RatingPicker>(editor, "BooruRatingInput")
                .Selection.ShouldBe(ContentRatingFilter.Safe | ContentRatingFilter.Explicit);
            FindEditorControl<Expander>(editor, "BooruAuthenticationOptions").IsVisible.ShouldBeFalse();
            Click(FindEditorControl<Button>(editor, "BooruSaveButton"));
            await UntilAsync(() => model.ActiveSite.Id == BooruSite.Pixiv.Id && !model.IsLoading);
            fixture.Transport.Requests.ShouldContain(request => request.Uri.AbsolutePath == "/ajax/user/extra");
            model.ActiveSite.ApiKey.ShouldBeNull();
        }
        finally
        {
            App.SignInToPixiv = previousSignIn;
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
        }
    }

    private static T FindEditorControl<T>(Window editor, string name) where T : Control =>
        editor.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);

    private static async Task<Window> OpenEditorAsync(MainView view, Window owner)
    {
        Click(view.FindControl<Button>("AddBooruButton").ShouldNotBeNull());
        await UntilAsync(() => owner.OwnedWindows.Count > 0);
        return owner.OwnedWindows.Single();
    }

    private static void Click(Button button)
    {
        Dispatcher.UIThread.RunJobs();
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!ready())
            await Task.Delay(10, deadline.Token);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class EditorFixture : IDisposable
    {
        private readonly HttpClient _http;
        private readonly NozomiClient _nozomi;
        public DemoTransport Transport { get; }

        public EditorFixture(BooruEngine? engine, bool requiresCredentials = false)
        {
            Transport = new DemoTransport(engine, requiresCredentials);
            _http = new HttpClient(Transport);
            _nozomi = new NozomiClient(_http);
        }

        public MainViewModel CreateModel() => new(_nozomi, LocalizationService.Instance,
            remote: new RemoteBooruClient(_http)) { RetryDelays = [] };

        public void Dispose()
        {
            _nozomi.Dispose();
            _http.Dispose();
        }
    }

    private sealed record CapturedRequest(Uri Uri, bool HasAuthorization);

    private sealed class DemoTransport(BooruEngine? engine, bool requiresCredentials) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(new CapturedRequest(uri, request.Headers.Authorization is not null));
            if (uri.Host.EndsWith(".nozomi.la", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (uri.Host == BooruSite.Pixiv.BaseUri.Host)
            {
                var pixivResponse = uri.AbsolutePath == "/ajax/user/extra"
                    ? """{"error":false,"body":{"id":"42"}}"""
                    : """{"contents":[],"next":0,"rank_total":0}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(pixivResponse, Encoding.UTF8, "application/json")
                });
            }

            var matchingEndpoint = engine == BooruEngine.Dapi ? uri.AbsolutePath.EndsWith("/index.php", StringComparison.Ordinal)
                : engine == BooruEngine.Danbooru && uri.AbsolutePath.EndsWith("/posts.json", StringComparison.Ordinal);
            if (!matchingEndpoint)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Gallery website</body></html>", Encoding.UTF8, "text/html")
                });

            return Task.FromResult(new HttpResponseMessage(requiresCredentials ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = new StringContent(requiresCredentials ? "{\"message\":\"API key required\"}" : "[]", Encoding.UTF8, "application/json")
            });
        }
    }
}
