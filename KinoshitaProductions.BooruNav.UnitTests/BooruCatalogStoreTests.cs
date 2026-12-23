using System.Text.Json.Nodes;
using System.Text;
using System.Security.Cryptography;
using KinoshitaProductions.BooruNav.Boorus;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class BooruCatalogStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "BooruNav-Catalog-" + Guid.NewGuid().ToString("N"));
    private string StorePath => Path.Combine(_directory, "boorus.json");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task First_run_is_empty_and_custom_sites_and_selection_survive_restart()
    {
        var store = new BooruCatalogStore(StorePath);
        var initial = await store.LoadAsync(Token);
        initial.SelectedId.ShouldBeNull();
        initial.SavedSites.ShouldBeEmpty();
        var custom = new BooruSite("My gallery", new Uri("https://fixture.invalid/booru/"), BooruEngine.Danbooru);
        await store.SaveAsync(new(custom.Id, [custom, BooruSite.Safebooru]), Token);

        var loaded = await new BooruCatalogStore(StorePath).LoadAsync(Token);
        loaded.SelectedId.ShouldBe(custom.Id);
        loaded.SavedSites.ShouldBe(new[] { custom, BooruSite.Safebooru });
        Directory.GetFiles(_directory, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public async Task Api_key_roundtrips_protected_on_windows_and_is_removed_when_cleared()
    {
        var store = new BooruCatalogStore(StorePath);
        const string secret = "synthetic-api-key-never-in-plaintext";
        var site = BooruSite.Gelbooru with { UserId = "1234", ApiKey = secret };
        await store.SaveAsync(new(site.Id, [site]), Token);
        File.ReadAllText(StorePath).ShouldNotContain(secret);
        var reloaded = (await new BooruCatalogStore(StorePath).LoadAsync(Token)).SavedSites.Single();
        reloaded.UserId.ShouldBe("1234");
        reloaded.ApiKey.ShouldBe(BooruCatalogStore.CanPersistApiKeys ? secret : null);

        await store.SaveAsync(new(site.Id, [site with { ApiKey = null }]), Token);
        (await store.LoadAsync(Token)).SavedSites.Single().ApiKey.ShouldBeNull();
    }

    [Fact]
    public async Task Pixiv_session_survives_restart_protected_and_is_removed_on_disconnect()
    {
        const string session = "42_synthetic-pixiv-session";
        var store = new BooruCatalogStore(StorePath, new TestKeyProtector());
        var pixiv = BooruSite.Pixiv with { PixivSessionToken = session };
        await store.SaveAsync(new(pixiv.Id, [pixiv]), Token);
        var saved = File.ReadAllText(StorePath);
        saved.ShouldNotContain(session);
        saved.ShouldContain("\"ProtectedPixivSession\":\"fixture-v1:");
        var restarted = new BooruCatalogStore(StorePath, new TestKeyProtector());
        (await restarted.LoadAsync(Token)).SavedSites.ShouldHaveSingleItem().PixivSessionToken.ShouldBe(session);
        await restarted.SaveAsync(new(pixiv.Id, [BooruSite.Pixiv]), Token);
        (await store.LoadAsync(Token)).SavedSites.ShouldHaveSingleItem().PixivSessionToken.ShouldBeNull();
    }

    [Fact]
    public async Task Platform_protected_credentials_survive_reopening_and_saving_multiple_boorus()
    {
        var first = BooruSite.Gelbooru with { UserId = "1234", ApiKey = "synthetic-gelbooru-key" };
        var second = new BooruSite("Other gallery", new Uri("https://other.fixture.invalid/"),
            BooruEngine.Danbooru, "fixture-user", "synthetic-danbooru-key");
        var store = new BooruCatalogStore(StorePath, new TestKeyProtector());
        store.CanStoreApiKeys.ShouldBeTrue();
        await store.SaveAsync(new(second.Id, [first, second]), Token);

        var reopened = new BooruCatalogStore(StorePath, new TestKeyProtector());
        var loaded = await reopened.LoadAsync(Token);
        loaded.SelectedId.ShouldBe(second.Id);
        loaded.SavedSites.ShouldBe(new[] { first, second });
        await reopened.SaveAsync(loaded with { SelectedId = first.Id }, Token);

        var restarted = await new BooruCatalogStore(StorePath, new TestKeyProtector()).LoadAsync(Token);
        restarted.SelectedId.ShouldBe(first.Id);
        restarted.SavedSites.ShouldBe(new[] { first, second });
        var saved = File.ReadAllText(StorePath);
        saved.ShouldNotContain(first.ApiKey!);
        saved.ShouldNotContain(second.ApiKey!);
    }

    [Fact]
    public async Task Legacy_catalog_without_a_key_keeps_the_site_and_accepts_new_credentials()
    {
        Directory.CreateDirectory(_directory);
        var legacy = """
            {"Version":1,"SelectedId":"https://gelbooru.com/","Sites":[
              {"Name":"Gelbooru","BaseUri":"https://gelbooru.com/","Engine":1,"UserId":"1234","ProtectedApiKey":null}
            ]}
            """;
        await File.WriteAllTextAsync(StorePath, legacy, Token);
        var store = new BooruCatalogStore(StorePath, new TestKeyProtector());
        var loaded = await store.LoadAsync(Token);
        var site = loaded.SavedSites.Single();
        loaded.SelectedId.ShouldBe(site.Id);
        site.Name.ShouldBe("Gelbooru");
        site.Engine.ShouldBe(BooruEngine.Dapi);
        site.UserId.ShouldBe("1234");
        site.ApiKey.ShouldBeNull();

        var configured = site with { ApiKey = "synthetic-reentered-key" };
        await store.SaveAsync(new(configured.Id, [configured]), Token);
        var reopened = await new BooruCatalogStore(StorePath, new TestKeyProtector()).LoadAsync(Token);
        reopened.SavedSites.Single().ShouldBe(configured);
        File.ReadAllText(StorePath).ShouldNotContain(configured.ApiKey!);
    }

    [Theory]
    [InlineData("https://sankaku.app/", true)]
    [InlineData("https://www.sankaku.app/", true)]
    [InlineData("https://chan.sankakucomplex.com/", true)]
    [InlineData("https://sankaku.app/", false)]
    public async Task Experimental_source_is_retired_without_losing_other_profiles(string address, bool selected)
    {
        var site = BooruSite.Gelbooru with { UserId = "1234", ApiKey = "synthetic-preserved-key" };
        var store = new BooruCatalogStore(StorePath, new TestKeyProtector());
        await store.SaveAsync(new(site.Id, [site]), Token);
        var document = JsonNode.Parse(await File.ReadAllTextAsync(StorePath, Token))!.AsObject();
        document["SelectedId"] = selected ? address : site.Id;
        document["Sites"]!.AsArray().Add(new JsonObject
        {
            ["Name"] = "Experimental source",
            ["BaseUri"] = address,
            ["Engine"] = 7
        });
        var original = document.ToJsonString();
        await File.WriteAllTextAsync(StorePath, original, Token);

        var loaded = await store.LoadAsync(Token);
        loaded.SelectedId.ShouldBe(selected ? null : site.Id);
        loaded.SavedSites.Single().ShouldBe(site);
        (await File.ReadAllTextAsync(StorePath, Token)).ShouldBe(original);

        await store.SaveAsync(loaded, Token);
        var reopened = await store.LoadAsync(Token);
        reopened.SelectedId.ShouldBe(loaded.SelectedId);
        reopened.SavedSites.Single().ShouldBe(site);
    }

    [Theory]
    [InlineData("https://other.invalid/")]
    [InlineData("https://sankaku.app.invalid/")]
    [InlineData("https://sankaku.app:444/")]
    [InlineData("https://sankaku.app/other/")]
    [InlineData("https://sankaku.app/?query=1")]
    [InlineData("https://sankaku.app/#fragment")]
    [InlineData("https://user@sankaku.app/")]
    [InlineData("http://sankaku.app/")]
    public async Task Unsupported_engine_still_rejects_other_origins(string address)
    {
        Directory.CreateDirectory(_directory);
        var document = new JsonObject
        {
            ["Version"] = 1,
            ["SelectedId"] = address,
            ["Sites"] = new JsonArray(new JsonObject
            {
                ["Name"] = "Unknown source",
                ["BaseUri"] = address,
                ["Engine"] = 7
            })
        };
        await File.WriteAllTextAsync(StorePath, document.ToJsonString(), Token);
        var store = new BooruCatalogStore(StorePath, new TestKeyProtector());
        await Should.ThrowAsync<InvalidDataException>(() => store.LoadAsync(Token));
    }

    [Fact]
    public async Task Platform_protected_key_is_removed_only_when_credentials_are_cleared()
    {
        var store = new BooruCatalogStore(StorePath, new TestKeyProtector());
        var site = BooruSite.Gelbooru with { UserId = "1234", ApiKey = "synthetic-cleared-key" };
        await store.SaveAsync(new(site.Id, [site]), Token);
        var loaded = await new BooruCatalogStore(StorePath, new TestKeyProtector()).LoadAsync(Token);
        var cleared = loaded.SavedSites.Single() with { UserId = null, ApiKey = null };
        await store.SaveAsync(new(cleared.Id, [cleared]), Token);

        var reopened = await new BooruCatalogStore(StorePath, new TestKeyProtector()).LoadAsync(Token);
        reopened.SavedSites.Single().ShouldBe(cleared);
        JsonNode.Parse(File.ReadAllText(StorePath))!["Sites"]![0]!["ProtectedApiKey"].ShouldBeNull();
    }

    [Fact]
    public async Task Key_protection_failure_preserves_the_previous_catalog_and_credentials()
    {
        var protector = new TestKeyProtector();
        var store = new BooruCatalogStore(StorePath, protector);
        var site = BooruSite.Gelbooru with { UserId = "1234", ApiKey = "synthetic-previous-key" };
        await store.SaveAsync(new(site.Id, [site]), Token);
        var before = File.ReadAllText(StorePath);
        protector.FailProtection = true;

        await Should.ThrowAsync<CryptographicException>(() => store.SaveAsync(
            new(site.Id, [site with { ApiKey = "synthetic-new-key" }]), Token));

        File.ReadAllText(StorePath).ShouldBe(before);
        var reopened = await new BooruCatalogStore(StorePath, new TestKeyProtector()).LoadAsync(Token);
        reopened.SavedSites.Single().ShouldBe(site);
        Directory.GetFiles(_directory, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public async Task Ratings_survive_restart_per_site_alongside_credentials_and_selection()
    {
        var sites = Enum.GetValues<ContentRating>().Select((rating, index) =>
            new BooruSite("Site " + index, new Uri($"https://rating{index}.invalid/"),
                BooruEngine.Dapi, "synthetic-user", "synthetic-rating-key") { Rating = rating }).ToArray();
        await new BooruCatalogStore(StorePath).SaveAsync(new(sites[2].Id, sites), Token);

        var loaded = await new BooruCatalogStore(StorePath).LoadAsync(Token);
        loaded.SelectedId.ShouldBe(sites[2].Id);
        loaded.SavedSites.Select(site => site.Rating).ShouldBe(Enum.GetValues<ContentRating>());
        loaded.SavedSites.ShouldAllBe(site => site.UserId == "synthetic-user");
        loaded.SavedSites.ShouldAllBe(site => site.ApiKey ==
            (BooruCatalogStore.CanPersistApiKeys ? "synthetic-rating-key" : null));
        File.ReadAllText(StorePath).ShouldNotContain("synthetic-rating-key");
    }

    [Fact]
    public async Task Every_visibility_combination_including_none_survives_restart()
    {
        var sites = Enumerable.Range(0, 16).Select(index =>
            new BooruSite("Filter " + index, new Uri($"https://filter{index}.invalid/"),
                BooruEngine.Dapi, "synthetic-user", "synthetic-filter-key")
            {
                Rating = ContentRating.Questionable,
                VisibleRatings = (ContentRatingFilter)index
            }).ToArray();
        await new BooruCatalogStore(StorePath).SaveAsync(new(sites[0].Id, sites), Token);

        var loaded = await new BooruCatalogStore(StorePath).LoadAsync(Token);
        loaded.SelectedId.ShouldBe(sites[0].Id);
        loaded.SavedSites.Select(site => site.VisibleRatings).ShouldBe(sites.Select(site => site.VisibleRatings));
        loaded.SavedSites[0].VisibleRatings.ShouldBe(ContentRatingFilter.None);
        loaded.SavedSites.ShouldAllBe(site => site.Rating == ContentRating.Questionable && site.UserId == "synthetic-user");
        loaded.SavedSites.ShouldAllBe(site => site.ApiKey ==
            (BooruCatalogStore.CanPersistApiKeys ? "synthetic-filter-key" : null));
        File.ReadAllText(StorePath).ShouldNotContain("synthetic-filter-key");
    }

    [Fact]
    public async Task Saving_unknown_visibility_bits_falls_back_to_the_v5_rating()
    {
        var site = BooruSite.Gelbooru with
        {
            Rating = ContentRating.Safe,
            VisibleRatings = (ContentRatingFilter)16
        };
        var store = new BooruCatalogStore(StorePath);
        await store.SaveAsync(new(site.Id, [site]), Token);
        var restored = (await store.LoadAsync(Token)).SavedSites.Single();
        restored.VisibleRatings.ShouldBeNull();
        restored.Rating.ShouldBe(ContentRating.Safe);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("16")]
    [InlineData("999")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"unknown-filter\"")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task Legacy_or_invalid_visibility_is_null_and_preserves_v5_rating(string? value)
    {
        var original = BooruSite.Gelbooru with
        {
            Rating = ContentRating.Sensitive,
            UserId = "42",
            ApiKey = "synthetic-visibility-migration-key"
        };
        var store = new BooruCatalogStore(StorePath);
        await store.SaveAsync(new(original.Id, [original]), Token);
        var document = JsonNode.Parse(File.ReadAllText(StorePath))!.AsObject();
        var saved = document["Sites"]![0]!.AsObject();
        if (value is null)
            saved.Remove("VisibleRatings");
        else
            saved["VisibleRatings"] = JsonNode.Parse(value);
        await File.WriteAllTextAsync(StorePath, document.ToJsonString(), Token);

        var loaded = await new BooruCatalogStore(StorePath).LoadAsync(Token);
        loaded.SelectedId.ShouldBe(original.Id);
        var restored = loaded.SavedSites.Single();
        restored.VisibleRatings.ShouldBeNull();
        restored.Rating.ShouldBe(ContentRating.Sensitive);
        restored.UserId.ShouldBe(original.UserId);
        restored.ApiKey.ShouldBe(BooruCatalogStore.CanPersistApiKeys ? original.ApiKey : null);
        await store.SaveAsync(loaded, Token);
        var roundtrip = (await store.LoadAsync(Token)).SavedSites.Single();
        roundtrip.VisibleRatings.ShouldBeNull();
        roundtrip.Rating.ShouldBe(ContentRating.Sensitive);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("999")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"future-rating\"")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task Legacy_or_invalid_rating_loads_as_all_and_preserves_other_preferences(string? value)
    {
        var original = BooruSite.Gelbooru with { UserId = "42", ApiKey = "synthetic-migration-key" };
        var store = new BooruCatalogStore(StorePath);
        await store.SaveAsync(new(original.Id, [original]), Token);
        var document = JsonNode.Parse(File.ReadAllText(StorePath))!.AsObject();
        var saved = document["Sites"]![0]!.AsObject();
        if (value is null)
            saved.Remove("Rating");
        else
            saved["Rating"] = JsonNode.Parse(value);
        await File.WriteAllTextAsync(StorePath, document.ToJsonString(), Token);

        var loaded = await new BooruCatalogStore(StorePath).LoadAsync(Token);
        loaded.SelectedId.ShouldBe(original.Id);
        var restored = loaded.SavedSites.Single();
        restored.Rating.ShouldBe(ContentRating.All);
        restored.Name.ShouldBe(original.Name);
        restored.BaseUri.ShouldBe(original.BaseUri);
        restored.Engine.ShouldBe(original.Engine);
        restored.UserId.ShouldBe(original.UserId);
        restored.ApiKey.ShouldBe(BooruCatalogStore.CanPersistApiKeys ? original.ApiKey : null);
        await store.SaveAsync(loaded, Token);
        (await store.LoadAsync(Token)).SavedSites.Single().Rating.ShouldBe(ContentRating.All);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"Version\":2,\"Sites\":[]}")]
    [InlineData("{\"Version\":1,\"Sites\":null}")]
    public async Task Corrupt_or_future_data_is_preserved_by_load_and_save(string original)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(StorePath, original, Token);
        var store = new BooruCatalogStore(StorePath);
        await Should.ThrowAsync<InvalidDataException>(() => store.LoadAsync(Token));
        await Should.ThrowAsync<InvalidDataException>(() => store.SaveAsync(new(null, []), Token));
        File.ReadAllText(StorePath).ShouldBe(original);
    }

    [Fact]
    public async Task Invalid_or_duplicate_profiles_do_not_replace_saved_catalog()
    {
        var store = new BooruCatalogStore(StorePath);
        await store.SaveAsync(new(BooruSite.Safebooru.Id, []), Token);
        var original = File.ReadAllText(StorePath);
        foreach (var sites in new IReadOnlyList<BooruSite>[]
        {
            [BooruSite.Safebooru, BooruSite.Safebooru],
            [new("Unsafe", new Uri("http://fixture.invalid/"), BooruEngine.Dapi)],
            [new("Invalid", new Uri("https://fixture.invalid/"), (BooruEngine)900)],
            [BooruSite.Safebooru with { ApiKey = new string('x', 4097) }]
        })
            await Should.ThrowAsync<InvalidDataException>(() => store.SaveAsync(new(null, sites), Token));
        File.ReadAllText(StorePath).ShouldBe(original);
    }

    [Fact]
    public async Task Concurrent_instances_commit_complete_snapshots()
    {
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            var site = new BooruSite("Site " + index, new Uri($"https://fixture{index}.invalid/"), BooruEngine.Dapi);
            await new BooruCatalogStore(StorePath).SaveAsync(new(site.Id, [site]), Token);
            var state = await new BooruCatalogStore(StorePath).LoadAsync(Token);
            state.SelectedId.ShouldBe(state.SavedSites.Single().Id);
        }));
        (await new BooruCatalogStore(StorePath).LoadAsync(Token)).SavedSites.Count.ShouldBe(1);
        Directory.GetFiles(_directory, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancellation_preserves_previous_snapshot()
    {
        var store = new BooruCatalogStore(StorePath);
        await store.SaveAsync(new(BooruSite.Safebooru.Id, []), Token);
        var original = File.ReadAllText(StorePath);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => store.SaveAsync(new(null, []), cancelled.Token));
        File.ReadAllText(StorePath).ShouldBe(original);
    }

    private sealed class TestKeyProtector : IBooruKeyProtector
    {
        public bool FailProtection { get; set; }

        public string Protect(string key)
        {
            if (FailProtection)
                throw new CryptographicException("Synthetic protection failure.");
            return "fixture-v1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(key));
        }

        public string? Unprotect(string protectedKey) =>
            Encoding.UTF8.GetString(Convert.FromBase64String(protectedKey["fixture-v1:".Length..]));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
