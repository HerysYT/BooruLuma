using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class NhentaiGalleryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Feed_loads_only_covers_and_uses_server_page_count_even_for_short_pages()
    {
        using var fixture = new NhentaiFixture();
        using var http = new HttpClient(fixture);
        var client = new RemoteBooruClient(http);

        var first = await client.SearchAsync(BooruSite.Nhentai, "", 0, 60, Token);
        first.Posts.Select(post => post.Id).ShouldBe(new uint[] { 202, 101 });
        first.Posts.ShouldAllBe(post => post.NeedsAlbumDetails && post.MediaItems.Count == 1);
        first.Posts.ShouldAllBe(post => post.Tags.Count == 0 && post.MediaItems[0].HasOriginal == null);
        first.Posts[0].ThumbnailUrl.AbsoluteUri.ShouldBe("https://t1.nhentai.net/galleries/9002/thumb.jpg");
        first.Posts[0].PostUrl.AbsoluteUri.ShouldBe("https://nhentai.net/g/202/");
        first.HasMore.ShouldBeTrue();
        first.NextOffset.ShouldBe(1);
        fixture.Requests.Single().PathAndQuery.ShouldBe("/api/v2/galleries?page=1&per_page=60");

        var last = await client.SearchAsync(BooruSite.Nhentai, "", first.NextOffset, 60, Token);
        last.HasMore.ShouldBeFalse();
        last.NextOffset.ShouldBe(2);
        fixture.Requests.ShouldAllBe(request => !request.PathAndQuery.StartsWith("/api/v2/galleries/"));
    }

    [Fact]
    public async Task Text_search_uses_the_search_api_and_escapes_the_query()
    {
        using var fixture = new NhentaiFixture();
        using var http = new HttpClient(fixture);
        await new RemoteBooruClient(http).SearchAsync(BooruSite.Nhentai, " artist:fixture & landscape ", 1, 30, Token);

        fixture.Requests.Single().PathAndQuery.ShouldBe(
            "/api/v2/search?query=artist%3Afixture%20%26%20landscape&page=2");
    }

    [Fact]
    public async Task Typed_multiword_tags_become_quoted_words_and_explicit_quotes_are_preserved()
    {
        using var fixture = new NhentaiFixture();
        using var http = new HttpClient(fixture);
        await new RemoteBooruClient(http).SearchAsync(BooruSite.Nhentai,
            "artist:fixture_artist tag:\"already quoted\"", 0, 30, Token);

        fixture.Requests.Single().PathAndQuery.ShouldBe("/api/v2/search?query=" +
            Uri.EscapeDataString("artist:\"fixture artist\" tag:\"already quoted\"") + "&page=1");
    }

    [Theory]
    [InlineData("202")]
    [InlineData("https://nhentai.net/g/202/")]
    [InlineData("https://www.nhentai.net/g/202/2/")]
    public async Task Id_and_album_address_search_load_details_directly(string query)
    {
        using var fixture = new NhentaiFixture();
        using var http = new HttpClient(fixture);
        var client = new RemoteBooruClient(http);
        var result = await client.SearchAsync(BooruSite.Nhentai, query, 0, 30, Token);

        result.Posts.Single().Id.ShouldBe(202u);
        result.Posts[0].NeedsAlbumDetails.ShouldBeFalse();
        result.Posts[0].MediaItems.Count.ShouldBe(3);
        result.HasMore.ShouldBeFalse();
        result.TotalCount.ShouldBe(1);
        fixture.Requests.Single().PathAndQuery.ShouldBe("/api/v2/galleries/202");
        (await client.SearchAsync(BooruSite.Nhentai, query, 1, 30, Token)).Posts.ShouldBeEmpty();
        fixture.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Detail_orders_pages_and_keeps_album_cover_separate_from_the_first_image()
    {
        using var fixture = new NhentaiFixture();
        using var http = new HttpClient(fixture);
        var album = (await new RemoteBooruClient(http).GetPostAsync(BooruSite.Nhentai, 202, Token)).ShouldNotBeNull();

        album.MediaItems.Select(media => media.MediaUrl.AbsoluteUri).ShouldBe(new[]
        {
            "https://i1.nhentai.net/galleries/9002/1.jpg",
            "https://i1.nhentai.net/galleries/9002/2.png",
            "https://i1.nhentai.net/galleries/9002/3.webp"
        });
        album.ThumbnailUrl.AbsoluteUri.ShouldBe("https://t1.nhentai.net/galleries/9002/cover.jpg");
        album.MediaItems.ShouldAllBe(media => media.HasOriginal == true && !media.IsVideo);
        album.MediaItems[0].Width.ShouldBe(800);
        album.MediaItems[0].Height.ShouldBe(1200);
        album.Tags.ShouldContain("artist:fixture_artist");
        album.TagCategories["artist:fixture_artist"].ShouldBe(TagCategory.Artist);
        album.Tags.ShouldContain("tag:rolling_hills");
        album.TagCategories["tag:rolling_hills"].ShouldBe(TagCategory.General);
        album.SiteId.ShouldBe(BooruSite.Nhentai.Id);
        album.NeedsAlbumDetails.ShouldBeFalse();
    }

    [Fact]
    public async Task Api_key_is_sent_only_as_authorization_to_the_official_api()
    {
        const string key = "fixture-private-key";
        using var fixture = new NhentaiFixture();
        using var http = new HttpClient(fixture);
        var site = BooruSite.Nhentai with { ApiKey = key };
        var client = new RemoteBooruClient(http);
        await client.SearchAsync(site, "", 0, 30, Token);
        await client.GetPostAsync(site, 202, Token);

        fixture.Requests.ShouldAllBe(request => request.Host == "nhentai.net" && request.Authorization == "Key " + key);
        fixture.Requests.ShouldAllBe(request => !request.PathAndQuery.Contains(key) && !request.PathAndQuery.Contains("api_key"));
        fixture.Requests.ShouldAllBe(request => request.Referrer == BooruSite.Nhentai.BaseUri);
    }

    [Theory]
    [InlineData("https://example.invalid/galleries/9002/1.jpg")]
    [InlineData("https://i1.nhentai.net.example.invalid/galleries/9002/1.jpg")]
    [InlineData("http://i1.nhentai.net/galleries/9002/1.jpg")]
    [InlineData("https://i1.nhentai.net:8443/galleries/9002/1.jpg")]
    [InlineData("https://secret@i1.nhentai.net/galleries/9002/1.jpg")]
    [InlineData("/galleries/9999/1.jpg")]
    [InlineData("/galleries/9002/1.jpg?key=secret")]
    [InlineData("/galleries/9002/subdir/1.jpg")]
    [InlineData("/galleries/9002/1.html")]
    public async Task Detail_rejects_media_outside_the_authorized_album_and_hosts(string path)
    {
        using var fixture = new NhentaiFixture { FirstImagePath = path };
        using var http = new HttpClient(fixture);
        await Should.ThrowAsync<InvalidDataException>(() =>
            new RemoteBooruClient(http).GetPostAsync(BooruSite.Nhentai, 202, Token));
        fixture.Requests.ShouldAllBe(request => request.Host == "nhentai.net");
    }

    [Theory]
    [InlineData("https://i4.nhentai.net/galleries/9002/1.jpg")]
    [InlineData("https://t4.nhentai.net/galleries/9002/1.jpg")]
    public async Task Detail_accepts_the_documented_image_host_range(string path)
    {
        using var fixture = new NhentaiFixture { FirstImagePath = path };
        using var http = new HttpClient(fixture);
        var album = (await new RemoteBooruClient(http).GetPostAsync(BooruSite.Nhentai, 202, Token)).ShouldNotBeNull();
        album.MediaItems[0].MediaUrl.AbsoluteUri.ShouldBe(path);
    }

    [Fact]
    public async Task Album_tile_loads_details_on_open_and_next_page_preserves_the_album()
    {
        using var fixture = new NhentaiFixture();
        using var http = new HttpClient(fixture);
        using var nozomi = new NozomiClient(http);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SaveBooruAsync(BooruSite.Nhentai, previousId: null);
        var cover = model.Rows.SelectMany(row => row.Tiles).First().Post;
        cover.NeedsAlbumDetails.ShouldBeTrue();
        fixture.Requests.ShouldNotContain(request => request.PathAndQuery == "/api/v2/galleries/202");

        model.ShowPreview(cover);
        await UntilAsync(() => !model.IsLoadingAlbum);
        var album = model.SelectedPost.ShouldNotBeNull();
        album.NeedsAlbumDetails.ShouldBeFalse();
        model.SelectedMedia.ShouldBe(album.MediaItems[0]);
        model.NextMediaCommand.Execute(null);
        model.SelectedPost.ShouldBeSameAs(album);
        model.SelectedMedia.ShouldBe(album.MediaItems[1]);
        model.MediaPosition.ShouldBe("2 / 3");
        fixture.Requests.Count(request => request.PathAndQuery == "/api/v2/galleries/202").ShouldBe(1);
    }

    [Fact]
    public async Task A_momentary_failure_while_opening_an_album_recovers_without_showing_an_error()
    {
        using var fixture = new NhentaiFixture { FailFirstDetail = true, FirstDetailStatus = HttpStatusCode.BadGateway };
        using var http = new HttpClient(fixture);
        using var nozomi = new NozomiClient(http);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SaveBooruAsync(BooruSite.Nhentai, previousId: null);
        model.ShowPreview(model.Rows.SelectMany(row => row.Tiles).First().Post);
        await UntilAsync(() => !model.IsLoadingAlbum);
        model.AlbumLoadFailed.ShouldBeFalse();
        model.SelectedPost.ShouldNotBeNull().NeedsAlbumDetails.ShouldBeFalse();
    }

    [Fact]
    public async Task Failed_album_detail_can_be_retried_without_losing_the_cover()
    {
        using var fixture = new NhentaiFixture { FailFirstDetail = true };
        using var http = new HttpClient(fixture);
        using var nozomi = new NozomiClient(http);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http)) { RetryDelays = [] };
        await model.SaveBooruAsync(BooruSite.Nhentai, previousId: null);
        var cover = model.Rows.SelectMany(row => row.Tiles).First().Post;
        model.ShowPreview(cover);
        await UntilAsync(() => !model.IsLoadingAlbum);
        model.AlbumLoadFailed.ShouldBeTrue();
        model.SelectedPost.ShouldBeSameAs(cover);

        await model.LoadSelectedAlbumCommand.ExecuteAsync(null);
        model.AlbumLoadFailed.ShouldBeFalse();
        model.SelectedPost.ShouldNotBeNull().NeedsAlbumDetails.ShouldBeFalse();
        fixture.Requests.Count(request => request.PathAndQuery == "/api/v2/galleries/202").ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_detail_cannot_replace_a_new_selection_or_reopen_a_closed_preview(bool close)
    {
        using var fixture = new NhentaiFixture { FailFirstDetail = true, DelaySecondDetail = true };
        using var http = new HttpClient(fixture);
        using var nozomi = new NozomiClient(http);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http)) { RetryDelays = [] };
        await model.SaveBooruAsync(BooruSite.Nhentai, previousId: null);
        var covers = model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post).ToArray();
        model.ShowPreview(covers[0]);
        await UntilAsync(() => !model.IsLoadingAlbum);
        model.AlbumLoadFailed.ShouldBeTrue();
        var pending = model.LoadSelectedAlbumCommand.ExecuteAsync(null);
        await fixture.DetailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        model.IsLoadingAlbum.ShouldBeTrue();
        if (close)
            model.ClosePreviewCommand.Execute(null);
        else
            model.ShowPreview(covers[1]);

        fixture.ReleaseDetail.TrySetResult();
        await fixture.DetailReturned.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await pending.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await UntilAsync(() => !model.IsLoadingAlbum);
        if (close)
            model.SelectedPost.ShouldBeNull();
        else
            model.SelectedPost.ShouldNotBeNull().Id.ShouldBe(101u);
        model.AlbumLoadFailed.ShouldBeFalse();
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed record RequestInfo(string Host, string PathAndQuery, string? Authorization, Uri? Referrer);

    private sealed class NhentaiFixture : HttpMessageHandler
    {
        private int _detailCount;
        public ConcurrentQueue<RequestInfo> Requests { get; } = new();
        public string? FirstImagePath { get; init; }
        public bool FailFirstDetail { get; init; }
        public HttpStatusCode FirstDetailStatus { get; init; } = HttpStatusCode.NotFound;
        public bool DelaySecondDetail { get; init; }
        public TaskCompletionSource DetailStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDetail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DetailReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri.ShouldNotBeNull();
            Requests.Enqueue(new RequestInfo(uri.Host, uri.PathAndQuery, request.Headers.Authorization?.ToString(), request.Headers.Referrer));
            uri.Host.ShouldBe("nhentai.net");
            if (uri.AbsolutePath is "/api/v2/galleries" or "/api/v2/search")
                return Json(new
                {
                    result = new[] { Cover(202, "9002"), Cover(101, "9001") },
                    num_pages = 2,
                    total = 4
                });
            if (uri.AbsolutePath is "/api/v2/galleries/202" or "/api/v2/galleries/101")
            {
                int detailNumber = Interlocked.Increment(ref _detailCount);
                var first = detailNumber == 1;
                if (first && FailFirstDetail)
                    return new HttpResponseMessage(FirstDetailStatus);
                bool delayed = detailNumber == 2 && DelaySecondDetail;
                if (delayed)
                {
                    DetailStarted.TrySetResult();
                    // Intentionally ignore cancellation to simulate a response completing after navigation.
                    await ReleaseDetail.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                uint id = uri.AbsolutePath.EndsWith("202", StringComparison.Ordinal) ? 202u : 101u;
                var result = Json(Detail(id, id == 202 ? "9002" : "9001"));
                if (delayed)
                    DetailReturned.TrySetResult();
                return result;
            }
            throw new InvalidOperationException("Unexpected fixture request: " + uri.PathAndQuery);
        }

        private static object Cover(uint id, string mediaId) => new
        {
            id, media_id = mediaId, thumbnail = $"/galleries/{mediaId}/thumb.jpg",
            thumbnail_width = 250, thumbnail_height = 350, num_pages = 3
        };

        private object Detail(uint id, string mediaId) => new
        {
            id, media_id = mediaId, cover = new { path = $"/galleries/{mediaId}/cover.jpg" },
            pages = new[]
            {
                Page(3, mediaId, "webp"), Page(1, mediaId, "jpg", FirstImagePath), Page(2, mediaId, "png")
            },
            tags = new[] { new { type = "artist", name = "fixture artist" }, new { type = "tag", name = "rolling hills" } }
        };

        private static object Page(int number, string mediaId, string extension, string? path = null) => new
        {
            number, path = path ?? $"/galleries/{mediaId}/{number}.{extension}", width = 800, height = 1200,
            thumbnail = $"/galleries/{mediaId}/{number}t.jpg"
        };

        private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }
}
