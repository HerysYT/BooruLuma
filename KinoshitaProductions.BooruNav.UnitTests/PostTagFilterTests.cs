using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class PostTagFilterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "BooruChan-PostTags-" + Guid.NewGuid().ToString("N"));
    private string StorePath => Path.Combine(_directory, "rules.json");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Opening_tag_states_reads_query_and_effective_rules_without_writing()
    {
        var store = new TagBlockStore(StorePath);
        await store.SaveRulesAsync([new("bara", TagRuleMode.Negative), new("portrait", TagRuleMode.Negative)],
            "site", [new("portrait", TagRuleMode.Disabled)], Token);
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, tagBlocks: store)
        {
            Query = "landscape +round_glasses -animated"
        };
        await model.InitializeTagBlocksAsync();
        var before = await File.ReadAllBytesAsync(StorePath, Token);

        model.GetPostTagFilter("site", "LANDSCAPE").ShouldBe(PostTagFilterMode.Include);
        model.GetPostTagFilter("site", "round_glasses").ShouldBe(PostTagFilterMode.Include);
        model.GetPostTagFilter("site", "animated").ShouldBe(PostTagFilterMode.Block);
        model.GetPostTagFilter("site", "bara").ShouldBe(PostTagFilterMode.Block);
        model.GetPostTagFilter("site", "portrait").ShouldBe(PostTagFilterMode.Neutral);
        model.GetPostTagFilter("site", "bara_rose").ShouldBe(PostTagFilterMode.Neutral);
        (await File.ReadAllBytesAsync(StorePath, Token)).ShouldBe(before);
    }

    [Fact]
    public async Task Applying_states_replaces_only_the_selected_query_terms_and_saves_blocks()
    {
        var store = new TagBlockStore(StorePath);
        await store.SaveRulesAsync([new("highres", TagRuleMode.Positive)], "site",
            [new("portrait", TagRuleMode.Negative), new("water", TagRuleMode.Positive)], Token);
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, tagBlocks: store)
        {
            Query = "landscape -portrait +round_glasses score:>10 bara_rose -unrelated"
        };
        await model.InitializeTagBlocksAsync();

        var result = await model.ApplyPostTagFiltersAsync("site", new Dictionary<string, PostTagFilterMode>
        {
            ["landscape"] = PostTagFilterMode.Block,
            ["portrait"] = PostTagFilterMode.Include,
            ["round_glasses"] = PostTagFilterMode.Neutral
        });

        result.ShouldBe("score:>10 bara_rose -unrelated portrait");
        model.Query.ShouldBe("landscape -portrait +round_glasses score:>10 bara_rose -unrelated");
        var saved = await store.LoadAsync(Token);
        saved.GetRules().ShouldBe([new TagRule("highres", TagRuleMode.Positive)]);
        saved.GetRules("site").ShouldBe(new[]
        {
            new TagRule("landscape", TagRuleMode.Negative), new TagRule("water", TagRuleMode.Positive)
        });
        model.IsSavingTagBlocks.ShouldBeFalse();
    }

    [Fact]
    public async Task Freeing_one_spelling_keeps_the_rule_for_the_others()
    {
        var store = new TagBlockStore(StorePath);
        await store.SaveRulesAsync([], "site", [new("big_ass", TagRuleMode.Negative)], Token);
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, tagBlocks: store);
        await model.InitializeTagBlocksAsync();
        model.GetPostTagFilter("site", "bigass").ShouldBe(PostTagFilterMode.Block);

        await model.ApplyPostTagFiltersAsync("site", new Dictionary<string, PostTagFilterMode> { ["bigass"] = PostTagFilterMode.Neutral });

        model.GetPostTagFilter("site", "bigass").ShouldBe(PostTagFilterMode.Neutral);
        model.GetPostTagFilter("site", "big_ass").ShouldBe(PostTagFilterMode.Block);
        model.GetPostTagFilter("site", "big-ass").ShouldBe(PostTagFilterMode.Block);
    }

    [Fact]
    public async Task Include_and_neutral_override_inherited_blocks_only_for_the_post_site()
    {
        var store = new TagBlockStore(StorePath);
        var global = new[] { new TagRule("bara", TagRuleMode.Negative), new TagRule("portrait", TagRuleMode.Negative) };
        await store.SaveRulesAsync(global, "site", [new("highres", TagRuleMode.Positive)], Token);
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, tagBlocks: store);
        await model.InitializeTagBlocksAsync();

        var result = await model.ApplyPostTagFiltersAsync("site", new Dictionary<string, PostTagFilterMode>
        {
            ["bara"] = PostTagFilterMode.Include,
            ["portrait"] = PostTagFilterMode.Neutral,
            ["highres"] = PostTagFilterMode.Neutral
        });

        result.ShouldBe("bara");
        var saved = await store.LoadAsync(Token);
        saved.GetRules().ShouldBe(global);
        saved.GetRules("site").ShouldBe(new[]
        {
            new TagRule("bara", TagRuleMode.Disabled), new TagRule("highres", TagRuleMode.Positive),
            new TagRule("portrait", TagRuleMode.Disabled)
        });
        model.GetPostTagFilter("other-site", "bara").ShouldBe(PostTagFilterMode.Block);
        model.GetPostTagFilter("site", "portrait").ShouldBe(PostTagFilterMode.Neutral);
    }

    [Fact]
    public async Task Concurrent_edits_merge_latest_rules_and_keep_their_original_input_snapshots()
    {
        var store = new TagBlockStore(StorePath);
        using var client = new NozomiClient();
        var first = new MainViewModel(client, LocalizationService.Instance, tagBlocks: store) { Query = "sky" };
        var second = new MainViewModel(client, LocalizationService.Instance, tagBlocks: new TagBlockStore(StorePath)) { Query = "-portrait water" };
        await first.InitializeTagBlocksAsync();
        await second.InitializeTagBlocksAsync();
        await store.SaveRulesAsync([new("bara", TagRuleMode.Negative)], "site",
            [new("highres", TagRuleMode.Positive)], Token);

        var include = new Dictionary<string, PostTagFilterMode> { ["landscape"] = PostTagFilterMode.Include };
        var block = new Dictionary<string, PostTagFilterMode> { ["portrait"] = PostTagFilterMode.Block };
        Task<string> left;
        Task<string> right;
        using (new FileStream(StorePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            left = first.ApplyPostTagFiltersAsync("site", include);
            right = second.ApplyPostTagFiltersAsync("site", block);
            include.Clear();
            block.Clear();
            first.Query = "changed";
            second.Query = "changed";
        }
        var results = await Task.WhenAll(left, right);
        results.ShouldBe(new[] { "sky landscape", "water" });
        var saved = await store.LoadAsync(Token);
        saved.GetRules().ShouldBe([new TagRule("bara", TagRuleMode.Negative)]);
        saved.GetRules("site").ShouldBe(new[]
        {
            new TagRule("highres", TagRuleMode.Positive), new TagRule("portrait", TagRuleMode.Negative)
        });
    }

    [Fact]
    public async Task Save_failure_preserves_query_and_the_published_filter_state()
    {
        var store = new TagBlockStore(StorePath);
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, tagBlocks: store) { Query = "landscape" };
        await model.InitializeTagBlocksAsync();
        await File.WriteAllTextAsync(StorePath, "corrupt", Token);

        await Should.ThrowAsync<InvalidDataException>(() => model.ApplyPostTagFiltersAsync("site",
            new Dictionary<string, PostTagFilterMode> { ["landscape"] = PostTagFilterMode.Block }));

        model.Query.ShouldBe("landscape");
        model.GetTagRules("site").ShouldBeEmpty();
        model.GetPostTagFilter("site", "landscape").ShouldBe(PostTagFilterMode.Include);
        model.IsSavingTagBlocks.ShouldBeFalse();
        (await File.ReadAllTextAsync(StorePath, Token)).ShouldBe("corrupt");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
