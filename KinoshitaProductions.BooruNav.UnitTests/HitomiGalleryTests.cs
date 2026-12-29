using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class HitomiGalleryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string CoverHash = new string('a', 61) + "abc";
    private static readonly string PageHash = new string('b', 61) + "123";
    private static readonly string LastHash = new string('c', 61) + "456";

    [Fact]
    public async Task Gallery_tile_opens_the_album_and_next_media_keeps_the_same_album()
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        using var nozomi = new NozomiClient(http);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));

        await model.SaveBooruAsync(BooruSite.Hitomi, previousId: null);
        var tiles = model.Rows.SelectMany(row => row.Tiles).ToArray();
        tiles.Select(tile => tile.Post.Id).ShouldBe(new uint[] { 202, 101, 303 });
        var album = tiles[0].Post;
        model.ShowPreview(album);
        model.SelectedMedia.ShouldBe(album.MediaItems[0]);
        model.NextMediaCommand.Execute(null);
        model.SelectedPost.ShouldBeSameAs(album);
        model.SelectedMedia.ShouldBe(album.MediaItems[1]);
        model.MediaPosition.ShouldBe("2 / 3");
    }

    [Fact]
    public async Task Feed_keeps_one_cover_per_album_and_all_pages_in_their_original_order()
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        var client = new RemoteBooruClient(http);

        var page = await client.SearchAsync(BooruSite.Hitomi, "", 0, 2, Token);

        page.Posts.Select(post => post.Id).ShouldBe(new uint[] { 202, 101 });
        page.TotalCount.ShouldBe(3);
        page.HasMore.ShouldBeTrue();
        page.NextOffset.ShouldBe(1);
        var album = page.Posts[0];
        album.SiteId.ShouldBe(BooruSite.Hitomi.Id);
        album.PostUrl.AbsoluteUri.ShouldBe("https://hitomi.la/reader/202.html");
        album.MediaItems.Count.ShouldBe(3);
        album.ThumbnailUrl.AbsoluteUri.ShouldBe(
            $"https://btn.gold-usergeneratedcontent.net/webpbigtn/c/ab/{CoverHash}.webp");
        album.MediaItems.Select(media => Path.GetFileNameWithoutExtension(media.MediaUrl.AbsolutePath))
            .ShouldBe(new[] { CoverHash, PageHash, LastHash });
        album.MediaItems[0].MediaUrl.AbsoluteUri.ShouldBe(
            $"https://w2.gold-usergeneratedcontent.net/1234567890/3243/{CoverHash}.webp");
        album.MediaItems[1].MediaUrl.AbsoluteUri.ShouldBe(
            $"https://w1.gold-usergeneratedcontent.net/1234567890/786/{PageHash}.webp");
        album.MediaItems.ShouldAllBe(media => media.HasOriginal == true && !media.IsVideo);
        album.MediaItems[0].Width.ShouldBe(800);
        album.MediaItems[0].Height.ShouldBe(1200);
        page.Posts[1].MediaItems.Count.ShouldBe(2);
        fixture.Requests.Single(request => request.Path == "/index-all.nozomi").Range.ShouldBe("bytes=0-7");
        fixture.Requests.Count(request => request.Path == "/gg.js").ShouldBe(1);
        fixture.Requests.ShouldAllBe(request => request.Referrer == BooruSite.Hitomi.BaseUri);

        var next = await client.SearchAsync(BooruSite.Hitomi, "", page.NextOffset, 2, Token);
        next.Posts.Select(post => post.Id).ShouldBe(new uint[] { 303 });
        next.HasMore.ShouldBeFalse();
        next.TotalCount.ShouldBe(3);
        fixture.Requests.Last(request => request.Path == "/index-all.nozomi").Range.ShouldBe("bytes=8-15");
    }

    [Theory]
    [InlineData("202")]
    [InlineData("https://hitomi.la/reader/202.html#2")]
    [InlineData("https://www.hitomi.la/manga/example-title-202.html")]
    public async Task Album_address_search_opens_the_requested_album_without_scanning_the_feed(string query)
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        var page = await new RemoteBooruClient(http).SearchAsync(BooruSite.Hitomi, query, 0, 30, Token);

        page.Posts.Single().Id.ShouldBe(202u);
        page.HasMore.ShouldBeFalse();
        page.TotalCount.ShouldBe(1);
        fixture.Requests.ShouldNotContain(request => request.Path.EndsWith(".nozomi", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_by_id_preserves_the_full_album_even_without_rating_filters()
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        var album = await new RemoteBooruClient(http).GetPostAsync(BooruSite.Hitomi, 202, Token);

        album.ShouldNotBeNull().MediaItems.Count.ShouldBe(3);
        album.Tags.ShouldContain("artist:fixture_artist");
        album.Tags.ShouldContain("tag:scenery");
        album.TagCategories["artist:fixture_artist"].ShouldBe(TagCategory.Artist);
        fixture.Requests.ShouldNotContain(request => request.Path.EndsWith(".nozomi", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Namespace_intersection_and_exclusion_keep_the_matching_album_order()
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        var page = await new RemoteBooruClient(http).SearchAsync(
            BooruSite.Hitomi, "artist:fixture_artist tag:scenery -tag:sketch", 0, 30, Token);

        page.Posts.Select(post => post.Id).ShouldBe(new uint[] { 303, 202 });
        page.HasMore.ShouldBeFalse();
        page.TotalCount.ShouldBe(2);
        fixture.Requests.ShouldContain(request => request.Path == "/artist/fixture artist-all.nozomi");
        fixture.Requests.ShouldContain(request => request.Path == "/tag/scenery-all.nozomi");
        fixture.Requests.ShouldContain(request => request.Path == "/tag/sketch-all.nozomi");
    }

    [Theory]
    [InlineData("tag:scenery language:english", "/tag/scenery-english.nozomi", 202u)]
    [InlineData("tag:scenery order:popular", "/tag/popular/year/scenery-all.nozomi", 303u)]
    [InlineData("language:english order:popular", "/popular/year-english.nozomi", 101u)]
    public async Task One_tag_with_a_language_reads_only_the_ready_index(string query, string path, uint first)
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        var page = await new RemoteBooruClient(http).SearchAsync(BooruSite.Hitomi,
            query.Replace("order:popular", PopularOrder.Term), 0, 30, Token);

        page.Posts[0].Id.ShouldBe(first);
        fixture.Requests.Where(request => request.Path.EndsWith(".nozomi", StringComparison.Ordinal))
            .Select(request => request.Path).ShouldBe(new[] { path });
    }

    [Fact]
    public async Task Broken_album_does_not_hide_the_page_and_animations_are_videos()
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        var client = new RemoteBooruClient(http);

        var page = await client.SearchAsync(BooruSite.Hitomi, "type:anime", 0, 30, Token);
        var video = page.Posts.Single();
        video.Id.ShouldBe(505u);
        video.MediaItems.Single().IsVideo.ShouldBeTrue();
        video.MediaUrl.AbsoluteUri.ShouldBe("https://streaming.gold-usergeneratedcontent.net/videos/a%20clip.mp4");
        video.ThumbnailUrl.Host.ShouldBe("btn.gold-usergeneratedcontent.net");
        video.TagCategories["type:anime"].ShouldBe(TagCategory.Metadata);
        video.Tags.ShouldContain("language:english");
        MediaRefererHandler.For(video.MediaUrl).ShouldBe(BooruSite.Hitomi.BaseUri);
        await Should.ThrowAsync<InvalidDataException>(() => client.SearchAsync(BooruSite.Hitomi, "type:broken", 0, 30, Token));
    }

    [Theory]
    [InlineData("portug", "language:portuguese")]
    [InlineData("language:", "language:japanese")]
    [InlineData("type:ani", "type:anime")]
    public async Task Languages_and_types_are_suggested(string typed, string expected)
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        (await new BooruTagClient(http).SuggestAsync(BooruSite.Hitomi, typed, Token)).ShouldContain(tag => tag.Name == expected);
    }

    [Fact]
    public async Task Text_search_uses_the_versioned_tree_and_reads_the_referenced_id_range()
    {
        using var fixture = new HitomiFixture();
        using var http = new HttpClient(fixture);
        var client = new RemoteBooruClient(http);

        var page = await client.SearchAsync(BooruSite.Hitomi, "fixture_cover", 0, 30, Token);

        page.Posts.Select(post => post.Id).ShouldBe(new uint[] { 303, 202 });
        fixture.Requests.Single(request => request.Path == "/galleriesindex/galleries.123.index").Range
            .ShouldBe("bytes=0-463");
        fixture.Requests.Single(request => request.Path == "/galleriesindex/galleries.123.data").Range
            .ShouldBe("bytes=8-19");
    }

    [Fact]
    public async Task Missing_album_is_empty_and_malformed_range_is_rejected()
    {
        using var fixture = new HitomiFixture { InvalidRange = true };
        using var http = new HttpClient(fixture);
        var client = new RemoteBooruClient(http);

        (await client.GetPostAsync(BooruSite.Hitomi, 999, Token)).ShouldBeNull();
        await Should.ThrowAsync<InvalidDataException>(() =>
            client.SearchAsync(BooruSite.Hitomi, "", 0, 2, Token));
    }

    [Fact]
    public async Task Unknown_routing_script_is_rejected_without_using_an_arbitrary_host()
    {
        using var fixture = new HitomiFixture { RoutingScript = "gg = { changed: true };" };
        using var http = new HttpClient(fixture);

        await Should.ThrowAsync<InvalidDataException>(() =>
            new RemoteBooruClient(http).GetPostAsync(BooruSite.Hitomi, 202, Token));
        fixture.Requests.ShouldAllBe(request => request.Host == "ltn.gold-usergeneratedcontent.net");
    }

    [Theory]
    [InlineData("atn.gold-usergeneratedcontent.net", "https://hitomi.la/")]
    [InlineData("btn.gold-usergeneratedcontent.net", "https://hitomi.la/")]
    [InlineData("w1.gold-usergeneratedcontent.net", "https://hitomi.la/")]
    [InlineData("w2.gold-usergeneratedcontent.net", "https://hitomi.la/")]
    [InlineData("qtn.gold-usergeneratedcontent.net", "https://nozomi.la/")]
    [InlineData("w.gold-usergeneratedcontent.net", "https://nozomi.la/")]
    public void Media_hosts_use_the_source_specific_referrer(string host, string expected)
    {
        MediaRefererHandler.For(new Uri($"https://{host}/example.webp")).AbsoluteUri.ShouldBe(expected);
    }

    private sealed record RequestInfo(string Host, string Path, string? Range, Uri? Referrer);

    private sealed class HitomiFixture : HttpMessageHandler
    {
        private readonly Dictionary<string, uint[]> _indexes = new()
        {
            ["/index-all.nozomi"] = [202, 101, 303],
            ["/artist/fixture artist-all.nozomi"] = [303, 202, 101],
            ["/tag/scenery-all.nozomi"] = [202, 303, 101],
            ["/tag/sketch-all.nozomi"] = [101],
            ["/tag/scenery-english.nozomi"] = [202],
            ["/tag/popular/year/scenery-all.nozomi"] = [303, 202],
            ["/popular/year-english.nozomi"] = [101, 202],
            ["/type/anime-all.nozomi"] = [404, 505],
            ["/type/broken-all.nozomi"] = [404]
        };

        public ConcurrentQueue<RequestInfo> Requests { get; } = new();
        public bool InvalidRange { get; init; }
        public string RoutingScript { get; init; } = """
            gg = {
                m: function(g) { var o = 0; switch(g) { case 3243: o = 1; break; } return o; },
                b: '1234567890/'
            };
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri.ShouldNotBeNull();
            string path = Uri.UnescapeDataString(uri.AbsolutePath);
            Requests.Enqueue(new RequestInfo(uri.Host, path, request.Headers.Range?.ToString(), request.Headers.Referrer));
            if (_indexes.TryGetValue(path, out var ids))
                return Task.FromResult(IndexResponse(ids, request.Headers.Range));
            if (path == "/galleries/404.js")
                return Task.FromResult(TextResponse("<html>"));
            if (path == "/galleries/505.js")
                return Task.FromResult(TextResponse($$"""
                    var galleryinfo = {"title":"Clip","type":"anime","language":"english","videofilename":"a clip.mp4","files":[{"hash":"{{CoverHash}}"}]};
                    """));
            if (path == "/gg.js")
                return Task.FromResult(TextResponse(RoutingScript));
            if (path == "/galleriesindex/version")
                return Task.FromResult(TextResponse("123"));
            if (path == "/galleriesindex/galleries.123.index")
            {
                var node = new byte[464];
                BinaryPrimitives.WriteInt32BigEndian(node, 1);
                BinaryPrimitives.WriteInt32BigEndian(node.AsSpan(4), 4);
                SHA256.HashData("fixture cover"u8).AsSpan(0, 4).CopyTo(node.AsSpan(8));
                BinaryPrimitives.WriteInt32BigEndian(node.AsSpan(12), 1);
                BinaryPrimitives.WriteInt64BigEndian(node.AsSpan(16), 8);
                BinaryPrimitives.WriteInt32BigEndian(node.AsSpan(24), 12);
                return Task.FromResult(RangeResponse(node, request.Headers.Range));
            }
            if (path == "/galleriesindex/galleries.123.data")
                return Task.FromResult(IndexResponse([0, 0, 2, 202, 303], request.Headers.Range));
            if (path is "/galleries/202.js" or "/galleries/101.js" or "/galleries/303.js")
            {
                string[] hashes = path == "/galleries/202.js" ? [CoverHash, PageHash, LastHash] : [PageHash, LastHash];
                var files = hashes.Select((hash, index) => new
                {
                    hash, name = $"{index + 1}.jpg", width = 800 + index, height = 1200 + index
                });
                var body = JsonSerializer.Serialize(new
                {
                    title = "Fixture album",
                    files,
                    artists = new[] { new { artist = "fixture artist" } },
                    tags = new[] { new { tag = "scenery" } }
                });
                return Task.FromResult(TextResponse("var galleryinfo = " + body + ";"));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private HttpResponseMessage IndexResponse(uint[] ids, RangeHeaderValue? range)
        {
            byte[] all = new byte[ids.Length * 4];
            for (int index = 0; index < ids.Length; index++)
                BinaryPrimitives.WriteUInt32BigEndian(all.AsSpan(index * 4, 4), ids[index]);
            return RangeResponse(all, range);
        }

        private HttpResponseMessage RangeResponse(byte[] all, RangeHeaderValue? range)
        {
            if (range is null)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(all) };

            var requested = range.Ranges.Single();
            long start = requested.From!.Value;
            long end = Math.Min(requested.To!.Value, all.Length - 1L);
            if (start >= all.Length)
                return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            var content = new ByteArrayContent(all.AsSpan((int)start, (int)(end - start + 1)).ToArray());
            content.Headers.ContentRange = new ContentRangeHeaderValue(
                InvalidRange ? start + 4 : start, InvalidRange ? end + 4 : end, InvalidRange ? all.Length + 4 : all.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }

        private static HttpResponseMessage TextResponse(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/javascript") };
    }
}
