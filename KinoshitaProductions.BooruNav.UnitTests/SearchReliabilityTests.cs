using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class SearchReliabilityTests
{
    private const string OnePost = """[{"id":1,"file_url":"https://safebooru.org/a.png","rating":"general","tags":"hatsune_miku"}]""";

    [Fact]
    public async Task A_momentary_site_failure_is_retried_without_another_click()
    {
        using var site = new Site((_, call) => call == 1 ? new(HttpStatusCode.ServiceUnavailable) : Json(OnePost));
        var model = Model(site);
        model.Query = "hatsune_miku";
        await model.SearchAsync();
        model.LoadFailed.ShouldBeFalse();
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(1);
        site.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Words_of_one_tag_are_joined_but_a_similar_tag_is_only_shown()
    {
        using var site = new Site((uri, _) => Json(uri.AbsolutePath == "/autocomplete.php"
            ? uri.Query.Contains("zebra_lane") ? """[{"label":"zebra_lane (30)","value":"zebra_lane"}]"""
                : uri.Query.Contains("hatsune_miku") ? """[{"label":"hatsune_miku (115411)","value":"hatsune_miku"}]""" : "[]"
            : uri.Query.Contains("tags=zebra_lane") ? OnePost : "[]"));
        var model = Model(site);
        model.Query = "hatsune_mku";
        await model.SearchAsync();
        model.Query.ShouldBe("hatsune_mku");
        model.Rows.ShouldBeEmpty();
        model.Status.ShouldContain("hatsune_miku");
        model.Query = "zebra lane";
        await model.SearchAsync();
        model.Query.ShouldBe("zebra_lane");
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(1);
        model.ActionMessage.ShouldNotBeNull().ShouldContain("zebra lane");
        // The notice belongs to that search and must not follow the reader to the next one.
        model.Query = "hatsune_miku solo";
        await model.SearchAsync();
        model.ActionMessage.ShouldBeNull();
    }

    [Fact]
    public async Task An_empty_dapi_answer_means_no_results_instead_of_a_failure()
    {
        using var site = new Site((_, _) => Json(""));
        var model = Model(site);
        model.Query = "zzqqxxyyww";
        await model.SearchAsync();
        model.LoadFailed.ShouldBeFalse();
        model.HasMore.ShouldBeFalse();
        model.Status.ShouldBe(LocalizationService.Instance.Get("Gallery_Empty"));
        model.Query = "landscape";
        model.Status.ShouldBe(LocalizationService.Instance.Get("Gallery_Ready"));
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(int.MaxValue, true)]
    public async Task A_longer_outage_recovers_without_a_click_and_a_permanent_one_still_ends(int failures, bool fails)
    {
        using var site = new Site((_, call) => call <= failures ? new(HttpStatusCode.ServiceUnavailable) : Json(OnePost));
        var model = Model(site, TimeSpan.Zero);
        model.Query = "hatsune_miku";
        await model.SearchAsync();
        model.LoadFailed.ShouldBe(fails);
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(fails ? 0 : 1);
    }

    [Fact]
    public async Task Danbooru_tag_limit_is_explained_instead_of_asking_to_retry()
    {
        using var site = new Site((_, _) => new(HttpStatusCode.UnprocessableEntity));
        var model = Model(site);
        model.Query = "a b c";
        await model.ActivateBooruAsync(BooruSite.Danbooru);
        model.LoadFailed.ShouldBeFalse();
        model.Status.ShouldBe(LocalizationService.Instance.Get("Gallery_TooManyTags"));
        site.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task The_same_search_is_recognized_while_it_waits_for_the_first_posts()
    {
        var gate = new TaskCompletionSource();
        using var site = new Site((_, _) => Json(OnePost)) { Gate = gate.Task };
        var model = Model(site);
        model.Query = "hatsune_miku";
        var search = model.SearchAsync();
        model.IsAlreadySearching.ShouldBeTrue();
        model.Query = "landscape";
        model.IsAlreadySearching.ShouldBeFalse();
        gate.SetResult();
        await search;
        model.IsAlreadySearching.ShouldBeFalse();
    }

    [Fact]
    public async Task A_first_result_found_deep_in_the_site_does_not_end_the_search()
    {
        // Pages 1-39 only hold blocked posts; one good post per page follows.
        using var site = new Site((_, call) => Json("[" + string.Join(",", Enumerable.Range(0, 30).Select(index =>
            $$"""{"id":{{call * 100 + index}},"file_url":"https://safebooru.org/a.png","rating":"general","width":10,"height":10,"tags":"{{(call >= 40 && index == 0 ? "sky" : "blocked")}}"}""")) + "]"));
        var model = Model(site);
        await model.SaveBlockedTagsAsync("blocked", model.ActiveSite.Id, "");
        site.Reset();
        model.Query = "landscape";
        await model.SearchAsync();
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(30);
        model.PageScanPaused.ShouldBeFalse();
    }

    [Fact]
    public async Task Posts_open_with_the_light_image_and_load_the_original_only_when_asked()
    {
        string Post(int id, string file) => $$"""{"id":{{id}},"file_url":"https://safebooru.org/{{file}}","sample_url":"https://safebooru.org/s{{id}}.jpg","preview_url":"https://safebooru.org/t{{id}}.jpg","rating":"general","width":4000,"height":3000,"tags":"sky"}""";
        using var site = new Site((_, call) => Json(call == 1 ? $"[{Post(4, "4.png")},{Post(3, "3.png")},{Post(2, "2.gif")},{Post(1, "1.png")}]" : "[]"));
        var model = Model(site);
        await model.SearchAsync();
        var posts = model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post).ToArray();

        model.ShowPreview(posts[1]);
        model.SelectedPreview!.Url.AbsolutePath.ShouldBe("/s3.jpg");
        model.CanShowOriginalImage.ShouldBeTrue();
        // The neighbours are ready before the reader moves; the heavy GIF waits.
        model.PreviewsToLoad.Select(uri => uri.AbsolutePath).ShouldBe(["/s3.jpg", "/s4.jpg", "/s1.jpg"]);

        model.ViewOriginalCommand.Execute(null);
        model.SelectedPreview!.Url.AbsolutePath.ShouldBe("/3.png");
        model.SelectedPreview.Fallback!.AbsolutePath.ShouldBe("/s3.jpg");
        model.CanShowOriginalImage.ShouldBeFalse();

        model.ShowPreview(posts[0]);
        model.SelectedPreview!.Url.AbsolutePath.ShouldBe("/s4.jpg");
        model.ShowPreview(posts[2]);
        model.CanShowOriginalImage.ShouldBeFalse();
    }

    private static MainViewModel Model(Site site, params TimeSpan[] delays)
    {
        var http = new HttpClient(site);
        return new MainViewModel(new NozomiClient(http), LocalizationService.Instance, remote: new RemoteBooruClient(http), tags: new BooruTagClient(http)) { RetryDelays = delays };
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private sealed class Site(Func<Uri, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        public void Reset() => _calls = 0;
        public Task Gate { get; init; } = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            await Gate.WaitAsync(cancellationToken);
            return respond(request.RequestUri!, call);
        }
    }
}
