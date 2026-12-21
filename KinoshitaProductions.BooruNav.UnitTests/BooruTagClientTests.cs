using System;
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

public sealed class BooruTagClientTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly BooruSite Dapi = new("Fixture", new Uri("https://fixture.invalid/"), BooruEngine.Dapi);

    [Fact]
    public async Task Pixiv_orders_matching_tags_by_visits_without_claiming_post_counts()
    {
        using var handler = new Handler("""
            {"candidates":[{"tag_name":"landmark","access_count":"7"},
                {"tag_name":"Landscape","access_count":"100"},{"tag_name":"other","access_count":"500"}]}
            """);
        using var http = new HttpClient(handler);
        var results = await new BooruTagClient(http).SuggestAsync(BooruSite.Pixiv, "land", Token);
        handler.Uri!.AbsoluteUri.ShouldBe("https://www.pixiv.net/rpc/cps.php?keyword=land&lang=en");
        results.ShouldBe(new[] { new TagSuggestion("Landscape", null), new TagSuggestion("landmark", null) });
    }

    [Fact]
    public async Task Safebooru_uses_its_autocomplete_and_real_label_counts()
    {
        using var handler = new Handler("""
            [{"label":"landscape (10039)","value":"landscape"},
             {"label":"landing (293)","value":"landing"},
             {"label":"unrelated (20000)","value":"unrelated"}]
            """);
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        var suggestions = await client.SuggestAsync(BooruSite.Safebooru, "land", Token);

        handler.Uri!.AbsolutePath.ShouldBe("/autocomplete.php");
        handler.Uri.Query.ShouldBe("?q=land");
        suggestions.ShouldBe(new[] { new TagSuggestion("landscape", 10039), new TagSuggestion("landing", 293) });
        await client.SuggestAsync(BooruSite.Safebooru, "LAND", Token);
        handler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Dapi_supports_xml_and_escapes_literal_prefix_characters()
    {
        using var handler = new Handler("""
            <tags><tag name="round_eyewear" count="42074"/><tag name="round_glasses" count="825"/>
            <tag name="rounded_corners" count="100000"/></tags>
            """);
        using var http = new HttpClient(handler);
        var suggestions = await new BooruTagClient(http).SuggestAsync(Dapi, "round_", Token);

        handler.Uri!.Query.ShouldContain("name_pattern=round%5C_%25");
        suggestions.Select(tag => tag.Name).ShouldBe(new[] { "round_eyewear", "round_glasses" });
        suggestions[1].Count.ShouldBe(825);
    }

    [Fact]
    public async Task Dapi_credentials_and_json_envelope_are_supported()
    {
        using var handler = new Handler("""{"tag":[{"name":"landscape","count":123},{"name":"landing","count":"12"}]}""");
        using var http = new HttpClient(handler);
        var suggestions = await new BooruTagClient(http).SuggestAsync(Dapi with { UserId = "55", ApiKey = "test&key" }, "l", Token);

        handler.Uri!.Query.ShouldContain("user_id=55");
        handler.Uri.Query.ShouldContain("api_key=test%26key");
        suggestions[0].Count.ShouldBe(123);
    }

    [Fact]
    public async Task Danbooru_uses_tag_search_and_basic_authentication()
    {
        using var handler = new Handler("""[{"name":"landscape","post_count":9876}]""");
        using var http = new HttpClient(handler);
        var site = Dapi with { Engine = BooruEngine.Danbooru, UserId = "testuser", ApiKey = "test-key" };
        var suggestions = await new BooruTagClient(http).SuggestAsync(site, "l", Token);

        handler.Uri!.AbsolutePath.ShouldBe("/tags.json");
        handler.Uri.Query.ShouldContain("search%5Bname_matches%5D=l%2A");
        handler.Uri.Query.ShouldContain("search%5Border%5D=count");
        handler.Authorization.ShouldBe("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("testuser:test-key")));
        suggestions.Single().Count.ShouldBe(9876);
    }

    [Fact]
    public async Task Nozomi_letter_cache_serves_multiple_prefixes_and_sorts_counts()
    {
        using var handler = new Handler("""{"landscape":16380,"landing":70,"lantern":900,"long_hair":2000000}""");
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        var first = await client.SuggestAsync(BooruSite.Nozomi, "land", Token);
        var second = await client.SuggestAsync(BooruSite.Nozomi, "lan", Token);

        handler.Uri!.AbsoluteUri.ShouldBe("https://j.gold-usergeneratedcontent.net/search-l.json");
        handler.Calls.ShouldBe(1);
        first.Select(tag => tag.Name).ShouldBe(new[] { "landscape", "landing" });
        second.Select(tag => tag.Name).ShouldBe(new[] { "landscape", "lantern", "landing" });
    }

    [Fact]
    public async Task Suggestions_are_deduplicated_bounded_and_never_invent_missing_counts()
    {
        var json = "[" + string.Join(',', Enumerable.Range(0, 20).Select(i => $$"""{"name":"land_{{i}}","count":{{i}}}""")) +
            """,{"name":"land","count":1},{"name":"land_19","count":9},{"name":"invalid tag","count":100}]""";
        using var handler = new Handler(json);
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        var suggestions = await client.SuggestAsync(Dapi, "land", Token);
        suggestions.Count.ShouldBe(12);
        suggestions[0].Name.ShouldBe("land");
        suggestions[1].ShouldBe(new TagSuggestion("land_19", 19));

        handler.Content = """[{"name":"unknown"},{"name":"unknown_negative","count":-1}]""";
        var missing = await client.SuggestAsync(Dapi, "unknown", Token);
        missing.ShouldAllBe(tag => tag.Count == null);
    }

    [Fact]
    public async Task Cache_is_isolated_by_site_and_credentials()
    {
        using var handler = new Handler("""[{"name":"landscape","count":1}]""");
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        await client.SuggestAsync(Dapi, "land", Token);
        await client.SuggestAsync(Dapi with { BaseUri = new Uri("https://other.invalid/") }, "land", Token);
        await client.SuggestAsync(Dapi with { UserId = "55", ApiKey = "key" }, "land", Token);
        handler.Calls.ShouldBe(3);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Authentication_failure_is_explicit_and_not_cached(int status)
    {
        using var handler = new Handler("", (HttpStatusCode)status);
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        await Should.ThrowAsync<BooruAuthenticationException>(() => client.SuggestAsync(Dapi, "l", Token));
        handler.Status = HttpStatusCode.OK;
        handler.Content = """[{"name":"landscape","count":1}]""";
        (await client.SuggestAsync(Dapi, "l", Token)).Count.ShouldBe(1);
        handler.Calls.ShouldBe(2);
    }

    [Theory]
    [InlineData("<!DOCTYPE tags [<!ENTITY x SYSTEM 'file:///secret'>]><tags><tag name='&x;'/></tags>")]
    [InlineData("<html><body>login</body></html>")]
    [InlineData("{invalid json")]
    public async Task Malformed_or_unsafe_payloads_are_rejected(string payload)
    {
        using var handler = new Handler(payload);
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<System.IO.InvalidDataException>(() => new BooruTagClient(http).SuggestAsync(Dapi, "l", Token));
    }

    [Fact]
    public async Task Oversized_payload_is_rejected()
    {
        using var handler = new Handler(new string(' ', 512 * 1024 + 1));
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<System.IO.InvalidDataException>(() => new BooruTagClient(http).SuggestAsync(Dapi, "l", Token));
    }

    [Fact]
    public async Task Cancelled_or_empty_input_never_starts_http()
    {
        using var handler = new Handler("[]");
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        (await client.SuggestAsync(Dapi, "", Token)).ShouldBeEmpty();
        (await client.SuggestAsync(Dapi, "round glasses", Token)).ShouldBeEmpty();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => client.SuggestAsync(Dapi, "l", cancel.Token));
        handler.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Cache_exposes_partial_matches_without_claiming_complete_coverage()
    {
        using var handler = new Handler("""[{"name":"landscape","count":20},{"name":"long_hair","count":30}]""");
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        client.TryGetCached(Dapi, "l", out var missing).ShouldBeFalse();
        missing.ShouldBeEmpty();
        await client.SuggestAsync(Dapi, "l", Token);
        client.TryGetCached(Dapi, " L ", out var complete).ShouldBeTrue();
        complete.Count.ShouldBe(2);
        client.TryGetCached(Dapi, "land", out var partial).ShouldBeFalse();
        partial.Single().ShouldBe(new TagSuggestion("landscape", 20));
        client.TryGetCached(Dapi, "lantern", out var empty).ShouldBeFalse();
        empty.ShouldBeEmpty();
        client.TryGetCached(Dapi with { UserId = "55", ApiKey = "different" }, "land", out var privateTags).ShouldBeFalse();
        privateTags.ShouldBeEmpty();
        client.TryGetCached(Dapi with { BaseUri = new Uri("https://other.invalid/") }, "land", out var otherTags).ShouldBeFalse();
        otherTags.ShouldBeEmpty();
        handler.Content = """[{"name":"landscape","count":20},{"name":"landing","count":5}]""";
        (await client.SuggestAsync(Dapi, "land", Token)).Count.ShouldBe(2);
        client.TryGetCached(Dapi, "land", out _).ShouldBeTrue();
        handler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Complete_cache_does_not_wait_for_busy_network_slots()
    {
        using var handler = new Handler("""[{"name":"landscape","count":20}]""");
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        await client.SuggestAsync(Dapi, "land", Token);
        handler.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = client.SuggestAsync(Dapi, "a", Token);
        var second = client.SuggestAsync(Dapi, "b", Token);
        try
        {
            handler.Calls.ShouldBe(3);
            var cached = client.SuggestAsync(Dapi, "land", Token);
            cached.IsCompletedSuccessfully.ShouldBeTrue();
            (await cached).Single().Count.ShouldBe(20);
            client.TryGetCached(Dapi, "land", out _).ShouldBeTrue();
        }
        finally { handler.Gate.TrySetResult(); }
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task Nozomi_shares_download_across_cancelled_keystrokes_and_caches_complete_letter()
    {
        using var handler = new Handler("""{"landscape":16380,"lantern":900,"long_hair":2000000}""")
        { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = client.SuggestAsync(BooruSite.Nozomi, "l", cancelled.Token);
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => first);
        var second = client.SuggestAsync(BooruSite.Nozomi, "land", Token);
        var third = client.SuggestAsync(BooruSite.Nozomi, "lan", Token);
        handler.Calls.ShouldBe(1);
        handler.Gate.TrySetResult();
        (await second).Single().Name.ShouldBe("landscape");
        (await third).Count.ShouldBe(2);
        client.TryGetCached(BooruSite.Nozomi, "lo", out var cached).ShouldBeTrue();
        cached.Single().Name.ShouldBe("long_hair");
        client.TryGetCached(BooruSite.Nozomi, "lzz", out var empty).ShouldBeTrue();
        empty.ShouldBeEmpty();
        client.TryGetCached(BooruSite.Nozomi, "r", out _).ShouldBeFalse();
        handler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Failed_shared_nozomi_download_can_be_retried_immediately()
    {
        using var handler = new Handler("{}", HttpStatusCode.ServiceUnavailable)
        { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        var first = client.SuggestAsync(BooruSite.Nozomi, "l", Token);
        var second = client.SuggestAsync(BooruSite.Nozomi, "land", Token);
        handler.Gate.TrySetResult();
        await Should.ThrowAsync<HttpRequestException>(() => first);
        await Should.ThrowAsync<HttpRequestException>(() => second);
        client.TryGetCached(BooruSite.Nozomi, "l", out _).ShouldBeFalse();
        handler.Status = HttpStatusCode.OK;
        handler.Content = """{"landscape":16380}""";
        (await client.SuggestAsync(BooruSite.Nozomi, "land", Token)).Single().Count.ShouldBe(16380);
        handler.Calls.ShouldBe(2);
    }

    private sealed class Handler(string content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string Content { get; set; } = content;
        public HttpStatusCode Status { get; set; } = status;
        public int Calls { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Authorization { get; private set; }
        public TaskCompletionSource? Gate { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Uri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            if (Gate is not null)
                await Gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(Status) { Content = new StringContent(Content) };
        }
    }
}
