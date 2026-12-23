using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class MoebooruTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string Body = """
        [{"id":42,"file_url":"//files.yande.re/image/original.png","sample_url":"/sample.jpg",
          "preview_url":"/preview.jpg","width":1200,"height":800,"rating":"s","tags":"landscape blue_sky"}]
        """;

    private static BooruSite Site(string host) => new(host, new Uri("https://" + host + "/"), BooruEngine.Moebooru);

    [Theory]
    [InlineData("yande.re")]
    [InlineData("konachan.com")]
    [InlineData("konachan.net")]
    public async Task Search_uses_legacy_post_endpoint_and_preserves_original_media(string host)
    {
        using var fixture = new Fixture(Body);
        using var http = new HttpClient(fixture);
        var result = await new RemoteBooruClient(http).SearchAsync(Site(host), "landscape", 2, 1,
            ContentRatingFilter.Safe, Token);

        fixture.Url!.Host.ShouldBe(host);
        fixture.Url.AbsolutePath.ShouldBe("/post.json");
        fixture.Url.Query.ShouldContain("page=3");
        fixture.Url.Query.ShouldContain("limit=1");
        fixture.Url.Query.ShouldContain("tags=landscape%20rating%3Asafe");
        fixture.Authorization.ShouldBeNull();
        fixture.HasUserAgent.ShouldBeTrue();
        var post = result.Posts.Single();
        post.MediaUrl.AbsoluteUri.ShouldBe("https://files.yande.re/image/original.png");
        post.MediaItems.Single().HasOriginal.ShouldBe(true);
        post.ThumbnailUrl.AbsolutePath.ShouldBe("/preview.jpg");
        post.PreviewUrl.AbsolutePath.ShouldBe("/sample.jpg");
        post.PostUrl.AbsoluteUri.ShouldBe("https://" + host + "/post/show/42");
        post.Rating.ShouldBe(ContentRating.Safe);
        post.Tags.ShouldBe(new[] { "landscape", "blue_sky" });
        result.HasMore.ShouldBeTrue();
        result.NextOffset.ShouldBe(3);
    }

    [Fact]
    public async Task Tag_types_sent_with_the_posts_become_categories()
    {
        using var fixture = new Fixture("{\"posts\":" + Body + ",\"tags\":{\"landscape\":\"general\",\"blue_sky\":\"artist\",\"other\":\"character\"}}");
        using var http = new HttpClient(fixture);
        var post = (await new RemoteBooruClient(http).SearchAsync(Site("yande.re"), "landscape", 0, 1,
            ContentRatingFilter.Safe, Token)).Posts.Single();
        fixture.Url!.Query.ShouldContain("include_tags=1");
        post.TagCategories.Count.ShouldBe(2);
        post.TagCategories["landscape"].ShouldBe(TagCategory.General);
        post.TagCategories["blue_sky"].ShouldBe(TagCategory.Artist);
    }

    [Fact]
    public async Task Canonical_endpoint_preserves_an_existing_alias_site_id()
    {
        using var fixture = new Fixture(Body);
        using var http = new HttpClient(fixture);
        var site = Site("www.yande.re");
        var result = await new RemoteBooruClient(http).SearchAsync(site, "", 0, 2, Token);
        fixture.Url!.Host.ShouldBe("yande.re");
        result.Posts.Single().SiteId.ShouldBe(site.Id);
        result.Posts.Single().PostUrl.Host.ShouldBe("yande.re");
        result.HasMore.ShouldBeFalse();
    }

    [Fact]
    public async Task Refresh_uses_id_search_and_excludes_other_returned_ids()
    {
        using var fixture = new Fixture(Body);
        using var http = new HttpClient(fixture);
        var client = new RemoteBooruClient(http);
        var post = await client.GetPostAsync(Site("konachan.com"), 42, Token);
        fixture.Url!.Query.ShouldContain("tags=id%3A42");
        post.ShouldNotBeNull().Id.ShouldBe(42u);
        (await client.GetPostAsync(Site("konachan.com"), 43, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task Konachan_safe_filters_any_unexpected_non_safe_results()
    {
        using var fixture = new Fixture("""
            [{"id":1,"file_url":"/safe.png","rating":"s"},
             {"id":2,"file_url":"/questionable.png","rating":"q"},
             {"id":3,"file_url":"/explicit.png","rating":"e"},
             {"id":4,"file_url":"/unknown.png"}]
            """);
        using var http = new HttpClient(fixture);
        var result = await new RemoteBooruClient(http).SearchAsync(Site("konachan.net"), "rating:explicit", 0, 4,
            ContentRatingFilter.All, Token);
        result.Posts.Select(post => post.Id).ShouldBe(new uint[] { 1 });
        fixture.Url!.Query.ShouldContain("tags=rating%3Asafe");
        result.HasMore.ShouldBeTrue();
    }

    [Fact]
    public async Task Local_filter_enforces_multiple_ratings_and_keeps_pagination_based_on_raw_page()
    {
        using var fixture = new Fixture("""
            [{"id":1,"file_url":"/safe.png","rating":"s"},
             {"id":2,"file_url":"/questionable.png","rating":"q"},
             {"id":3,"file_url":"/explicit.png","rating":"e"}]
            """);
        using var http = new HttpClient(fixture);
        var result = await new RemoteBooruClient(http).SearchAsync(Site("yande.re"), "landscape rating:q", 0, 3,
            ContentRatingFilter.Safe | ContentRatingFilter.Explicit, Token);
        result.Posts.Select(post => post.Id).ShouldBe(new uint[] { 1, 3 });
        fixture.Url!.Query.ShouldContain("tags=landscape");
        result.HasMore.ShouldBeTrue();
    }

    [Theory]
    [InlineData("https://evil.invalid/")]
    [InlineData("https://yande.re/other/")]
    [InlineData("https://yande.re:8443/")]
    [InlineData("http://yande.re/")]
    public async Task Noncanonical_addresses_are_rejected_before_requests(string address)
    {
        using var fixture = new Fixture(Body);
        using var http = new HttpClient(fixture);
        await Should.ThrowAsync<ArgumentException>(() => new RemoteBooruClient(http).SearchAsync(
            Site("yande.re") with { BaseUri = new Uri(address) }, "", 0, 1, Token));
        fixture.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Public_lookup_does_not_send_credentials()
    {
        using var fixture = new Fixture(Body);
        using var http = new HttpClient(fixture);
        await Should.ThrowAsync<ArgumentException>(() => new RemoteBooruClient(http).SearchAsync(
            Site("yande.re") with { UserId = "fixture", ApiKey = "fixture-secret" }, "", 0, 1, Token));
        fixture.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Html_challenge_is_reported_without_parsing_as_posts()
    {
        using var fixture = new Fixture("<html>verification</html>");
        using var http = new HttpClient(fixture);
        await Should.ThrowAsync<InvalidDataException>(() => new RemoteBooruClient(http).SearchAsync(
            Site("konachan.com"), "", 0, 1, Token));
    }

    [Fact]
    public async Task Deleted_and_duplicate_posts_are_skipped()
    {
        using var fixture = new Fixture("""
            [{"id":42,"file_url":"/deleted.png","status":"deleted"},
             {"id":43,"file_url":"/full.png"},
             {"id":43,"file_url":"/full.png"}]
            """);
        using var http = new HttpClient(fixture);
        var result = await new RemoteBooruClient(http).SearchAsync(Site("konachan.com"), "", 0, 3, Token);
        result.Posts.Select(post => post.Id).ShouldBe(new uint[] { 43 });
        result.HasMore.ShouldBeTrue();
    }

    private sealed class Fixture(string body) : HttpMessageHandler
    {
        public Uri? Url { get; private set; }
        public string? Authorization { get; private set; }
        public bool HasUserAgent { get; private set; }
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Count++;
            Url = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            HasUserAgent = request.Headers.UserAgent.Any();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
