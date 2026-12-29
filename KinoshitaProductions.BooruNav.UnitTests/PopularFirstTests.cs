using System.Buffers.Binary;
using System.Net;
using System.Text;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class PopularFirstTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Each_site_gets_its_own_order_and_a_typed_order_wins()
    {
        PopularOrder.Apply(BooruSite.Safebooru, "landscape").ShouldBe("landscape sort:score");
        PopularOrder.Apply(BooruSite.Danbooru, "").ShouldBe("order:score");
        PopularOrder.Apply(BooruSite.Yandere, "landscape").ShouldBe("landscape order:score");
        PopularOrder.Apply(BooruSite.Pixiv, "風景").ShouldBe("風景 order:popular");
        PopularOrder.Apply(BooruSite.Gelbooru, "landscape sort:id:asc").ShouldBe("landscape sort:id:asc");
    }

    [Fact]
    public async Task The_gallery_searches_again_when_the_order_changes()
    {
        using var handler = new Handler(_ => Json("""[{"id":1,"file_url":"/1.jpg"}]"""));
        using var http = new HttpClient(handler);
        using var nozomi = new NozomiClient();
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http)) { Query = "landscape" };
        await model.SearchAsync();
        await model.SetPopularFirstAsync(true);
        await model.SetPopularFirstAsync(true);
        await model.SetPopularFirstAsync(false);
        handler.Paths.Select(path => path.Contains("landscape sort:score", StringComparison.Ordinal)).ShouldBe([false, true, false]);
        model.Query.ShouldBe("landscape");
    }

    [Fact]
    public async Task Danbooru_orders_the_last_month_when_the_whole_tag_is_too_large()
    {
        using var handler = new Handler(path => path.Contains("age:<1month", StringComparison.Ordinal)
            ? Json("""[{"id":7,"file_url":"https://cdn.donmai.us/7.jpg"}]""")
            : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"error":"ActiveRecord::QueryCanceled"}""") });
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        (await client.SearchAsync(BooruSite.Danbooru, "1girl order:score", 0, 30, Token)).Posts.Single().Id.ShouldBe(7u);
        await client.SearchAsync(BooruSite.Danbooru, "1girl order:score", 1, 30, Token);
        // The second page goes straight to the search that works.
        handler.Paths.Count.ShouldBe(3);
        await Should.ThrowAsync<Exception>(() => client.SearchAsync(BooruSite.Danbooru, "1girl", 0, 30, Token));
    }

    [Fact]
    public async Task Pixiv_shows_popular_works_and_lowers_the_mark_for_small_subjects()
    {
        using var handler = new Handler(path => path.Contains("rpc/cps", StringComparison.Ordinal) ? Json("""{"candidates":[]}""")
            : Json("""{"error":false,"body":{"illustManga":{"total":TOTAL,"lastPage":3,"data":[{"id":"9","url":"https://i.pximg.net/9.jpg","xRestrict":0}]}}}"""
                .Replace("TOTAL", path.Contains("大きい", StringComparison.Ordinal) || !path.Contains("000users入り", StringComparison.Ordinal) ? "90" : "0")));
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        await client.SearchAsync(BooruSite.Pixiv, "大きい order:popular", 0, 30, Token);
        handler.Searches.ShouldAllBe(path => path.Contains("大きい 000users入り", StringComparison.Ordinal));
        handler.Paths.Clear();
        await client.SearchAsync(BooruSite.Pixiv, "小さい order:popular", 0, 30, Token);
        await client.SearchAsync(BooruSite.Pixiv, "小さい order:popular", 1, 30, Token);
        handler.Searches.Select(path => path.Contains("小さい users入り", StringComparison.Ordinal)).ShouldBe([false, true, true]);
    }

    [Fact]
    public async Task Nozomi_reads_the_popular_index_and_keeps_its_order()
    {
        using var handler = new Handler(path => path.EndsWith("milf-Popular.nozomi", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Index(5, 9, 2)) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);
        await client.SearchAsync("milf order:popular", 0, 10, Token);
        handler.Paths[0].ShouldBe("/nozomi/popular/milf-Popular.nozomi");
        handler.Paths.Count(path => path.EndsWith(".json", StringComparison.Ordinal)).ShouldBe(3);
        await client.SearchAsync("order:popular", 0, 10, Token);
        handler.Paths[^1].ShouldBe("/index-Popular.nozomi");
    }

    [Fact]
    public async Task Hitomi_orders_the_matches_by_the_popular_index()
    {
        using var handler = new Handler(path => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(path.Contains("popular", StringComparison.Ordinal) ? Index(3, 8, 1, 5) : Index(8, 5, 1))
        });
        using var http = new HttpClient(handler);
        try { await new RemoteBooruClient(http).SearchAsync(BooruSite.Hitomi, "tag:scenery tag:sketch order:popular", 0, 30, Token); }
        catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException) { /* The fixture has no albums. */ }
        handler.Paths.Take(3).Order().ShouldBe(["/popular/year-all.nozomi", "/tag/scenery-all.nozomi", "/tag/sketch-all.nozomi"]);
        handler.Paths.Skip(3).ShouldAllBe(path => !path.Contains("/3.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Related_tags_put_the_specific_ones_first_and_leave_out_marks()
    {
        using var handler = new Handler(path => path.Contains("related_tag", StringComparison.Ordinal)
            ? Json("""
                {"related_tags":[
                    {"tag":{"name":"1girl","category":0},"cosine_similarity":0.1,"frequency":1.0},
                    {"tag":{"name":"highres","category":5},"cosine_similarity":0.5,"frequency":0.9},
                    {"tag":{"name":"ganyu","category":4},"cosine_similarity":1.0,"frequency":1.0},
                    {"tag":{"name":"goat_horns","category":0},"cosine_similarity":0.4,"frequency":0.5}]}
                """)
            : Json("""
                {"error":false,"body":{"relatedTags":["原神1000users入り","刻晴","Blue Archive"],"tagTranslation":{"刻晴":{"en":"Keqing"}}}}
                """));
        using var http = new HttpClient(handler);
        var tags = new BooruTagClient(http);
        (await tags.RelatedAsync(BooruSite.Gelbooru, "ganyu", Token)).Select(tag => tag.Name).ShouldBe(["goat_horns", "1girl"]);
        var pixiv = (await tags.RelatedAsync(BooruSite.Pixiv, "甘雨", Token)).Single();
        (pixiv.Name, pixiv.Translation).ShouldBe(("刻晴", "Keqing"));
        (await tags.RelatedAsync(BooruSite.Hitomi, "female:glasses", Token)).ShouldBeEmpty();
        handler.Paths.Count.ShouldBe(2);
    }

    private static byte[] Index(params uint[] ids)
    {
        var bytes = new byte[ids.Length * 4];
        for (var index = 0; index < ids.Length; index++)
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(index * 4), ids[index]);
        return bytes;
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public IEnumerable<string> Searches => Paths.Where(path => path.Contains("ajax/search", StringComparison.Ordinal));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            lock (Paths) Paths.Add(path);
            return Task.FromResult(respond(path));
        }
    }
}
