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
        results[0].ShouldBe(new TagSuggestion("landscape", null) { Spellings = "景観" });
        results.ShouldContain(new TagSuggestion("landmark", null));
        results.ShouldAllBe(tag => tag.Count == null && tag.Name != "Landscape" && tag.Name != "other");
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

        handler.Uris[0].AbsoluteUri.ShouldBe("https://safebooru.org/autocomplete.php?q=land");
        suggestions.ShouldBe(new[] { new TagSuggestion("landscape", 10039), new TagSuggestion("landing", 293) });
        var calls = handler.Calls;
        await client.SuggestAsync(BooruSite.Safebooru, "LAND", Token);
        handler.Calls.ShouldBe(calls);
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
        client.TryGetCached(BooruSite.Nozomi, "lz", out var empty).ShouldBeTrue();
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

    // The site only answers to the beginning of a tag, like the real Safebooru.
    private static string PrefixOnly(Uri uri)
    {
        var typed = Uri.UnescapeDataString(uri.Query.Split("q=")[1]);
        return "[" + string.Join(',', new[] { ("hat", 1000000), ("hatsune_miku", 115000), ("hat_ribbon", 65000), ("miku_day", 1400), ("landscape", 10000) }
            .Where(tag => tag.Item1.StartsWith(typed, StringComparison.Ordinal))
            .Select(tag => $$"""{"label":"{{tag.Item1}} ({{tag.Item2}})","value":"{{tag.Item1}}"}""")) + "]";
    }

    [Theory]
    [InlineData("hatsune_mku")]
    [InlineData("hatusne_miku")]
    [InlineData("htasune_miku")]
    [InlineData("miku_hatsune")]
    [InlineData("miku")]
    public async Task Misspelled_reordered_or_partial_text_finds_the_most_used_tag(string typed)
    {
        using var handler = new Handler("") { Respond = PrefixOnly };
        using var http = new HttpClient(handler);
        var suggestions = await new BooruTagClient(http).SuggestAsync(BooruSite.Safebooru, typed, Token);
        suggestions[0].ShouldBe(new TagSuggestion("hatsune_miku", 115000));
    }

    [Theory]
    [InlineData("hatsune miku", "hatsune_miku")]
    [InlineData("hatsune_mku landscape", null)]
    [InlineData("hatsune_miku", null)]
    [InlineData("-hatsune_mku", null)]
    [InlineData("zzqqxxyyww", null)]
    public async Task Searches_without_results_are_corrected_only_with_tags_of_the_site(string query, string? expected)
    {
        using var handler = new Handler("") { Respond = PrefixOnly };
        using var http = new HttpClient(handler);
        (await new BooruTagClient(http).CorrectQueryAsync(BooruSite.Safebooru, query, Token)).ShouldBe(expected);
    }

    [Fact]
    public async Task Hitomi_suggestions_keep_the_namespace_needed_by_the_search()
    {
        using var handler = new Handler("""[["miku hatsune",1862,"character"],["fate grand order",32741,"series"]]""");
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        (await client.SuggestAsync(BooruSite.Hitomi, "miku", Token)).ShouldBe([new TagSuggestion("character:miku_hatsune", 1862)]);
        handler.Uris[0].AbsoluteUri.ShouldBe("https://tagindex.hitomi.la/global/m/i/k/u.json");
        (await client.SuggestAsync(BooruSite.Hitomi, "series:fate", Token)).Single().Name.ShouldBe("series:fate_grand_order");
    }

    [Theory]
    // Longer tags with more visits come after the ones with about the same letters.
    [InlineData("mika", "ミカ,みかつる,見返り美人")]
    [InlineData("mikq", "ミカ,みかつる")]
    // Nothing on Pixiv: the character's own name, never a tag that only shares a few letters.
    [InlineData("r_mika", "rainbow_mika")]
    public async Task Pixiv_shows_the_tags_with_similar_letters_and_length_first(string typed, string expected)
    {
        using var handler = new Handler(typed == "r_mika" ? "{\"candidates\":[]}" : """
            {"candidates":[{"tag_name":"見返り美人","access_count":"900","tag_translation":"mikaeribijinn"},
            {"tag_name":"みかつる","access_count":"90","tag_translation":"mikatsuru"},
            {"tag_name":"ミカ","access_count":"9","tag_translation":"mika"}]}
            """);
        using var http = new HttpClient(handler);
        var found = (await new BooruTagClient(http).SuggestAsync(BooruSite.Pixiv, typed, Token)).Select(tag => tag.Name).ToArray();
        var names = expected.Split(',');
        found.Where(names.Contains).ShouldBe(names);
        found.ShouldNotContain("furude_rika");
        if (names.Length == 1) found[0].ShouldBe(names[0]);
    }

    [Fact]
    public async Task Pixiv_finds_japanese_tags_by_their_translation()
    {
        using var handler = new Handler("""{"candidates":[{"tag_name":"初音ミク","access_count":"243","tag_translation":"hatsune miku"}]}""");
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        (await client.SuggestAsync(BooruSite.Pixiv, "hatsune", Token)).Single()
            .ShouldBe(new TagSuggestion("hatsune_miku", null) { Spellings = "初音ミク" });
        (await client.SuggestAsync(BooruSite.Pixiv, "big_ass", Token))[0].Name.ShouldBe("huge_ass");
        (await client.SuggestAsync(BooruSite.Pixiv, "milf", Token))[0].Detail.ShouldBe("milf · 熟女");
    }

    [Theory]
    [InlineData("big_ass")]
    [InlineData("big-ass")]
    [InlineData("bigass")]
    [InlineData("BIG_ASS")]
    public async Task Nozomi_joins_the_spellings_of_a_tag_and_puts_its_famous_name_first(string typed)
    {
        using var handler = new Handler("""{"big_ass":818,"bigass":1259,"big-ass":37,"bigassgod":13,"assassination":9000}""");
        handler.NozomiPosts["huge_ass"] = 186144;
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        var tags = await client.SuggestAsync(BooruSite.Nozomi, typed, Token);
        // Another tag that merely begins with the joined words only matches when it was typed that way.
        tags.Select(tag => tag.Name).ShouldBe(typed == "bigass" ? ["huge_ass", "bigass", "bigassgod"] : ["huge_ass", "bigass"]);
        tags[0].ShouldBe(new TagSuggestion("huge_ass", 186144) { Alias = "big_ass" });
        tags[1].ShouldBe(new TagSuggestion("bigass", 2114) { Spellings = "big_ass big-ass" });
        client.TryGetCached(BooruSite.Nozomi, typed, out var cached).ShouldBeTrue();
        cached.ShouldBe(tags);
    }

    [Theory]
    [InlineData("big_ass", "bigass|big_ass|big-ass")]
    [InlineData("big ass -solo", "bigass|big_ass|big-ass -solo")]
    [InlineData("-bigass", "-bigass|big_ass|big-ass")]
    [InlineData("SOLO", "SOLO")]
    [InlineData("solo big_unknown", "solo big_unknown")]
    [InlineData("rating:safe", "rating:safe")]
    public async Task Search_reads_every_spelling_of_the_same_tag(string typed, string sent)
    {
        using var handler = new Handler("") { Respond = uri => uri.AbsolutePath == "/search-b.json"
            ? """{"big_ass":818,"bigass":1259,"big-ass":37}""" : """{"solo":5,"ass":7}""" };
        using var http = new HttpClient(handler);
        (await new BooruTagClient(http).ExpandQueryAsync(BooruSite.Nozomi, typed, Token)).ShouldBe(sent);
    }

    [Fact]
    public async Task Search_keeps_the_typed_text_when_the_tag_list_fails()
    {
        using var handler = new Handler("", HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler);
        (await new BooruTagClient(http).ExpandQueryAsync(BooruSite.Safebooru, "big ass", Token)).ShouldBe("big ass");
    }

    [Fact]
    public async Task Other_boorus_use_their_own_syntax_for_the_spellings()
    {
        using var handler = new Handler("""[{"label":"big_ass (80)","value":"big_ass"},{"label":"bigass (4)","value":"bigass"}]""");
        using var http = new HttpClient(handler);
        var client = new BooruTagClient(http);
        (await client.ExpandQueryAsync(BooruSite.Xbooru, "big_ass 1girl", Token)).ShouldBe("( big_ass ~ bigass ) 1girl");
        (await client.ExpandQueryAsync(BooruSite.Gelbooru, "big_ass", Token)).ShouldBe("{big_ass ~ bigass}");
        (await client.ExpandQueryAsync(BooruSite.Xbooru, "-big_ass", Token)).ShouldBe("-big_ass -bigass");
        (await client.ExpandQueryAsync(BooruSite.Xbooru, "( a ~ b )", Token)).ShouldBe("( a ~ b )");
    }

    private sealed class Handler(string content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string Content { get; set; } = content;
        public HttpStatusCode Status { get; set; } = status;
        public int Calls { get; private set; }
        public Uri? Uri { get; private set; }
        public System.Collections.Concurrent.ConcurrentQueue<Uri> Requested { get; } = new();
        public Uri[] Uris => Requested.ToArray();
        public Func<Uri, string>? Respond { get; set; }
        public string? Authorization { get; private set; }
        public TaskCompletionSource? Gate { get; set; }
        /// <summary>Tags whose index exists on Nozomi, with their number of posts. These checks are not counted as calls.</summary>
        public System.Collections.Generic.Dictionary<string, int> NozomiPosts { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
                return NozomiPosts.TryGetValue(System.IO.Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath), out var posts)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[posts * 4]) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            Calls++;
            Uri = request.RequestUri;
            Requested.Enqueue(request.RequestUri!);
            Authorization = request.Headers.Authorization?.ToString();
            if (Gate is not null)
                await Gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(Status) { Content = new StringContent(Respond?.Invoke(request.RequestUri!) ?? Content) };
        }
    }
}
