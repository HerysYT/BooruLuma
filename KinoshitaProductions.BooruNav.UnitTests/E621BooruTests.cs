using System.Diagnostics;
using System.Net;
using System.Text;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Media;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class E621BooruTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Modern_files_and_nested_tags_are_mapped_to_original_media(bool wrapped)
    {
        var array = "[" + ModernPost + "]";
        using var fixture = new ApiFixture(wrapped ? "{\"posts\":" + array + "}" : array);
        using var http = new HttpClient(fixture);
        var page = await new RemoteBooruClient(http).SearchAsync(BooruSite.E621, "landscape", 0, 1, Token);

        var post = page.Posts.Single();
        post.Id.ShouldBe(42u);
        post.SiteId.ShouldBe(BooruSite.E621.Id);
        post.PostUrl.AbsoluteUri.ShouldBe("https://e621.net/posts/42");
        post.MediaUrl.AbsoluteUri.ShouldBe("https://static1.e621.net/data/fixture.png");
        post.PreviewUrl.AbsoluteUri.ShouldBe("https://static1.e621.net/data/sample/fixture.jpg");
        post.ThumbnailUrl.AbsoluteUri.ShouldBe("https://static1.e621.net/data/preview/fixture.jpg");
        post.MediaItems[0].HasOriginal.ShouldBe(true);
        post.Width.ShouldBe(1600);
        post.Height.ShouldBe(1200);
        post.Tags.ShouldContain("fixture_artist");
        post.Tags.ShouldContain("canine");
        post.TagCategories["fixture_artist"].ShouldBe(TagCategory.Artist);
        post.TagCategories["highres"].ShouldBe(TagCategory.Metadata);
        post.Rating.ShouldBe(ContentRating.Safe);
        page.HasMore.ShouldBeTrue();
        page.NextOffset.ShouldBe(1);
        fixture.Requests.Single().Url.ShouldBe("https://e621.net/posts.json?mode=extended&limit=1&page=1&tags=landscape");
        fixture.Requests.Single().UserAgent.ShouldContain("BooruLuma/1.0");
    }

    [Fact]
    public async Task Tags_sent_as_a_plain_list_still_reach_the_post()
    {
        const string post = """
            {"id":44,"rating":"s","file":{"url":"https://static1.e621.net/data/fixture.png","ext":"png"},
             "preview":{"url":"https://static1.e621.net/data/preview/fixture.jpg"},"tags":["fixture_artist","canine"]}
            """;
        using var fixture = new ApiFixture("[" + post + "]");
        using var http = new HttpClient(fixture);
        (await new RemoteBooruClient(http).SearchAsync(BooruSite.E621, "", 0, 1, Token)).Posts.Single().Tags
            .ShouldBe(["fixture_artist", "canine"]);
    }

    [Fact]
    public async Task Legacy_files_are_accepted_without_requiring_the_deprecated_v1_parameter()
    {
        const string post = """
            {"id":43,"rating":"q","file":{"url":"https://static1.e621.net/data/fixture.webm","ext":"webm","width":640,"height":480},
             "preview":{"url":"https://static1.e621.net/data/preview/fixture.jpg"},"tags":{"general":["landscape"]}}
            """;
        using var fixture = new ApiFixture("{\"post\":" + post + "}");
        using var http = new HttpClient(fixture);
        var result = (await new RemoteBooruClient(http).GetPostAsync(BooruSite.E621, 43, Token)).ShouldNotBeNull();

        result.IsVideo.ShouldBeTrue();
        result.PreviewUrl.ShouldBe(result.ThumbnailUrl);
        result.Rating.ShouldBe(ContentRating.Questionable);
        fixture.Requests.Single().Url.ShouldBe("https://e621.net/posts/43.json?mode=extended");
    }

    [Fact]
    public async Task Search_preserves_api_pagination_when_hidden_or_filtered_posts_are_removed()
    {
        var explicitPost = ModernPost.Replace("\"s\"", "\"e\"");
        var hidden = ModernPost.Replace("\"https://static1.e621.net/data/fixture.png\"", "null");
        using var fixture = new ApiFixture("{\"posts\":[" + explicitPost + "," + hidden + "]}");
        using var http = new HttpClient(fixture);
        var page = await new RemoteBooruClient(http).SearchAsync(BooruSite.E621, "landscape rating:explicit", 2, 2,
            ContentRatingFilter.Safe, Token);

        page.Posts.ShouldBeEmpty();
        page.HasMore.ShouldBeTrue();
        page.NextOffset.ShouldBe(3);
        fixture.Requests.Single().Url.ShouldContain("page=3&tags=landscape%20rating%3Asafe");
    }

    [Fact]
    public async Task E926_keeps_safe_posts_even_if_server_returns_an_explicit_post()
    {
        var explicitPost = ModernPost.Replace("\"id\":42", "\"id\":44").Replace("\"s\"", "\"e\"");
        using var fixture = new ApiFixture("{\"posts\":[" + ModernPost + "," + explicitPost + "]}");
        using var http = new HttpClient(fixture);
        var page = await new RemoteBooruClient(http).SearchAsync(BooruSite.E926, "landscape", 0, 2, Token);

        page.Posts.Select(post => post.Id).ShouldBe(new uint[] { 42 });
        page.Posts.Single().SiteId.ShouldBe(BooruSite.E926.Id);
        fixture.Requests.Single().Url.ShouldStartWith("https://e926.net/posts.json?");
    }

    [Fact]
    public async Task Credentials_stay_in_basic_authorization_on_the_canonical_api_host()
    {
        using var fixture = new ApiFixture("{\"posts\":[]}");
        using var http = new HttpClient(fixture);
        var site = BooruSite.E621 with { BaseUri = new Uri("https://www.e621.net/"), UserId = "fixture-user", ApiKey = "fixture-key" };
        await new RemoteBooruClient(http).SearchAsync(site, "landscape", 0, 20, Token);

        var request = fixture.Requests.Single();
        request.Url.ShouldStartWith("https://e621.net/posts.json?");
        request.Url.ShouldNotContain("fixture");
        request.Authorization.ShouldBe("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-user:fixture-key")));
    }

    [Theory]
    [InlineData("fixture-user", null)]
    [InlineData(null, "fixture-key")]
    [InlineData("invalid:user", "fixture-key")]
    public async Task Partial_or_invalid_credentials_fail_before_a_network_request(string? user, string? key)
    {
        using var fixture = new ApiFixture("{\"posts\":[]}");
        using var http = new HttpClient(fixture);
        var client = new RemoteBooruClient(http);
        await Should.ThrowAsync<BooruAuthenticationException>(() => client.SearchAsync(
            BooruSite.E621 with { UserId = user, ApiKey = key }, "", 0, 20, Token));
        fixture.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Access_denials_are_reported_as_authentication_failures(int code)
    {
        using var fixture = new ApiFixture("{}", (HttpStatusCode)code);
        using var http = new HttpClient(fixture);
        await Should.ThrowAsync<BooruAuthenticationException>(() => new RemoteBooruClient(http)
            .SearchAsync(BooruSite.E621, "", 0, 20, Token));
    }

    [Fact]
    public async Task Current_detail_response_is_the_post_itself()
    {
        using var fixture = new ApiFixture(ModernPost);
        using var http = new HttpClient(fixture);
        var post = await new RemoteBooruClient(http).GetPostAsync(BooruSite.E621, 42, Token);
        post.ShouldNotBeNull().Id.ShouldBe(42u);
    }

    [Fact]
    public async Task Missing_single_post_returns_null()
    {
        using var fixture = new ApiFixture("{}", HttpStatusCode.NotFound);
        using var http = new HttpClient(fixture);
        (await new RemoteBooruClient(http).GetPostAsync(BooruSite.E621, 42, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task Unknown_media_hosts_and_hidden_originals_are_not_exposed_as_downloads()
    {
        var foreign = ModernPost.Replace("https://static1.e621.net/data/fixture.png", "https://unrelated.example/fixture.png");
        var hidden = ModernPost.Replace("\"https://static1.e621.net/data/fixture.png\"", "null");
        using var fixture = new ApiFixture("{\"posts\":[" + foreign + "," + hidden + "]}");
        using var http = new HttpClient(fixture);
        (await new RemoteBooruClient(http).SearchAsync(BooruSite.E621, "", 0, 20, Token)).Posts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Request_starts_are_spaced_across_client_instances()
    {
        using var fixture = new ApiFixture("{\"posts\":[]}");
        using var http = new HttpClient(fixture);
        await new RemoteBooruClient(http).SearchAsync(BooruSite.E621, "", 0, 20, Token);
        await new RemoteBooruClient(http).SearchAsync(BooruSite.E926, "", 0, 20, Token);

        Stopwatch.GetElapsedTime(fixture.Requests[0].Started, fixture.Requests[1].Started)
            .ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(950));
    }

    [Fact]
    public async Task Cancelled_request_never_reaches_the_transport()
    {
        using var fixture = new ApiFixture("{\"posts\":[]}");
        using var http = new HttpClient(fixture);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => new RemoteBooruClient(http)
            .SearchAsync(BooruSite.E621, "", 0, 20, cancelled.Token));
        fixture.Requests.ShouldBeEmpty();
    }

    private const string ModernPost = """
        {"id":42,"rating":"s","flags":{"deleted":false},
         "files":{"meta":{"ext":"png"},
          "original":{"url":"https://static1.e621.net/data/fixture.png","width":1600,"height":1200},
          "preview":{"jpg":"https://static1.e621.net/data/preview/fixture.jpg"},
          "sample":{"jpg":"https://static1.e621.net/data/sample/fixture.jpg"}},
         "tags":{"general":["landscape"],"artist":["fixture_artist"],"species":["canine"],"meta":["highres"]}}
        """;

    private sealed record Request(string Url, string? Authorization, string UserAgent, long Started);

    private sealed class ApiFixture(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<Request> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Add(new Request(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Headers.UserAgent.ToString(), Stopwatch.GetTimestamp()));
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
