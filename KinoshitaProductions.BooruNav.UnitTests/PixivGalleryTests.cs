using System.IO.Compression;
using System.Net;
using System.Text;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using SkiaSharp;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class PixivGalleryTests
{
    [Fact]
    public async Task Public_search_returns_covers_and_loads_pages_only_on_open()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var page = await client.SearchAsync(BooruSite.Pixiv, "mountain & lake", 0, 30, token);
        page.NextOffset.ShouldBe(1);
        page.HasMore.ShouldBeTrue();
        var cover = page.Posts.ShouldHaveSingleItem();
        cover.NeedsAlbumDetails.ShouldBeTrue();
        cover.MediaItems[0].HasOriginal.ShouldBe(false);
        handler.Paths.ShouldHaveSingleItem().ShouldContain("mountain%20%26%20lake");
        MediaRefererHandler.For(cover.ThumbnailUrl).ShouldBe(BooruSite.Pixiv.BaseUri);

        var album = (await client.GetPostAsync(BooruSite.Pixiv, cover.Id, token)).ShouldNotBeNull();
        album.NeedsAlbumDetails.ShouldBeFalse();
        album.MediaItems.Select(media => media.MediaUrl.AbsolutePath).ShouldBe(["/one.jpg", "/two.png"]);
        album.MediaItems.ShouldAllBe(media => media.HasOriginal == true);
        album.Tags.ShouldBe(["landscape"]);
        DownloadFileNames.AlbumFolder(album).ShouldBe("pixiv.net-42");
    }

    [Fact]
    public async Task Artwork_links_open_directly_and_restricted_works_do_not_load_pages()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var a = await client.SearchAsync(BooruSite.Pixiv, "https://www.pixiv.net/en/artworks/42", 0, 30, token);
        a.Posts.ShouldHaveSingleItem().MediaItems.Count.ShouldBe(2);
        (await client.GetPostAsync(BooruSite.Pixiv, 99, token)).ShouldBeNull();
        handler.Paths.Count.ShouldBe(3);
        handler.Paths[^1].ShouldStartWith("/ajax/illust/99?");
    }

    [Fact]
    public async Task A_work_whose_image_pixiv_hides_from_guests_asks_for_login()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<BooruAuthenticationException>(() =>
            new RemoteBooruClient(http).GetPostAsync(BooruSite.Pixiv, 77, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Verified_session_is_used_for_search_and_album_but_guest_requests_send_no_cookie()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        const string session = "42_synthetic-session";
        (await client.CheckPixivSessionAsync(session, token)).ShouldBeTrue();
        (await client.CheckPixivSessionAsync("expired-session", token)).ShouldBeFalse();
        var signedIn = BooruSite.Pixiv with { PixivSessionToken = session };
        await client.SearchAsync(signedIn, "landscape", 0, 30, token);
        await client.GetPostAsync(signedIn, 42, token);
        await client.SearchAsync(BooruSite.Pixiv, "landscape", 0, 30, token);
        handler.Cookies.ShouldBe(["PHPSESSID=" + session, "PHPSESSID=expired-session", "PHPSESSID=" + session,
            "PHPSESSID=" + session, "PHPSESSID=" + session, null]);
    }

    [Fact]
    public async Task Signed_in_search_and_albums_include_both_restricted_ratings_when_selected()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var site = BooruSite.Pixiv with { PixivSessionToken = "42_synthetic-session" };

        var all = await client.SearchAsync(site, "landscape", 0, 30, ContentRatings.GetSelection(site), token);
        all.Posts.Select(post => post.Rating).ShouldBe([ContentRating.Safe, ContentRating.Explicit, ContentRating.Explicit]);
        handler.Paths[0].ShouldContain("mode=all");

        var restricted = await client.SearchAsync(site, "landscape", 0, 30, ContentRatingFilter.Explicit, token);
        restricted.Posts.Select(post => post.Id).ShouldBe([99u, 100u]);
        handler.Paths[1].ShouldContain("mode=r18");
        var album = (await client.GetPostAsync(site, 99, token)).ShouldNotBeNull();
        album.Rating.ShouldBe(ContentRating.Explicit);
        album.MediaItems.ShouldHaveSingleItem().HasOriginal.ShouldBe(true);
        (await client.SearchAsync(site, "99", 0, 30, ContentRatingFilter.Safe, token)).Posts.ShouldBeEmpty();

        var guest = await client.SearchAsync(BooruSite.Pixiv, "landscape", 0, 30, ContentRatingFilter.All, token);
        guest.Posts.ShouldHaveSingleItem().Id.ShouldBe(42u);
        handler.Paths[^1].ShouldContain("mode=safe");
    }

    [Fact]
    public async Task Signed_in_ranking_keeps_general_results_when_pixiv_denies_a_restricted_ranking()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var site = BooruSite.Pixiv with { PixivSessionToken = "42_synthetic-session" };
        var all = await client.SearchAsync(site, "", 0, 30, token);
        all.Posts.Select(post => post.Rating).ShouldBe([ContentRating.Safe, ContentRating.Explicit]);
        handler.Paths.Count(path => path.Contains("mode=", StringComparison.Ordinal)).ShouldBe(3);
        handler.Cookies.ShouldAllBe(cookie => cookie == "PHPSESSID=42_synthetic-session");
    }

    [Fact]
    public async Task Pixiv_session_is_rejected_for_another_host_or_invalid_cookie_value()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var spoof = BooruSite.Pixiv with { BaseUri = new("https://untrusted.example/"), PixivSessionToken = "synthetic-123" };
        await Should.ThrowAsync<ArgumentException>(() => client.SearchAsync(spoof, "landscape", 0, 30, token));
        await Should.ThrowAsync<BooruAuthenticationException>(() => client.CheckPixivSessionAsync("abc; other=bad", token));
        PixivSession.ExtractCookie("other=secret; PHPSESSID=123_synthetic-abc").ShouldBe("123_synthetic-abc");
        PixivSession.IsNavigationAllowed(new("https://accounts.pixiv.net.untrusted.example/login")).ShouldBeFalse();
        handler.Paths.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("hatsune_miku", "(初音ミク OR hatsunemiku OR hatsune_miku)")]
    [InlineData("hatsune miku", "(初音ミク OR hatsunemiku OR hatsune_miku)")]
    [InlineData("miku_hatsune twintails", "(初音ミク OR mikuhatsune OR miku_hatsune) (ツインテール OR twintails)")]
    [InlineData("hatsune miku -twintails", "(初音ミク OR hatsunemiku OR hatsune_miku) -ツインテール -twintails")]
    [InlineData("ganyu_(genshin)", "甘雨(原神)")]
    [InlineData("zzq_ornament -zzq_dress", "zzq ornament -zzq_dress")]
    [InlineData("big_ass", "(特盛り下半身 OR 巨尻 OR デカ尻 OR bigass OR big_ass)")]
    [InlineData("big-ass", "(特盛り下半身 OR 巨尻 OR デカ尻 OR big-ass)")]
    [InlineData("milf", "(熟女 OR 人妻 OR ママン OR milf)")]
    [InlineData("landscape", "landscape")]
    [InlineData("初音ミク 巡音ルカ", "初音ミク 巡音ルカ")]
    [InlineData("(初音ミク OR miku_x) twintails", "(初音ミク OR miku_x) twintails")]
    public async Task Booru_style_tags_search_for_the_names_used_on_pixiv(string typed, string searched)
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        await client.SearchAsync(BooruSite.Pixiv, typed, 0, 30, token);
        handler.Paths[^1].ShouldStartWith("/ajax/search/artworks/" + Uri.EscapeDataString(searched) + "?");
        var requests = handler.Paths.Count;
        await client.SearchAsync(BooruSite.Pixiv, typed, 1, 30, token);
        handler.Paths.Count.ShouldBe(requests + 1);
    }

    [Fact]
    public async Task Search_still_runs_when_the_tag_translation_is_unavailable()
    {
        using var handler = new Fixture { TagsFail = true };
        using var http = new HttpClient(handler);
        var page = await new RemoteBooruClient(http).SearchAsync(BooruSite.Pixiv, "hatsune_miku", 0, 30, TestContext.Current.CancellationToken);
        page.Posts.ShouldHaveSingleItem();
        handler.Paths[^1].ShouldContain(Uri.EscapeDataString("初音ミク OR "));
    }

    [Fact]
    public async Task Covers_bring_their_tags_and_the_last_page_ends_the_search()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var page = await client.SearchAsync(BooruSite.Pixiv, "うごイラ", 0, 30, token);
        var cover = page.Posts.ShouldHaveSingleItem();
        cover.Tags.ShouldBe(["うごイラ", "VOCALOID"]);
        cover.Artist.ShouldBe("Someone");
        new GalleryTile(cover).HasGif.ShouldBeTrue();
        page.HasMore.ShouldBeTrue();
        (await client.SearchAsync(BooruSite.Pixiv, "うごイラ", 1, 30, token)).HasMore.ShouldBeFalse();
    }

    [Fact]
    public async Task An_animated_work_plays_its_frames_and_is_saved_as_an_animated_picture()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var token = TestContext.Current.CancellationToken;
        var post = (await new RemoteBooruClient(http).GetPostAsync(BooruSite.Pixiv, 55, token)).ShouldNotBeNull();
        post.TagTranslations.ShouldNotBeNull()["初音ミク"].ShouldBe("hatsune miku");
        var media = post.MediaItems.ShouldHaveSingleItem();
        media.PreviewUrl.AbsolutePath.ShouldBe("/55_ugoira600x600.zip");
        media.MediaUrl.AbsolutePath.ShouldBe("/55_ugoira1920x1080.zip");
        Ugoira.Delays(media.MediaUrl).ShouldBe([40, 200]);
        DownloadFileNames.Legacy(post, media, null).ShouldEndWith("-55.webp");

        var folder = Directory.CreateTempSubdirectory("booru-ugoira-");
        try
        {
            var path = Path.Combine(folder.FullName, "a.webp");
            await new MediaDownloader(http).DownloadAsync(media.MediaUrl, path, cancellationToken: token);
            using var codec = SKCodec.Create(new MemoryStream(await File.ReadAllBytesAsync(path, token)));
            codec.Info.Size.ShouldBe(new SKSizeI(7, 5));
            codec.FrameInfo.Select(frame => frame.Duration).ShouldBe([40, 200]);
            using var bitmap = new SKBitmap(new SKImageInfo(7, 5));
            codec.GetPixels(bitmap.Info, bitmap.GetPixels(), new SKCodecOptions(1)).ShouldBe(SKCodecResult.Success);
            bitmap.GetPixel(3, 2).Blue.ShouldBeGreaterThan((byte)200);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static byte[] Frames()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, color) in new[] { ("000001.jpg", SKColors.Blue), ("000000.jpg", SKColors.Red) })
            {
                using var bitmap = new SKBitmap(7, 5);
                bitmap.Erase(color);
                using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
                using var entry = zip.CreateEntry(name).Open();
                data.SaveTo(entry);
            }
        return output.ToArray();
    }

    private const string BluePainter = """
        [{"name":"bluepainter","other_names":["blue-painter"],"urls":[{"url":"https://www.pixiv.net/users/999","is_active":true}]},
         {"name":"blue_painter","other_names":["bp"],"urls":[
            {"url":"https://www.pixiv.net/users/800","is_active":false},
            {"url":"https://evil.example/users/1","is_active":true},
            {"url":"https://www.pixiv.net/users/700","is_active":true}]}]
        """;

    [Theory]
    [InlineData("Blue_Painter", 2)]
    [InlineData("blue painter", 2)]
    [InlineData("artist:BLUE_PAINTER", 2)]
    [InlineData("artist:blue_painter hatsune_miku", 1)]
    [InlineData("artist:blue_painter -hatsune_miku", 1)]
    [InlineData("artist:anything#700", 2)]
    public async Task An_artist_name_finds_their_works_in_any_case(string query, int works)
    {
        using var handler = new Fixture { Artists = BluePainter };
        using var http = new HttpClient(handler);
        var page = await new RemoteBooruClient(http).SearchAsync(BooruSite.Pixiv, query, 0, 30, TestContext.Current.CancellationToken);
        page.Posts.Count.ShouldBe(works);
        page.Posts.ShouldAllBe(post => post.ArtistId == 700 && post.ArtistTag == "artist:blue_painter");
        handler.Paths.ShouldNotContain(path => path.Contains("/users/", StringComparison.Ordinal) || path.Contains("999", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tags_are_not_looked_up_as_artists_and_closed_accounts_say_so()
    {
        using var handler = new Fixture
        {
            Artists = """[{"name":"d-art","other_names":[],"urls":[{"url":"https://www.pixiv.net/users/800","is_active":false}]}]"""
        };
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        await client.SearchAsync(BooruSite.Pixiv, "hatsune_miku twintails", 0, 30, token);
        handler.ArtistLookups.ShouldBeEmpty();
        // "dart" is someone else, so it stays a search for tags.
        (await client.SearchAsync(BooruSite.Pixiv, "dart", 0, 30, token)).Posts.ShouldNotBeEmpty();
        await Should.ThrowAsync<PixivArtistUnavailableException>(() => client.SearchAsync(BooruSite.Pixiv, "D-Art", 0, 30, token));
    }

    private static string UserSearch(string users) =>
        "<html><script id=\"__NEXT_DATA__\" type=\"application/json\">{\"props\":{\"pageProps\":{\"userIds\":[900,800,700]," + users + "}}}</script></html>";

    [Theory]
    [InlineData("""
        "userData":{"users":{"900":{"id":"900","name":"Blue Painters"},"700":{"id":"700","name":"Blue Painter＠C109"}}}
        """)]
    [InlineData("""
        "serverSerializedPreloadedState":"{\"userData\":{\"users\":{\"700\":{\"name\":\"blue painter\"}}}}"
        """)]
    public async Task A_signed_in_search_asks_pixiv_for_artists_missing_from_the_list(string users)
    {
        using var handler = new Fixture { Users = UserSearch(users) };
        using var http = new HttpClient(handler);
        var site = BooruSite.Pixiv with { PixivSessionToken = "42_fixture" };
        var page = await new RemoteBooruClient(http).SearchAsync(site, "artist:blue_painter", 0, 30, TestContext.Current.CancellationToken);
        page.Posts.Select(post => post.ArtistId).ShouldBe([700u, 700u]);
        handler.Paths.ShouldContain(path => path.StartsWith("/search/users?nick=blue%20painter", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"name":"blue_painter","other_names":[],"urls":[{"url":"https://www.pixiv.net/users/800","is_active":false}]}]""")]
    [InlineData("unavailable")]
    public async Task A_guest_finds_artists_by_the_name_on_their_works(string artists)
    {
        // Not on the list, moved to a new account, or the list is down.
        using var handler = new Fixture { Artists = artists };
        using var http = new HttpClient(handler);
        var page = await new RemoteBooruClient(http).SearchAsync(BooruSite.Pixiv, "artist:blue_painter", 0, 30, TestContext.Current.CancellationToken);
        page.Posts.Select(post => post.ArtistId).ShouldBe([700u, 700u]);
        handler.Paths.ShouldNotContain(path => path.StartsWith("/search/users", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Motylek@C109", "motylek", true)]
    [InlineData("Blue Painter / open", "blue_painter", true)]
    [InlineData("TigerMaskJo", "ask", false)]
    [InlineData("Dart", "d-art", false)]
    [InlineData("@motylek", "motylek", false)]
    public void An_account_must_have_the_whole_name(string shown, string name, bool same) =>
        PixivArtists.IsSameName(shown, name).ShouldBe(same);

    [Fact]
    public async Task Pixiv_suggests_artists_after_the_tags()
    {
        using var handler = new Fixture { Artists = BluePainter };
        using var http = new HttpClient(handler);
        var tags = new BooruTagClient(http);
        (await tags.SuggestAsync(BooruSite.Pixiv, "blue_pai", TestContext.Current.CancellationToken))
            .Select(tag => tag.Name).ShouldContain("artist:blue_painter");
        (await tags.SuggestAsync(BooruSite.Pixiv, "artist:blue_pai", TestContext.Current.CancellationToken))
            .Select(tag => tag.Name).ShouldContain("artist:blue_painter");
    }

    [Theory]
    [InlineData("初音ミク", null, TagCategory.Character)]
    [InlineData("ブルーアーカイブ", null, TagCategory.Copyright)]
    [InlineData("甘雨(原神)", "ganyu (genshin impact)", TagCategory.Character)]
    [InlineData("巨乳", "large breasts", TagCategory.Unknown)]
    [InlineData("風景", "landscape", TagCategory.Unknown)]
    public void Characters_and_works_are_recognized_by_their_pixiv_names(string tag, string? translation, TagCategory kind) =>
        TagNames.KindOf(tag, translation).ShouldBe(kind);

    [Fact]
    public void Http_handler_uses_short_connect_and_idle_timeouts()
    {
        using var handler = App.CreateHttpHandler(DecompressionMethods.All);
        handler.ConnectTimeout.ShouldBe(TimeSpan.FromSeconds(8));
        handler.PooledConnectionIdleTimeout.ShouldBe(TimeSpan.FromSeconds(30));
        handler.PooledConnectionLifetime.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Cover_preview_upgrades_known_pixiv_thumbnails_without_changing_grid_or_download()
    {
        var square = "https://i.pximg.net/c/250x250_80_a2/img-master/img/2026/12/27/12/34/56/101_p0_square1200.jpg";
        var custom = "https://i.pximg.net/c/250x250_80_a2/custom-thumb/img/2026/12/27/12/34/56/102_p0_custom1200.jpg";
        var ugoira = "https://i.pximg.net/c/250x250_80_a2/img-master/img/2026/12/27/12/34/56/103_square1200.jpg";
        var other = "https://i.pximg.net/cover.jpg";
        var holdDetail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detailStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new DelegateHandler(async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/ajax/search/artworks/", StringComparison.Ordinal))
            {
                var body = $$$$"""
                    {"error":false,"body":{"illustManga":{"total":4,"lastPage":1,"data":[
                        {"id":"101","url":"{{{{square}}}}","xRestrict":0,"width":800,"height":1200},
                        {"id":"102","url":"{{{{custom}}}}","xRestrict":0,"width":800,"height":1200},
                        {"id":"103","url":"{{{{ugoira}}}}","xRestrict":0,"illustType":2,"width":600,"height":600},
                        {"id":"104","url":"{{{{other}}}}","xRestrict":0,"width":600,"height":600}]}}}
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
            if (path == "/ajax/illust/101")
            {
                detailStarted.TrySetResult();
                await holdDetail.Task.WaitAsync(token);
                const string body = """
                    {"error":false,"body":{"id":"101","pageCount":1,"xRestrict":0,"width":800,"height":1200,
                        "urls":{"original":"https://i.pximg.net/img-original/img/2026/12/27/12/34/56/101_p0.png",
                            "regular":"https://i.pximg.net/img-master/img/2026/12/27/12/34/56/101_p0_master1200.jpg",
                            "small":"https://i.pximg.net/c/540x540_70/img-master/img/2026/12/27/12/34/56/101_p0_master1200.jpg"},
                        "tags":{"tags":[]}}}
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var page = await client.SearchAsync(BooruSite.Pixiv, "landscape", 0, 30, token);
        page.Posts.Count.ShouldBe(4);

        var first = page.Posts[0];
        first.ThumbnailUrl.AbsoluteUri.ShouldBe(square);
        first.PreviewUrl.AbsoluteUri.ShouldBe("https://i.pximg.net/c/1200x1200_90_webp/img-master/img/2026/12/27/12/34/56/101_p0_master1200.jpg");
        first.MediaItems[0].HasOriginal.ShouldBe(false);
        new GalleryTile(first).Image.Url.ShouldBe(first.ThumbnailUrl);

        page.Posts[1].ThumbnailUrl.AbsoluteUri.ShouldBe(custom);
        page.Posts[1].PreviewUrl.AbsoluteUri.ShouldBe("https://i.pximg.net/c/1200x1200_90_webp/img-master/img/2026/12/27/12/34/56/102_p0_master1200.jpg");

        page.Posts[2].ThumbnailUrl.AbsoluteUri.ShouldBe(ugoira);
        page.Posts[2].PreviewUrl.AbsoluteUri.ShouldBe("https://i.pximg.net/c/1200x1200_90_webp/img-master/img/2026/12/27/12/34/56/103_master1200.jpg");

        page.Posts[3].ThumbnailUrl.AbsoluteUri.ShouldBe(other);
        page.Posts[3].PreviewUrl.AbsoluteUri.ShouldBe(other);

        using var nozomi = new NozomiClient(http);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: client);
        await model.SaveBooruAsync(BooruSite.Pixiv, previousId: null);
        model.ShowPreview(first);
        await detailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        model.SelectedPreview.ShouldNotBeNull().Url.ShouldBe(first.PreviewUrl);
        model.SelectedPreview!.Fallback.ShouldBe(first.ThumbnailUrl);
        model.CanDownloadSelected.ShouldBeFalse();

        holdDetail.TrySetResult();
        await WaitUntilAsync(() => !model.IsLoadingAlbum, token);
        model.SelectedPost.ShouldNotBeNull().NeedsAlbumDetails.ShouldBeFalse();
        model.SelectedPreview!.Replaces.ShouldBe(first.PreviewUrl);
        model.SelectedMedia.ShouldNotBeNull().MediaUrl.AbsolutePath.ShouldEndWith("/101_p0.png");
        model.CanDownloadSelected.ShouldBeTrue();
    }

    [Fact]
    public async Task Pixiv_per_attempt_timeout_produces_transient_timeout_and_recovers_on_retry()
    {
        var calls = 0;
        using var handler = new DelegateHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            const string body = """
                {"error":false,"body":{"id":"42","pageCount":1,"xRestrict":0,"width":600,"height":800,
                    "urls":{"original":"https://i.pximg.net/42.jpg"},"tags":{"tags":[]}}}
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http) { PixivRequestTimeout = TimeSpan.FromMilliseconds(50) };
        var token = TestContext.Current.CancellationToken;

        var error = await Should.ThrowAsync<TimeoutException>(() => client.GetPostAsync(BooruSite.Pixiv, 42, token));
        DownloadRetry.IsTransient(error).ShouldBeTrue();
        calls.ShouldBe(1);

        calls = 0;
        var post = await new DownloadRetry(new InstantTimeProvider()).ExecuteAsync(
            cancellation => client.GetPostAsync(BooruSite.Pixiv, 42, cancellation), token);
        post.ShouldNotBeNull().Id.ShouldBe(42u);
        calls.ShouldBe(2);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hangHandler = new DelegateHandler(async (_, cancellation) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var hangHttp = new HttpClient(hangHandler);
        var hangClient = new RemoteBooruClient(hangHttp) { PixivRequestTimeout = TimeSpan.FromSeconds(10) };
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = hangClient.GetPostAsync(BooruSite.Pixiv, 42, cancelled.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => pending);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "text/html", "<html>Access temporarily restricted</html>")]
    [InlineData(HttpStatusCode.OK, "text/html", "<html>Please verify you are human</html>")]
    public async Task Pixiv_transient_forbidden_and_html_pages_retry_patiently(HttpStatusCode status, string contentType, string html)
    {
        var calls = 0;
        using var handler = new DelegateHandler((_, _) =>
        {
            // Fail 4 full KeepTryingAsync rounds (3 ExecuteAsync attempts each = 12 calls) before succeeding.
            if (Interlocked.Increment(ref calls) <= 12)
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent(html, Encoding.UTF8, contentType)
                });
            const string body = """
                {"error":false,"body":{"id":"42","pageCount":1,"xRestrict":0,"width":600,"height":800,
                    "urls":{"original":"https://i.pximg.net/42.jpg"},"tags":{"tags":[]}}}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var time = new InstantTimeProvider();

        var post = await DownloadRetry.KeepTryingAsync(
            cancellation => client.GetPostAsync(BooruSite.Pixiv, 42, cancellation),
            DownloadRetry.PatientDelays, null, token, time);

        post.ShouldNotBeNull().Id.ShouldBe(42u);
        calls.ShouldBe(13);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "application/json", """{"error":true,"message":"Unauthorized"}""")]
    [InlineData(HttpStatusCode.Forbidden, "application/json", """{"error":true,"message":"Please log in."}""")]
    public async Task Pixiv_login_errors_fail_immediately_without_retrying(HttpStatusCode status, string contentType, string body)
    {
        var calls = 0;
        using var handler = new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, contentType)
            });
        });
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;

        await Should.ThrowAsync<BooruAuthenticationException>(() => DownloadRetry.KeepTryingAsync(
            cancellation => client.GetPostAsync(BooruSite.Pixiv, 42, cancellation),
            DownloadRetry.PatientDelays, null, token, new InstantTimeProvider()));

        calls.ShouldBe(1);
    }

    [Fact]
    public async Task Deleted_pixiv_album_fails_immediately_without_background_retries()
    {
        var detailCalls = 0;
        using var handler = new DelegateHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/ajax/illust/42")
            {
                Interlocked.Increment(ref detailCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            const string list = """
                {"contents":[{"illust_id":42,"url":"https://i.pximg.net/cover.jpg","illust_content_type":{"sexual":0}}],"next":false}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(list, Encoding.UTF8, "application/json")
            });
        });
        using var http = new HttpClient(handler);
        using var nozomi = new NozomiClient(http);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http))
        {
            RetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)],
            AlbumRetryDelay = TimeSpan.FromMilliseconds(15)
        };
        var token = TestContext.Current.CancellationToken;
        await model.SaveBooruAsync(BooruSite.Pixiv, previousId: null);
        var cover = model.Rows.SelectMany(row => row.Tiles).Single().Post;

        model.ShowPreview(cover);
        await WaitUntilAsync(() => !model.IsLoadingAlbum, token);
        model.AlbumLoadFailed.ShouldBeTrue();
        model.AlbumNeedsLogin.ShouldBeFalse();
        await Task.Delay(75, token);
        detailCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Album_connection_failure_keeps_retrying_while_open_and_stops_when_closed()
    {
        var detailCalls = 0;
        var failLimit = 4;
        using var handler = new DelegateHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/ajax/illust/42")
            {
                if (Interlocked.Increment(ref detailCalls) <= failLimit)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("<html>temporary</html>", Encoding.UTF8, "text/html")
                    });
                const string detail = """
                    {"error":false,"body":{"id":"42","pageCount":1,"xRestrict":0,"width":600,"height":800,
                        "urls":{"original":"https://i.pximg.net/42.jpg"},"tags":{"tags":[]}}}
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(detail, Encoding.UTF8, "application/json")
                });
            }
            const string list = """
                {"contents":[{"illust_id":42,"url":"https://i.pximg.net/cover.jpg","illust_content_type":{"sexual":0}}],"next":false}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(list, Encoding.UTF8, "application/json")
            });
        });
        using var http = new HttpClient(handler);
        using var nozomi = new NozomiClient(http);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http))
        {
            RetryDelays = [],
            AlbumRetryDelay = TimeSpan.FromMilliseconds(25),
            RetryTimeProvider = new InstantTimeProvider()
        };
        var token = TestContext.Current.CancellationToken;
        await model.SaveBooruAsync(BooruSite.Pixiv, previousId: null);
        var cover = model.Rows.SelectMany(row => row.Tiles).Single().Post;

        var sawFailed = false;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.AlbumLoadFailed) && model.AlbumLoadFailed)
                sawFailed = true;
        };
        model.ShowPreview(cover);
        await WaitUntilAsync(() => model.SelectedPost is { NeedsAlbumDetails: false }, token);
        sawFailed.ShouldBeTrue();
        model.AlbumLoadFailed.ShouldBeFalse();
        detailCalls.ShouldBe(5);

        // Closing the preview cancels any scheduled retry.
        detailCalls = 0;
        failLimit = int.MaxValue;
        model.ShowPreview(cover);
        await WaitUntilAsync(() => model.AlbumLoadFailed && !model.IsLoadingAlbum, token);
        model.ClosePreviewCommand.Execute(null);
        var callsAfterClose = detailCalls;
        await Task.Delay(80, token);
        detailCalls.ShouldBe(callsAfterClose);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    private sealed class InstantTimeProvider : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Add(ref _ticks, Math.Max(0, dueTime.Ticks));
            callback(state);
            return new NoopTimer();
        }

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<string> ArtistLookups { get; } = [];
        public string Artists { get; init; } = "[]";
        public string? Users { get; init; }
        public bool TagsFail { get; init; }
        public List<string?> Cookies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var address = request.RequestUri!;
            if (address.Host == "i.pximg.net")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Frames()) });
            if (address.Host == "danbooru.donmai.us")
            {
                request.Headers.Contains("Cookie").ShouldBeFalse();
                ArtistLookups.Add(Uri.UnescapeDataString(address.Query));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Artists, Encoding.UTF8, "application/json") });
            }
            request.Headers.Referrer.ShouldBe(BooruSite.Pixiv.BaseUri);
            Paths.Add(address.PathAndQuery);
            Cookies.Add(request.Headers.TryGetValues("Cookie", out var cookies) ? cookies.Single() : null);
            if (address.AbsolutePath == "/search/users")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Users!, Encoding.UTF8, "text/html") });
            if (address.AbsolutePath == "/ranking.php" && address.Query.Contains("mode=r18g", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (TagsFail && address.AbsolutePath == "/rpc/cps.php")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            var json = address.AbsolutePath switch
            {
                "/ajax/user/extra" when Cookies[^1] == "PHPSESSID=expired-session" => """{"error":true,"body":[]}""",
                "/ajax/user/extra" => """{"error":false,"body":{"id":"42"}}""",
                "/ajax/illust/42" => """
                    {"error":false,"body":{"id":"42","title":"Morning","pageCount":2,"xRestrict":0,
                        "tags":{"tags":[{"tag":"landscape"}]}}}
                    """,
                "/ajax/illust/42/pages" => """
                    {"error":false,"body":[
                        {"width":600,"height":900,"urls":{"original":"https://i.pximg.net/one.jpg"}},
                        {"width":900,"height":600,"urls":{"original":"https://i.pximg.net/two.png"}}]}
                    """,
                "/rpc/cps.php" => Uri.UnescapeDataString(address.Query) switch
                {
                    "?keyword=hatsune m&lang=en" => """{"candidates":[{"tag_name":"初音ミク","tag_translation":"hatsune miku"},{"tag_name":"初音ミクAppend","tag_translation":"hatsune miku append"}]}""",
                    "?keyword=twintails&lang=en" => """{"candidates":[{"tag_name":"ツインテール","tag_translation":"twintails"},{"tag_name":"twintails"}]}""",
                    "?keyword=ganyu (&lang=en" => """{"candidates":[{"tag_name":"甘雨(原神)","tag_translation":"Ganyu (Genshin)"},{"tag_name":"甘雨","tag_translation":"Ganyu"}]}""",
                    _ => """{"candidates":[]}"""
                },
                "/ajax/search/artworks/blue%20painter" when address.Query.Contains("s_mode=s_tc", StringComparison.Ordinal) => """
                    {"error":false,"body":{"illustManga":{"total":2,"data":[{"isAdContainer":true},
                        {"id":"1","userId":"900","userName":"Fan of blue painter"},{"id":"2","userId":"700","userName":"Blue Painter"}]}}}
                    """,
                "/ajax/search/artworks/%E3%81%86%E3%81%94%E3%82%A4%E3%83%A9" => """
                    {"error":false,"body":{"illustManga":{"total":5000,"lastPage":2,"data":[
                        {"id":"55","url":"https://i.pximg.net/cover.jpg","xRestrict":0,"illustType":2,"userName":"Someone",
                            "tags":["うごイラ","VOCALOID"]}]}}}
                    """,
                "/ajax/illust/55" => """
                    {"error":false,"body":{"id":"55","pageCount":1,"xRestrict":0,"illustType":2,"width":7,"height":5,
                        "urls":{"original":"https://i.pximg.net/55_ugoira0.jpg","small":"https://i.pximg.net/55_small.jpg"},
                        "tags":{"tags":[{"tag":"初音ミク","translation":{"en":"hatsune miku"}},{"tag":"うごイラ"}]}}}
                    """,
                "/ajax/illust/55/ugoira_meta" => """
                    {"error":false,"body":{"src":"https://i.pximg.net/55_ugoira600x600.zip",
                        "originalSrc":"https://i.pximg.net/55_ugoira1920x1080.zip","mime_type":"image/jpeg",
                        "frames":[{"file":"000000.jpg","delay":40},{"file":"000001.jpg","delay":200}]}}
                    """,
                "/ajax/illust/77" => """
                    {"error":false,"body":{"id":"77","xRestrict":0,"pageCount":1,"urls":{"original":null}}}
                    """,
                "/ajax/user/700/profile/all" => """{"error":false,"body":{"illusts":{"701":null,"702":null},"manga":[]}}""",
                "/ajax/user/800/profile/all" => """{"error":false,"body":{"illusts":[],"manga":[]}}""",
                "/ajax/user/800" => """{"error":true,"body":[]}""",
                "/ajax/user/700/profile/illusts" => """
                    {"error":false,"body":{"works":{
                        "701":{"id":"701","url":"https://i.pximg.net/701.jpg","xRestrict":0,"userId":"700","userName":"Blue Painter","tags":["風景"]},
                        "702":{"id":"702","url":"https://i.pximg.net/702.jpg","xRestrict":0,"userId":"700","userName":"Blue Painter","tags":["初音ミク"]}}}}
                    """,
                "/ajax/illust/99" => """
                    {"error":false,"body":{"id":"99","xRestrict":1,"pageCount":1,
                        "urls":{"original":"https://i.pximg.net/restricted.jpg"}}}
                    """,
                "/ranking.php" when address.Query.Contains("mode=daily_r18", StringComparison.Ordinal) =>
                    """{"contents":[{"illust_id":99,"url":"https://i.pximg.net/restricted.jpg"}],"next":false}""",
                "/ranking.php" => """
                    {"contents":[{"illust_id":42,"url":"https://i.pximg.net/cover.jpg",
                        "illust_content_type":{"sexual":0}}],"next":false}
                    """,
                _ => """
                    {"error":false,"body":{"illustManga":{"total":90,"data":[
                        {"id":"41","url":null,"xRestrict":0},
                        {"id":"42","title":"Morning","url":"https://i.pximg.net/cover.jpg","xRestrict":0},
                        {"id":"99","url":"https://i.pximg.net/restricted.jpg","xRestrict":1},
                        {"id":"100","url":"https://i.pximg.net/restricted-g.jpg","xRestrict":2}]}}}
                    """
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
