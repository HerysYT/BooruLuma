using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Resources;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class MultiSearchTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "BooruLuma-Multi-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("cham22, chamchami", new[] { "cham22", "chamchami" }, false)]
    [InlineData("cham22 | chamchami", new[] { "cham22", "chamchami" }, false)]
    [InlineData("cham22 blue_eyes, chamchami", new[] { "cham22 blue_eyes", "chamchami" }, false)]
    [InlineData("milf|Milf", new[] { "milf|Milf" }, false)]
    [InlineData("milf| Milf", new[] { "milf| Milf" }, false)]
    [InlineData("milf |Milf", new[] { "milf |Milf" }, false)]
    [InlineData("milf|Milf, cham22", new[] { "milf|Milf", "cham22" }, false)]
    [InlineData(", , cham22, , CHAM22 , chamchami | ", new[] { "cham22", "chamchami" }, false)]
    [InlineData("cham22  blue_eyes, cham22 blue_eyes", new[] { "cham22  blue_eyes" }, false)]
    [InlineData("a, a, b, c, d, e, f, g, h", new[] { "a", "b", "c", "d", "e", "f" }, false)]
    [InlineData("cham22 order:popular, chamchami", new[] { "cham22", "chamchami" }, true)]
    [InlineData("cham22, order:popular", new[] { "cham22" }, true)]
    [InlineData("order:popular", new[] { "" }, true)]
    [InlineData("a, b, c, d, e, f, order:popular", new[] { "a", "b", "c", "d", "e", "f" }, true)]
    [InlineData("", new[] { "" }, false)]
    [InlineData(" , | ", new[] { "" }, false)]
    public void MultiQuery_parses_separators_deduplicates_caps_and_propagates_popular(
        string raw, string[] expectedParts, bool expectedPopular)
    {
        var parsed = MultiQuery.Parse(raw);
        parsed.Parts.ShouldBe(expectedParts);
        parsed.Popular.ShouldBe(expectedPopular);
    }

    [Fact]
    public void MultiQuery_HasContent_rejects_separator_only_queries()
    {
        MultiQuery.HasContent("").ShouldBeFalse();
        MultiQuery.HasContent(", , | ").ShouldBeFalse();
        MultiQuery.HasContent(", cham22").ShouldBeTrue();
        MultiQuery.HasContent("milf|Milf").ShouldBeTrue();
    }

    [Fact]
    public async Task MultiSearch_merges_newest_first_deduplicates_by_site_and_id_and_skips_exhausted_parts()
    {
        var queried = new ConcurrentQueue<(string Part, int Offset)>();
        var search = new MultiSearch(["cham22", "chamchami"], popular: false, (part, offset, _, _) =>
        {
            queried.Enqueue((part, offset));
            return Task.FromResult(part switch
            {
                "cham22" when offset == 0 => new NozomiPage(
                    [Post(30), Post(10)], NextOffset: 1, HasMore: false, TotalCount: 2),
                "chamchami" when offset == 0 => new NozomiPage(
                    [Post(20), Post(10), Post(10, "https://other.example/")], NextOffset: 1, HasMore: true, TotalCount: 5),
                "chamchami" when offset == 1 => new NozomiPage(
                    [Post(5)], NextOffset: 2, HasMore: false, TotalCount: 5),
                _ => throw new InvalidOperationException($"Unexpected call for {part} at {offset}")
            });
        });

        var page0 = await search.ReadPageAsync(0, 30, Token);
        page0.Posts.Select(post => (post.SiteId, post.Id)).ShouldBe([
            (BooruSite.Safebooru.Id, 30u),
            (BooruSite.Safebooru.Id, 20u),
            (BooruSite.Safebooru.Id, 10u),
            ("https://other.example/", 10u)
        ]);
        page0.HasMore.ShouldBeTrue();
        page0.NextOffset.ShouldBe(1);
        page0.TotalCount.ShouldBe(7);

        var page1 = await search.ReadPageAsync(1, 30, Token);
        page1.Posts.Select(post => post.Id).ShouldBe([5u]);
        page1.HasMore.ShouldBeFalse();
        page1.TotalCount.ShouldBe(7);
        // cham22 finished on page 0, so page 1 must not query it again.
        queried.ToArray().ShouldBe([("cham22", 0), ("chamchami", 0), ("chamchami", 1)]);
    }

    [Fact]
    public async Task MultiSearch_queries_earlier_pages_even_after_a_part_was_empty_at_a_later_offset()
    {
        var queried = new ConcurrentQueue<(string Part, int Offset)>();
        var search = new MultiSearch(["cham22", "chamchami"], popular: false, (part, offset, _, _) =>
        {
            queried.Enqueue((part, offset));
            return Task.FromResult(part switch
            {
                "cham22" when offset >= 5 => new NozomiPage([], offset + 1, false, null),
                "cham22" => new NozomiPage([Post(40)], offset + 1, true, null),
                _ => new NozomiPage([Post(35)], offset + 1, true, 100)
            });
        });

        var restored = await search.ReadPageAsync(5, 30, Token);
        restored.Posts.Select(post => post.Id).ShouldBe([35u]);
        // Only chamchami reported a total, so combined total must remain null.
        restored.TotalCount.ShouldBeNull();

        // Next page skips cham22.
        await search.ReadPageAsync(6, 30, Token);
        queried.Where(item => item.Offset == 6).Select(item => item.Part).ShouldBe(["chamchami"]);

        // Previous page (< 5) still queries cham22.
        var previous = await search.ReadPageAsync(4, 30, Token);
        previous.Posts.Select(post => post.Id).ShouldBe([40u, 35u]);
        queried.Where(item => item.Offset == 4).Select(item => item.Part).Order().ShouldBe(["cham22", "chamchami"]);
    }

    [Fact]
    public async Task MultiSearch_interleaves_parts_in_popular_order_and_deduplicates()
    {
        var search = new MultiSearch(["cham22", "chamchami", "third"], popular: true, (part, offset, _, _) =>
            Task.FromResult(part switch
            {
                "cham22" => new NozomiPage([Post(10), Post(50)], offset + 1, false, 2),
                "chamchami" => new NozomiPage([Post(90), Post(10), Post(5)], offset + 1, false, 3),
                _ => new NozomiPage([Post(70)], offset + 1, false, 1)
            }));

        var page = await search.ReadPageAsync(0, 30, Token);
        page.Posts.Select(post => post.Id).ShouldBe([10u, 90u, 70u, 50u, 5u]);
        page.TotalCount.ShouldBe(6);
    }

    [Fact]
    public async Task MultiSearch_shows_available_results_on_partial_failure_and_throws_when_all_active_parts_fail()
    {
        var failCham22 = false;
        var failChamchami = true;
        var search = new MultiSearch(["cham22", "chamchami"], popular: false, (part, offset, _, _) =>
        {
            if (part == "cham22" && failCham22)
                throw new HttpRequestException("part 1 down", null, HttpStatusCode.BadGateway);
            if (part == "chamchami" && failChamchami)
                throw new InvalidDataException("part 2 failed");
            return Task.FromResult(part == "cham22"
                ? new NozomiPage([Post(42)], offset + 1, HasMore: false, TotalCount: 1)
                : new NozomiPage([Post(99)], offset + 1, HasMore: true, TotalCount: 10));
        });

        // Partial failure on page 0: cham22 succeeds, chamchami fails -> keep cham22 and clear total.
        var partial = await search.ReadPageAsync(0, 30, Token);
        partial.Posts.Select(post => post.Id).ShouldBe([42u]);
        partial.TotalCount.ShouldBeNull();

        // On page 1, cham22 is already exhausted, so chamchami is the only active part and its failure must throw.
        await Should.ThrowAsync<InvalidDataException>(() => search.ReadPageAsync(1, 30, Token));

        // When all active parts fail at offset 0 -> throws.
        failCham22 = true;
        search.ResetExhausted();
        await Should.ThrowAsync<HttpRequestException>(() => search.ReadPageAsync(0, 30, Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultiSearch_propagates_rate_limit_and_authentication_errors_and_aborts_siblings(bool isRateLimit)
    {
        var aEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = false;
        var search = new MultiSearch(["a", "b", "c"], popular: false, async (part, offset, _, token) =>
        {
            if (part == "a")
            {
                aEntered.TrySetResult();
                var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() => aborted.TrySetResult());
                await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
                return new NozomiPage([Post(1)], offset + 1, false, 1);
            }
            if (part == "b")
            {
                await aEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
                throw isRateLimit
                    ? new DownloadHttpException("429", HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(10))
                    : new BooruAuthenticationException();
            }
            thirdStarted = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new NozomiPage([], offset + 1, false, 0);
        });

        if (isRateLimit)
        {
            var error = await Should.ThrowAsync<DownloadHttpException>(() => search.ReadPageAsync(0, 30, Token));
            error.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        }
        else
            await Should.ThrowAsync<BooruAuthenticationException>(() => search.ReadPageAsync(0, 30, Token));

        thirdStarted.ShouldBeFalse();
    }

    [Fact]
    public async Task MultiSearch_limits_concurrency_to_two_in_flight_requests()
    {
        var inFlight = 0;
        var maxInFlight = 0;
        var twoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = new MultiSearch(["a", "b", "c", "d", "e", "f"], popular: false, async (part, offset, _, token) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            while (true)
            {
                var seen = Volatile.Read(ref maxInFlight);
                if (current <= seen || Interlocked.CompareExchange(ref maxInFlight, current, seen) == seen)
                    break;
            }
            if (current == 2)
                twoEntered.TrySetResult();
            await release.Task.WaitAsync(token);
            Interlocked.Decrement(ref inFlight);
            return new NozomiPage([Post((uint)(part[0] - 'a' + 1))], offset + 1, false, 1);
        });

        var pending = search.ReadPageAsync(0, 30, Token);
        await twoEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await Task.Delay(30, Token);
        Volatile.Read(ref maxInFlight).ShouldBe(2);
        release.TrySetResult();
        var page = await pending;
        page.Posts.Count.ShouldBe(6);
        Volatile.Read(ref maxInFlight).ShouldBe(2);
    }

    [Fact]
    public async Task MainViewModel_combines_multiple_names_for_search_scroll_previous_page_popular_and_bulk()
    {
        var requests = new ConcurrentQueue<(string Tags, int Page)>();
        using var handler = new DelegateHandler((request, _) =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            var tags = QueryParam(query, "tags");
            var pid = int.Parse(QueryParam(query, "pid"), CultureInfo.InvariantCulture);
            requests.Enqueue((tags, pid));

            // Popular search check.
            if (tags.Contains("sort:score", StringComparison.Ordinal))
            {
                var json = tags.StartsWith("cham22", StringComparison.Ordinal)
                    ? """[{"id":10,"file_url":"/10.jpg"},{"id":30,"file_url":"/30.jpg"}]"""
                    : """[{"id":90,"file_url":"/90.jpg"},{"id":10,"file_url":"/10.jpg"}]""";
                return Task.FromResult(JsonResponse(json));
            }

            if (tags == "cham22" && pid == 0)
                return Task.FromResult(JsonResponse("""[{"id":50,"file_url":"/50.jpg"},{"id":20,"file_url":"/20.jpg"}]"""));
            if (tags == "chamchami" && pid == 0)
                return Task.FromResult(JsonResponse(MakeSafebooruPage(startId: 40, count: 30)));
            if (tags == "chamchami" && pid == 1)
                return Task.FromResult(JsonResponse("""[{"id":5,"file_url":"/5.jpg"}]"""));
            return Task.FromResult(JsonResponse(""));
        });
        using var http = new HttpClient(handler);
        using var nozomi = new NozomiClient();
        var sessionStore = new GallerySessionStore(Path.Combine(_directory, "session.json"));
        var model = new MainViewModel(nozomi, LocalizationService.Instance,
            remote: new RemoteBooruClient(http), gallerySession: sessionStore)
        {
            RetryTimeProvider = new InstantTimeProvider(),
            Query = "cham22, chamchami"
        };

        await model.SearchAsync();
        var firstIds = model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ToArray();
        firstIds.First().ShouldBe(50u);
        firstIds.ShouldContain(40u);
        firstIds.ShouldContain(20u);
        firstIds.Distinct().Count().ShouldBe(firstIds.Length);
        model.HasMore.ShouldBeTrue();

        // Infinite scroll: cham22 had only 2 posts (< 30) so it finished on page 0 and is not queried on page 1.
        await model.LoadNextAsync();
        model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldContain(5u);
        model.HasMore.ShouldBeFalse();
        requests.Where(item => item.Page == 1).Select(item => item.Tags).ShouldBe(["chamchami"]);

        // Popular order via order:popular in one part applies to all parts and interleaves.
        requests.Clear();
        model.Query = "cham22 order:popular, chamchami";
        await model.SearchAsync();
        model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldBe([10u, 90u, 30u]);
        requests.Select(item => item.Tags).Order().ShouldBe(["cham22 sort:score", "chamchami sort:score"]);

        // Previous page from restored offset 1 loads page 0 from both parts.
        requests.Clear();
        await sessionStore.SaveAsync(new GallerySession(BooruSite.Safebooru.Id, "cham22 | chamchami", PageOffset: 1, PostId: 5));
        var restored = new MainViewModel(nozomi, LocalizationService.Instance,
            remote: new RemoteBooruClient(http), gallerySession: sessionStore);
        await restored.InitializeBoorusAsync();
        restored.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldContain(50u);
        restored.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldContain(5u);
        requests.Where(item => item.Page == 0).Select(item => item.Tags).Order().ShouldBe(["cham22", "chamchami"]);
        await restored.FlushGallerySessionAsync();

        // Bulk download streams deduplicated items across all pages of all parts.
        requests.Clear();
        var bulkIds = new List<uint>();
        await foreach (var item in model.EnumerateBulkSearch(BooruSite.Safebooru, "cham22 | chamchami", Token))
            bulkIds.Add(item.Post.Id);
        bulkIds.Distinct().Count().ShouldBe(bulkIds.Count);
        bulkIds.ShouldContain(50u);
        bulkIds.ShouldContain(40u);
    }

    [Fact]
    public async Task Nozomi_multi_name_search_and_bulk_reuse_cached_indexes_across_pages()
    {
        var indexRequests = new ConcurrentBag<string>();
        var cham22Ids = Enumerable.Range(201, 70).Reverse().Select(id => (uint)id).ToArray();
        var chamchamiIds = Enumerable.Range(101, 70).Reverse().Select(id => (uint)id).ToArray();
        using var handler = new DelegateHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith(".json", StringComparison.Ordinal))
            {
                const string meta = """{"imageurls":[{"dataid":"abcdef","type":"png","width":320,"height":240}],"general":[{"tag":"art"}]}""";
                return Task.FromResult(JsonResponse(meta));
            }
            indexRequests.Add(path);
            uint[]? ids = path switch
            {
                "/nozomi/cham22.nozomi" => cham22Ids,
                "/nozomi/chamchami.nozomi" => chamchamiIds,
                _ => null
            };
            if (ids is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var bytes = new byte[ids.Length * 4];
            for (var index = 0; index < ids.Length; index++)
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(index * 4), ids[index]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        });
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);
        var model = new MainViewModel(client, LocalizationService.Instance) { Query = "cham22, chamchami" };

        await model.SearchAsync();
        model.HasMore.ShouldBeTrue();
        await model.LoadNextAsync();
        model.HasMore.ShouldBeFalse();
        var loaded = model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ToArray();
        loaded.Length.ShouldBe(140);
        loaded.Distinct().Count().ShouldBe(140);
        // Each .nozomi index should only be downloaded once despite alternating across pages.
        indexRequests.Count(path => path == "/nozomi/cham22.nozomi").ShouldBe(1);
        indexRequests.Count(path => path == "/nozomi/chamchami.nozomi").ShouldBe(1);

        var bulkIds = new List<uint>();
        await foreach (var item in model.EnumerateBulkSearch(BooruSite.Nozomi, "cham22 | chamchami", Token))
            bulkIds.Add(item.Post.Id);
        bulkIds.Count.ShouldBe(140);
        bulkIds.Distinct().Count().ShouldBe(140);
    }

    [Fact]
    public async Task Pixiv_user_works_cache_keeps_multiple_artists_without_refetching_profiles()
    {
        var profileCalls = new ConcurrentDictionary<string, int>();
        var user700Ids = Enumerable.Range(1000, 60).ToArray();
        var user701Ids = Enumerable.Range(2000, 60).ToArray();
        using var handler = new DelegateHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path is "/ajax/user/700/profile/all" or "/ajax/user/701/profile/all")
            {
                profileCalls.AddOrUpdate(path, 1, (_, count) => count + 1);
                var ids = path.Contains("/700/", StringComparison.Ordinal) ? user700Ids : user701Ids;
                var map = string.Join(',', ids.Select(id => $"\"{id}\":null"));
                return Task.FromResult(JsonResponse("""{"error":false,"body":{"illusts":{""" + map + """},"manga":[]}}"""));
            }
            if (path is "/ajax/user/700/profile/illusts" or "/ajax/user/701/profile/illusts")
            {
                var userId = path.Contains("/700/", StringComparison.Ordinal) ? "700" : "701";
                var requested = Uri.UnescapeDataString(request.RequestUri.Query).TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Where(part => part.StartsWith("ids[]=", StringComparison.Ordinal))
                    .Select(part => part["ids[]=".Length..]).ToArray();
                var works = string.Join(',', requested.Select(id =>
                    $$"""
                    "{{id}}":{"id":"{{id}}","url":"https://i.pximg.net/{{id}}.jpg","xRestrict":0,"userId":"{{userId}}","userName":"Artist{{userId}}","tags":[]}
                    """));
                return Task.FromResult(JsonResponse("""{"error":false,"body":{"works":{""" + works + "}}}"));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);

        var a0 = await client.SearchAsync(BooruSite.Pixiv, "user:700", 0, 30, Token);
        var b0 = await client.SearchAsync(BooruSite.Pixiv, "user:701", 0, 30, Token);
        var a1 = await client.SearchAsync(BooruSite.Pixiv, "user:700", 1, 30, Token);
        var b1 = await client.SearchAsync(BooruSite.Pixiv, "user:701", 1, 30, Token);

        a0.Posts.Count.ShouldBe(48);
        a1.Posts.Count.ShouldBe(12);
        b0.Posts.Count.ShouldBe(48);
        b1.Posts.Count.ShouldBe(12);
        profileCalls["/ajax/user/700/profile/all"].ShouldBe(1);
        profileCalls["/ajax/user/701/profile/all"].ShouldBe(1);

        // Session isolation: signed-in page 1 must not reuse guest cache.
        var signedIn = BooruSite.Pixiv with { PixivSessionToken = "42_synthetic-session" };
        await client.SearchAsync(signedIn, "user:700", 1, 30, Token);
        profileCalls["/ajax/user/700/profile/all"].ShouldBe(2);
    }

    [Fact]
    public async Task BooruTagClient_expands_corrects_and_finds_similar_tags_per_part()
    {
        using var nozomiHandler = new DelegateHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Head)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var json = request.RequestUri!.AbsolutePath == "/search-b.json"
                ? """{"big_ass":818,"bigass":1259,"big-ass":37}"""
                : """{"solo":5,"milf":10,"Milf":2}""";
            return Task.FromResult(JsonResponse(json));
        });
        using var nozomiHttp = new HttpClient(nozomiHandler);
        var nozomiTags = new BooruTagClient(nozomiHttp);
        (await nozomiTags.ExpandQueryAsync(BooruSite.Nozomi, "big_ass, solo", Token)).ShouldBe("bigass|big_ass|big-ass, solo");
        (await nozomiTags.ExpandQueryAsync(BooruSite.Nozomi, "big_ass | big ass", Token)).ShouldBe("bigass|big_ass|big-ass | bigass|big_ass|big-ass");
        (await nozomiTags.ExpandQueryAsync(BooruSite.Nozomi, "milf|Milf", Token)).ShouldBe("milf|Milf");

        using var safebooruHandler = new DelegateHandler((request, _) =>
        {
            var typed = Uri.UnescapeDataString(request.RequestUri!.Query.Split("q=")[1]);
            var all = new[] { ("hatsune_miku", 115000), ("landscape", 10000), ("landing", 500) };
            var json = "[" + string.Join(',', all.Where(tag => tag.Item1.StartsWith(typed, StringComparison.Ordinal))
                .Select(tag => $$"""{"label":"{{tag.Item1}} ({{tag.Item2}})","value":"{{tag.Item1}}"}""")) + "]";
            return Task.FromResult(JsonResponse(json));
        });
        using var safebooruHttp = new HttpClient(safebooruHandler);
        var safebooruTags = new BooruTagClient(safebooruHttp);
        (await safebooruTags.CorrectQueryAsync(BooruSite.Safebooru, "hatsune miku, cham22", Token)).ShouldBe("hatsune_miku, cham22");
        (await safebooruTags.CorrectQueryAsync(BooruSite.Safebooru, "cham22 | hatsune miku", Token)).ShouldBe("cham22 | hatsune_miku");
        (await safebooruTags.CorrectQueryAsync(BooruSite.Safebooru, "cham22, chamchami", Token)).ShouldBeNull();
        var similar = await safebooruTags.SimilarAsync(BooruSite.Safebooru, "hatsune, land", Token);
        similar.ShouldContain("hatsune_miku");
        similar.ShouldContain("landscape");
    }

    [Theory]
    [InlineData("cham22, cham", 12, "cham", "chamchami", "cham22, chamchami ", 18)]
    [InlineData("cham22,cham", 11, "cham", "chamchami", "cham22,chamchami ", 17)]
    [InlineData("cham, cham22", 4, "cham", "chamchami", "chamchami, cham22", 9)]
    [InlineData("cham22 | cham", 13, "cham", "chamchami", "cham22 | chamchami ", 19)]
    [InlineData("cham | cham22", 4, "cham", "chamchami", "chamchami | cham22", 10)]
    [InlineData("cham22 blue, chamchami", 11, "blue", "blue_eyes", "cham22 blue_eyes, chamchami", 16)]
    [InlineData("cham22, -cham", 13, "cham", "chamchami", "cham22, -chamchami ", 19)]
    public void Active_tag_and_completion_only_touch_the_part_under_the_caret(
        string text, int caret, string expectedPrefix, string suggestion, string expectedText, int expectedCaret)
    {
        var active = MainView.FindActiveTag(BooruSite.Safebooru, text, caret).ShouldNotBeNull();
        active.Prefix.ShouldBe(expectedPrefix);
        var (completed, nextCaret) = MainView.ApplyTagCompletion(text, active, suggestion);
        completed.ShouldBe(expectedText);
        nextCaret.ShouldBe(expectedCaret);
    }

    [Theory]
    [InlineData("cham22, ", 8)]
    [InlineData("cham22,", 7)]
    [InlineData("cham22 |", 8)]
    [InlineData("milf|Mi", 7)]
    public void Non_tag_positions_and_inline_nozomi_pipes_do_not_trigger_tag_suggestions(string text, int caret) =>
        MainView.FindActiveTag(BooruSite.Nozomi, text, caret).ShouldBeNull();

    [Fact]
    public async Task Saved_searches_and_history_preserve_full_multi_name_queries()
    {
        var storePath = Path.Combine(_directory, "search-library.json");
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, searchLibrary: new SearchLibraryStore(storePath));
        await model.SetSearchHistoryEnabledAsync(true);
        await model.ToggleSavedSearchAsync(BooruSite.Safebooru.Id, "cham22, chamchami");
        await model.RecordSearchAsync(BooruSite.Safebooru.Id, "cham22 | chamchami");

        var reloaded = new MainViewModel(client, LocalizationService.Instance, searchLibrary: new SearchLibraryStore(storePath));
        await reloaded.InitializeSearchLibraryAsync();
        reloaded.GetSavedSearches(BooruSite.Safebooru.Id).ShouldBe(["cham22, chamchami"]);
        reloaded.GetRecentSearches(BooruSite.Safebooru.Id).ShouldBe(["cham22 | chamchami"]);
    }

    [Fact]
    public void Search_help_and_placeholder_mention_multi_name_separators_in_all_languages()
    {
        var resources = new ResourceManager("KinoshitaProductions.BooruNav.Resources.Strings", typeof(LocalizationService).Assembly);
        foreach (var culture in LocalizationService.Instance.AvailableLanguages)
        {
            foreach (var key in new[] { "Gallery_SearchHint", "Gallery_SearchSyntax", "Bulk_QueryHint" })
            {
                var value = resources.GetString(key, culture).ShouldNotBeNull();
                value.ShouldContain(",");
                if (key != "Gallery_SearchHint")
                    value.ShouldContain("|");
            }
        }
    }

    private static NozomiPost Post(uint id, string? siteId = null)
    {
        var uri = new Uri($"https://fixture.invalid/{id}.jpg");
        return new NozomiPost(id, [new NozomiMedia(uri, uri, uri, false, 400, 400, "jpg") { HasOriginal = true }], ["art"])
        {
            SiteId = siteId ?? BooruSite.Safebooru.Id
        };
    }

    private static string MakeSafebooruPage(int startId, int count) =>
        "[" + string.Join(',', Enumerable.Range(0, count).Select(index =>
            $$"""{"id":{{startId - index}},"file_url":"/{{startId - index}}.jpg"}""")) + "]";

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string QueryParam(string query, string name) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(part => part.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..] ?? "";

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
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
}
