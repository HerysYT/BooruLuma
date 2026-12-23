using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class TagBlockTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "BooruChan-Blocks-" + Guid.NewGuid().ToString("N"));
    private string StorePath => Path.Combine(_directory, "blocks.json");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Positive_rules_require_every_tag_and_disabled_site_rules_override_global()
    {
        var state = new TagBlockState(TagBlockState.ParseRules("+landscape +highres -bara"),
            new Dictionary<string, TagRule[]>
            {
                ["allowed"] = [new("bara", TagRuleMode.Disabled), new("highres", TagRuleMode.Disabled)],
                ["required"] = [new("bara", TagRuleMode.Positive)]
            });
        var landscape = Post(1, "landscape") with { Tags = ["Landscape", "highres", "bara"] };
        state.IsBlocked(landscape).ShouldBeTrue();
        state.IsBlocked(landscape with { SiteId = "allowed", Tags = ["landscape", "bara"] }).ShouldBeFalse();
        state.IsBlocked(landscape with { SiteId = "required" }).ShouldBeFalse();
        state.IsBlocked(landscape with { SiteId = "required", Tags = ["landscape", "highres"] }).ShouldBeTrue();
        state.IsBlocked(landscape with { Tags = ["landscape"] }).ShouldBeTrue();
        state.CountFor("allowed").ShouldBe(1);
        state.GetRules("allowed").ShouldAllBe(rule => rule.Mode == TagRuleMode.Disabled);
    }

    [Theory]
    [InlineData("-big_ass", "big-ass", true)]
    [InlineData("-bigass", "Big_Ass", true)]
    [InlineData("-big_ass", "big_ass_(male)", false)]
    [InlineData("-9-29", "929", false)]
    [InlineData("-^_^", "^^", false)]
    [InlineData("-some_artist", "artist:Some_Artist", true)]
    [InlineData("-d-art", "artist:dart", false)]
    [InlineData("-blue-moon", "bluemoon", false)]
    [InlineData("-artist:some_artist", "some_artist", false)]
    [InlineData("-zero", "re:zero", false)]
    [InlineData("+big_ass", "bigass", false)]
    [InlineData("+big_ass", "ass", true)]
    public void Rules_apply_to_every_spelling_of_the_tag(string rule, string tag, bool blocked) =>
        new TagBlockState(TagBlockState.ParseRules(rule), new Dictionary<string, TagRule[]>())
            .IsBlocked(Post(1, "x") with { Tags = [tag] }).ShouldBe(blocked);

    [Fact]
    public void Author_known_only_by_name_can_be_blocked_and_keeps_blocked_after_an_event_notice()
    {
        var state = new TagBlockState(TagBlockState.ParseRules("-artist:blue_painter"), new Dictionary<string, TagRule[]>());
        var post = Post(1, "x") with { Tags = ["landscape"], Artist = "Blue Painter" };
        post.ArtistTag.ShouldBe("artist:blue_painter");
        state.IsBlocked(post).ShouldBeTrue();
        state.IsBlocked(post with { Artist = "Blue Painter＠C107 day 2" }).ShouldBeTrue();
        state.IsBlocked(post with { Artist = "Red Painter" }).ShouldBeFalse();
        state.IsBlocked(post with { Artist = null }).ShouldBeFalse();
    }

    [Fact]
    public void Nhentai_receives_the_blocked_tags_because_its_list_has_none()
    {
        string[] blocked = ["artist:some_name", "tag:rain", "plain", "series:other"];
        RemoteBooruClient.ExcludeNhentaiTags("", blocked).ShouldBe("-artist:some_name -tag:rain");
        RemoteBooruClient.ExcludeNhentaiTags("landscape", blocked).ShouldBe("landscape -artist:some_name -tag:rain");
        RemoteBooruClient.ExcludeNhentaiTags("177013", blocked).ShouldBe("177013");
        RemoteBooruClient.ExcludeNhentaiTags("landscape", []).ShouldBe("landscape");
    }

    [Fact]
    public void Rule_input_normalizes_signs_and_rejects_invalid_modes_before_filtering()
    {
        TagBlockState.ParseRules("+LANDSCAPE -bara portrait +landscape").ShouldBe(new[]
        {
            new TagRule("bara", TagRuleMode.Negative), new TagRule("landscape", TagRuleMode.Positive),
            new TagRule("portrait", TagRuleMode.Negative)
        });
        foreach (var text in new[] { "+", "-", "--bara", "++bara", "+-bara" })
            Should.Throw<ArgumentException>(() => TagBlockState.ParseRules(text));
        Should.Throw<ArgumentException>(() => new TagBlockState([new("bara", (TagRuleMode)99)],
            new Dictionary<string, TagRule[]>()));
        var disabled = new TagBlockState([new("bara", TagRuleMode.Disabled)], new Dictionary<string, TagRule[]>());
        disabled.IsBlocked(Post(1, "bara")).ShouldBeFalse();
        disabled.IsBlocked(Post(2, "landscape")).ShouldBeFalse();
        disabled.CountFor("site").ShouldBe(0);
    }

    [Fact]
    public async Task Version_one_migrates_and_all_rule_modes_survive_restart()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(StorePath,
            "{\"Version\":1,\"Global\":[\"BARA\"],\"Sites\":{\"old-site\":[\"portrait\"]}}", Token);
        var store = new TagBlockStore(StorePath);
        var old = await store.LoadAsync(Token);
        old.GetRules().ShouldBe(new[] { new TagRule("bara", TagRuleMode.Negative) });
        await store.SaveRulesAsync(old.GetRules(), "new-site",
            [new("bara", TagRuleMode.Disabled), new("landscape", TagRuleMode.Positive)], Token);
        var current = await new TagBlockStore(StorePath).LoadAsync(Token);
        current.GetTags("old-site").ShouldBe(new[] { "portrait" });
        current.GetRules("new-site").ShouldBe(new[]
        {
            new TagRule("bara", TagRuleMode.Disabled), new TagRule("landscape", TagRuleMode.Positive)
        });
        current.IsBlocked(Post(1, "bara") with { SiteId = "old-site" }).ShouldBeTrue();
        current.IsBlocked(Post(1, "bara") with { SiteId = "new-site", Tags = ["bara", "landscape"] }).ShouldBeFalse();
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(StorePath, Token));
        saved.RootElement.GetProperty("Version").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task Positive_and_disabled_modes_rebuild_gallery_and_filter_bulk_without_refetch()
    {
        using var nozomi = new NozomiClient();
        using var fixture = new Pages();
        using var http = new HttpClient(fixture);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http),
            tagBlocks: new TagBlockStore(StorePath));
        await model.SearchAsync();
        await model.LoadNextAsync();
        await model.SaveTagRulesAsync([new("bara_rose", TagRuleMode.Positive)], model.ActiveSite.Id, []);
        model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldBe(new uint[] { 100 });
        var stream = (IAsyncEnumerable<BulkMediaItem>)typeof(MainViewModel)
            .GetMethod("EnumerateBulkSearch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(model, [model.ActiveSite, "", Token, null])!;
        var ids = new List<uint>();
        await foreach (var item in stream) ids.Add(item.Post.Id);
        ids.ShouldBe(new uint[] { 100 });
        var requests = fixture.Queries.Count;
        await model.SaveTagRulesAsync([new("bara_rose", TagRuleMode.Positive)], model.ActiveSite.Id,
            [new("bara_rose", TagRuleMode.Disabled)]);
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(31);
        model.HasActiveBlockedTags.ShouldBeFalse();
        model.GetTagRules(model.ActiveSite.Id).Single().Mode.ShouldBe(TagRuleMode.Disabled);
        fixture.Queries.Count.ShouldBe(requests);
    }

    [Fact]
    public void Normalization_accepts_minus_and_whitespace_but_matches_whole_tags_only()
    {
        var state = new TagBlockState(TagBlockState.Parse(" -BARA\nround_glasses\tbara "), new Dictionary<string, string[]>());
        state.GetTags().ShouldBe(new[] { "bara", "round_glasses" });
        state.IsBlocked(Post(1, "BaRa")).ShouldBeTrue();
        state.IsBlocked(Post(2, "bara_rose")).ShouldBeFalse();
        Should.Throw<ArgumentException>(() => TagBlockState.Parse("-"));
        Should.Throw<ArgumentException>(() => TagBlockState.Parse(new string('a', 257)));
    }

    [Fact]
    public async Task Restart_preserves_global_and_site_rules_and_concurrent_other_site_updates()
    {
        var first = new TagBlockStore(StorePath);
        await Task.WhenAll(first.SaveAsync("-bara", "one", "landscape", Token),
            new TagBlockStore(StorePath).SaveAsync("bara", "two", "portrait", Token));
        var state = await new TagBlockStore(StorePath).LoadAsync(Token);
        state.GetTags().ShouldBe(new[] { "bara" });
        state.GetTags("one").ShouldBe(new[] { "landscape" });
        state.GetTags("two").ShouldBe(new[] { "portrait" });
        Directory.GetFiles(_directory, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public async Task Corrupt_or_future_file_is_preserved_and_not_replaced_on_save()
    {
        Directory.CreateDirectory(_directory);
        foreach (var content in new[] { "broken", "{\"Version\":3,\"Global\":[],\"Sites\":{}}",
            "{\"Version\":2,\"Global\":[{\"Tag\":\"bara\",\"Mode\":99}],\"Sites\":{}}",
            "{\"Version\":2,\"Global\":[{\"Tag\":\"bara\"}],\"Sites\":{}}" })
        {
            await File.WriteAllTextAsync(StorePath, content, Token);
            await Should.ThrowAsync<InvalidDataException>(() => new TagBlockStore(StorePath).SaveAsync("bara", "site", "", Token));
            (await File.ReadAllTextAsync(StorePath, Token)).ShouldBe(content);
        }
    }

    [Fact]
    public async Task Oversized_serialized_state_cannot_replace_a_readable_file()
    {
        var store = new TagBlockStore(StorePath);
        await store.SaveAsync("bara", "site", "", Token);
        var before = await File.ReadAllTextAsync(StorePath, Token);
        await Should.ThrowAsync<ArgumentException>(() => store.SaveAsync("", new string('x', 4 * 1024 * 1024), "landscape", Token));
        (await File.ReadAllTextAsync(StorePath, Token)).ShouldBe(before);
        (await store.LoadAsync(Token)).GetTags().ShouldBe(new[] { "bara" });
    }

    [Fact]
    public async Task Startup_loads_saved_block_count_even_when_no_ratings_are_selected()
    {
        var store = new TagBlockStore(StorePath);
        await store.SaveAsync("bara", BooruSite.Safebooru.Id, "portrait", Token);
        var catalog = new BooruCatalogStore(Path.Combine(_directory, "boorus.json"));
        await catalog.SaveAsync(new BooruCatalogState(BooruSite.Safebooru.Id,
            [BooruSite.Safebooru with { VisibleRatings = ContentRatingFilter.None }]), Token);
        using var nozomi = new NozomiClient();
        using var fixture = new Pages();
        using var http = new HttpClient(fixture);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http),
            catalog: catalog, tagBlocks: store);
        await model.InitializeBoorusAsync();
        model.ActiveBlockedTagCount.ShouldBe(2);
        model.HasActiveBlockedTags.ShouldBeTrue();
        fixture.Queries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Gallery_hides_whole_pages_without_false_end_preserves_query_and_unblocks_without_refetch()
    {
        using var nozomi = new NozomiClient();
        using var fixture = new Pages();
        using var http = new HttpClient(fixture);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SaveBlockedTagsAsync("bara", model.ActiveSite.Id, "");
        model.Query = "round_glasses -bara";
        await model.SearchAsync();
        model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldBe(new uint[] { 100 });
        model.HasMore.ShouldBeFalse();
        fixture.Queries.ShouldAllBe(query => query.Contains("tags=round_glasses -bara&"));
        await model.SaveBlockedTagsAsync("", model.ActiveSite.Id, "");
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(31);
        fixture.Queries.Count.ShouldBe(2);
        model.Query.ShouldBe("round_glasses -bara");
    }

    [Fact]
    public async Task Repeated_source_pages_pause_without_marking_end()
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new Pages(alwaysFull: true));
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SaveBlockedTagsAsync("bara", model.ActiveSite.Id, "");
        await model.SearchAsync();
        await model.LoadNextAsync();
        await model.LoadNextAsync();
        model.Rows.ShouldBeEmpty();
        model.PageScanPaused.ShouldBeTrue();
        model.HasMore.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_crosses_filtered_pages_and_keeps_loading_after_one_match(bool blockAll)
    {
        using var nozomi = new NozomiClient();
        using var source = new SparsePages(blockAll);
        using var http = new HttpClient(source);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http)) { PageScanLimit = 32 };
        await model.SaveBlockedTagsAsync("bara", model.ActiveSite.Id, "");

        await model.SearchAsync();

        model.HasMore.ShouldBeTrue();
        model.PageScanPaused.ShouldBe(blockAll);
        source.Requests.ShouldBe(blockAll ? 32 : 7);
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(blockAll ? 0 : 31);
        model.IsLoading.ShouldBeFalse();
    }

    private sealed class SparsePages(bool blockAll) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var page = int.Parse(Regex.Match(request.RequestUri!.Query, @"pid=(\d+)").Groups[1].Value);
            var data = Enumerable.Range(0, 30).Select(index => new
            {
                id = page * 30 + index + 1,
                file_url = "https://cdn.fixture.invalid/image.png",
                preview_url = "https://cdn.fixture.invalid/thumb.png",
                tags = !blockAll && (page > 5 || page == 5 && index == 0) ? "flower" : "bara",
                width = 10, height = 10
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(data))
            });
        }
    }

    [Fact]
    public async Task Bulk_repeated_page_detection_cannot_be_bypassed_by_hidden_posts()
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new Pages(alwaysFull: true));
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SaveBlockedTagsAsync("bara", model.ActiveSite.Id, "");
        var stream = (IAsyncEnumerable<BulkMediaItem>)typeof(MainViewModel)
            .GetMethod("EnumerateBulkSearch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(model, [model.ActiveSite, "", Token, null])!;
        await Should.ThrowAsync<InvalidDataException>(async () =>
        {
            await foreach (var item in stream) Assert.Fail("A blocked item must not be yielded.");
        });
    }

    [Fact]
    public async Task Favorites_use_each_posts_source_and_keep_hidden_items_on_disk()
    {
        var favorites = new FavoriteStore(Path.Combine(_directory, "favorites.json"));
        await favorites.ToggleAsync(Post(1, "bara") with { SiteId = BooruSite.Safebooru.Id }, Token);
        await favorites.ToggleAsync(Post(2, "bara") with { SiteId = "https://removed.example/" }, Token);
        using var nozomi = new NozomiClient();
        var model = new MainViewModel(nozomi, LocalizationService.Instance, favorites);
        await model.SaveBlockedTagsAsync("", BooruSite.Safebooru.Id, "bara");
        await model.SwitchFavoritesAsync(true);
        model.Rows.SelectMany(row => row.Tiles).Select(tile => tile.Post.Id).ShouldBe(new uint[] { 2 });
        (await favorites.ListAsync(Token)).Count.ShouldBe(2);
        await model.SaveBlockedTagsAsync("bara", BooruSite.Safebooru.Id, "");
        model.Rows.ShouldBeEmpty();
        await model.SaveBlockedTagsAsync("", BooruSite.Safebooru.Id, "");
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(2);
    }

    [Fact]
    public async Task Selected_and_search_batches_exclude_blocked_posts_but_scan_next_raw_page()
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new Pages());
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        await model.SearchAsync();
        model.SelectAllBulkPosts();
        model.BulkSelectedCount.ShouldBe(30);
        model.ShowPreview(model.Rows[0].Tiles[0].Post);
        await model.SaveBlockedTagsAsync("bara", model.ActiveSite.Id, "");
        model.BulkSelectedPosts.ShouldBeEmpty();
        model.BulkSelectedCount.ShouldBe(0);
        model.SelectedPost.ShouldBeNull();
        var ids = new List<uint>();
        var stream = (IAsyncEnumerable<BulkMediaItem>)typeof(MainViewModel)
            .GetMethod("EnumerateBulkSearch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(model, [model.ActiveSite, "-portrait", Token, null])!;
        await foreach (var item in stream) ids.Add(item.Post.Id);
        ids.ShouldBe(new uint[] { 100 });
    }

    [Fact]
    public async Task Unreadable_saved_rules_fail_closed_before_remote_fetch()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(StorePath, "broken", Token);
        using var nozomi = new NozomiClient();
        using var fixture = new Pages();
        using var http = new HttpClient(fixture);
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http),
            tagBlocks: new TagBlockStore(StorePath));
        await model.SearchAsync();
        fixture.Queries.ShouldBeEmpty();
        model.Rows.ShouldBeEmpty();
        model.LoadFailed.ShouldBeTrue();
        model.IsPostBlocked(Post(1, "landscape")).ShouldBeTrue();
    }

    [Fact]
    public async Task Failed_save_keeps_current_visible_results_and_previous_rules()
    {
        using var nozomi = new NozomiClient();
        using var http = new HttpClient(new Pages());
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http),
            tagBlocks: new TagBlockStore(StorePath));
        await model.SearchAsync();
        await File.WriteAllTextAsync(StorePath, "broken", Token);
        await Should.ThrowAsync<InvalidDataException>(() => model.SaveBlockedTagsAsync("bara", model.ActiveSite.Id, ""));
        model.Rows.Sum(row => row.Tiles.Count).ShouldBe(30);
        model.ActiveBlockedTagCount.ShouldBe(0);
        model.IsSavingTagBlocks.ShouldBeFalse();
    }

    private static NozomiPost Post(uint id, string tag)
    {
        var url = new Uri($"https://fixture.invalid/{id}.png");
        return new(id, [new NozomiMedia(url, url, url, false, 10, 10, "png")], [tag]);
    }

    private sealed class Pages(bool alwaysFull = false) : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            Queries.Add(query);
            var first = alwaysFull || query.Contains("pid=0");
            var limit = int.Parse(Regex.Match(query, @"limit=(\d+)").Groups[1].Value);
            var data = Enumerable.Range(0, first ? limit : 1).Select(index => new
            {
                id = first ? index + 1 : 100,
                file_url = $"https://cdn.fixture.invalid/{index}.png",
                preview_url = $"https://cdn.fixture.invalid/{index}-thumb.png",
                tags = first ? "bara" : "bara_rose", width = 10, height = 10
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)) });
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
