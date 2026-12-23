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

public sealed class RemoteBooruClientTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly BooruSite Dapi = new("Fixture", new Uri("https://fixture.invalid/booru/"), BooruEngine.Dapi);

    [Theory]
    [InlineData("ABCDEF0123456789ABCDEF0123456789", true, "abcdef0123456789abcdef0123456789")]
    [InlineData("not-a-hash", true, null)]
    [InlineData("abcdef0123456789abcdef0123456789", false, null)]
    public async Task File_hash_requires_a_valid_explicit_hash_and_an_original(string hash, bool original, string? expected)
    {
        using var handler = new FixtureHandler($$"""
            [{"id":42,"{{(original ? "file_url" : "sample_url")}}":"/image.jpg","md5":"{{hash}}",
              "source":"https://example.invalid/artist","width":640,"height":480}]
            """);
        using var http = new HttpClient(handler);
        var post = (await new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token)).Posts.Single();
        post.MediaItems.Single().FileHash.ShouldBe(expected);
        post.OriginalSource.ShouldBe("https://example.invalid/artist");
    }

    [Fact]
    public async Task Rule34_hash_is_reported_as_unverified_and_video_metadata_is_retained()
    {
        using var handler = new FixtureHandler("""
            [{"id":42,"file_url":"https://media.rule34.xxx/clip.mp4","hash":"abcdef0123456789abcdef0123456789",
              "duration":12.5,"file_size":100000,"width":1920,"height":1080}]
            """);
        using var http = new HttpClient(handler);
        var site = BooruSite.Rule34 with { UserId = "52", ApiKey = "fixture key" };
        var media = (await new RemoteBooruClient(http).SearchAsync(site, "", 0, 30, Token)).Posts.Single().MediaItems.Single();
        media.FileHash.ShouldBeNull();
        media.ReportedFileHash.ShouldBe("abcdef0123456789abcdef0123456789");
        media.DurationSeconds.ShouldBe(12.5);
        media.FileSize.ShouldBe(100000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task E621_reads_explicit_original_metadata_from_modern_and_legacy_files(bool modern)
    {
        var metadata = "\"md5\":\"abcdef0123456789abcdef0123456789\",\"size\":100000,\"duration\":12.5,\"ext\":\"mp4\"";
        var original = "\"url\":\"https://static1.e621.net/data/clip.mp4\",\"width\":1920,\"height\":1080";
        var files = modern ? $"\"files\":{{\"meta\":{{{metadata}}},\"original\":{{{original}}}}}"
            : $"\"file\":{{{metadata},{original}}}";
        using var handler = new FixtureHandler($$"""
            {"posts":[{"id":42,"rating":"s",{{files}},"sources":["https://example.invalid/post/1"]}]}
            """);
        using var http = new HttpClient(handler);
        var post = (await new RemoteBooruClient(http).SearchAsync(BooruSite.E621, "", 0, 30, Token)).Posts.Single();
        var media = post.MediaItems.Single();
        media.FileHash.ShouldBe("abcdef0123456789abcdef0123456789");
        media.DurationSeconds.ShouldBe(12.5);
        media.FileSize.ShouldBe(100000);
        post.OriginalSource.ShouldBe("https://example.invalid/post/1");
    }

    [Fact]
    public async Task E621_videos_offer_the_smaller_copy_published_by_the_site()
    {
        using var handler = new FixtureHandler("""
            {"posts":[{"id":42,"rating":"s","files":{"meta":{"ext":"webm"},
              "original":{"url":"https://static1.e621.net/data/clip.webm","width":1920,"height":1080},
              "video":{"variants":{"mp4":{"width":1920,"height":1080,"url":"https://static1.e621.net/data/sample/clip_alt.mp4"}},
                "samples":{"480p":{"width":854,"height":480,"url":"https://static1.e621.net/data/sample/clip_480p.mp4"},
                  "720p":{"width":1280,"height":720,"url":"https://static1.e621.net/data/sample/clip_720p.mp4"}}}}}]}
            """);
        using var http = new HttpClient(handler);
        var media = (await new RemoteBooruClient(http).SearchAsync(BooruSite.E621, "", 0, 30, Token)).Posts.Single().MediaItems.Single();
        media.VideoPreview.ShouldNotBeNull().Url.AbsolutePath.ShouldBe("/data/sample/clip_720p.mp4");
        media.MediaUrl.AbsolutePath.ShouldBe("/data/clip.webm");
    }

    [Fact]
    public async Task Video_preview_starts_with_the_light_copy_and_keeps_the_original()
    {
        using var handler = new FixtureHandler("""
            [{"id":42,"file_url":"/clip-uhd.webm","image_width":3840,"image_height":2160,
              "large_file_url":"/still.jpg","sample":{"alternates":{
                "preview":{"width":1280,"height":720,"urls":["/clip-hd.webm"]},
                "reduced":{"width":1920,"height":1080,"urls":["/clip-fhd.mp4"]},
                "oversize":{"width":2560,"height":1440,"urls":["/clip-qhd.mp4"]}}},
              "media_asset":{"variants":[{"url":"/still.png","width":1920,"height":1080}]}}]
            """);
        using var http = new HttpClient(handler);

        var page = await new RemoteBooruClient(http).SearchAsync(
            Dapi with { Engine = BooruEngine.Danbooru }, "", 0, 30, Token);
        var media = page.Posts.Single().MediaItems.Single();

        media.IsVideo.ShouldBeTrue();
        media.MediaUrl.AbsolutePath.ShouldBe("/clip-uhd.webm");
        media.VideoPreview.ShouldNotBeNull().Url.AbsolutePath.ShouldBe("/clip-hd.webm");
        media.VideoPreview!.Width.ShouldBe(1280);
        media.VideoPreview.Height.ShouldBe(720);
    }

    [Theory]
    [InlineData("/sample.mp4", 1080, 1920, true)]
    [InlineData("/sample.mp4", 0, 1920, false)]
    [InlineData("/sample.mp4", 1440, 2560, false)]
    [InlineData("/sample.jpg", 1080, 1920, false)]
    public async Task Dapi_video_samples_require_a_video_and_compatible_dimensions(
        string path, int width, int height, bool compatible)
    {
        using var handler = new FixtureHandler($$"""
            <posts count="1"><post id="42" file_url="/original.mp4" width="2160" height="3840"
                sample_url="{{path}}" sample_width="{{width}}" sample_height="{{height}}"/></posts>
            """, "application/xml");
        using var http = new HttpClient(handler);

        var page = await new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token);
        var media = page.Posts.Single().MediaItems.Single();

        media.MediaUrl.AbsolutePath.ShouldBe("/original.mp4");
        (media.VideoPreview?.Url.AbsolutePath == path).ShouldBe(compatible);
    }

    [Fact]
    public async Task Display_only_posts_keep_the_preview_and_explicitly_lack_an_original()
    {
        using var handler = new FixtureHandler("""
            [{"id":42,"sample_url":"/sample.jpg","preview_url":"/thumb.jpg","file_ext":"png","width":640,"height":480}]
            """);
        using var http = new HttpClient(handler);
        var media = (await new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token)).Posts.Single().MediaItems.Single();
        media.HasOriginal.ShouldBe(false);
        media.PreviewUrl.AbsolutePath.ShouldBe("/sample.jpg");
        media.Extension.ShouldBe("jpg");
    }

    [Theory]
    [InlineData(BooruEngine.Dapi)]
    [InlineData(BooruEngine.Danbooru)]
    public async Task Exact_post_refresh_uses_the_original_field_and_preserves_its_actual_extension(BooruEngine engine)
    {
        using var handler = new FixtureHandler("""
            [{"id":42,"original_url":"/original.gif","file_url":"/display.jpg","file_ext":"jpg","sample_url":"/sample.jpg","preview_url":"/thumb.jpg"}]
            """);
        using var http = new HttpClient(handler);
        var post = await new RemoteBooruClient(http).GetPostAsync(Dapi with { Engine = engine }, 42, Token);
        var media = post.ShouldNotBeNull().MediaItems.Single();
        media.HasOriginal.ShouldBe(true);
        media.MediaUrl.AbsolutePath.ShouldBe("/original.gif");
        media.Extension.ShouldBe("gif");
        media.PreviewUrl.AbsolutePath.ShouldBe("/sample.jpg");
        if (engine == BooruEngine.Dapi) handler.Url!.Query.ShouldContain("&id=42");
        else handler.Url!.Query.ShouldContain("tags=id%3A42");
    }

    [Fact]
    public async Task Exact_post_refresh_rejects_a_server_ignoring_the_requested_id()
    {
        using var handler = new FixtureHandler("""[{"id":41,"file_url":"/other.png"}]""");
        using var http = new HttpClient(handler);
        (await new RemoteBooruClient(http).GetPostAsync(Dapi, 42, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task Categorized_post_tags_are_retained_without_separate_requests()
    {
        using var handler = new FixtureHandler("""
            [{"id":42,"file_url":"/full.png","tag_string":"sky alice work jpeg_artifacts artist_name",
              "tag_string_general":"sky","tag_string_artist":"artist_name","tag_string_meta":"jpeg_artifacts",
              "tag_string_copyright":"work","tag_string_character":"alice"}]
            """);
        using var http = new HttpClient(handler);
        var page = await new RemoteBooruClient(http).SearchAsync(Dapi with { Engine = BooruEngine.Danbooru }, "", 0, 30, Token);
        var tags = page.Posts.Single().TagCategories;
        tags["artist_name"].ShouldBe(TagCategory.Artist);
        tags["jpeg_artifacts"].ShouldBe(TagCategory.Metadata);
        tags["alice"].ShouldBe(TagCategory.Character);
        tags["work"].ShouldBe(TagCategory.Copyright);
        tags["sky"].ShouldBe(TagCategory.General);
        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("""{"tag":[{"name":"artist_name","type":1},{"name":"jpeg_artifacts","type":5},{"name":"sky","type":0}]}""")]
    [InlineData("""<tags><tag name="artist_name" type="1"/><tag name="jpeg_artifacts" type="5"/><tag name="sky" type="0"/></tags>""")]
    public async Task Dapi_types_use_one_batch_and_cached_names_keep_the_site_boundary(string body)
    {
        using var handler = new FixtureHandler(body);
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        string[] names = ["artist_name", "jpeg_artifacts", "sky", "missing"];
        var categories = await client.GetTagCategoriesAsync(Dapi, names, Token);
        handler.Url!.Query.ShouldContain("names=artist_name%20jpeg_artifacts%20sky%20missing");
        categories["artist_name"].ShouldBe(TagCategory.Artist);
        categories["jpeg_artifacts"].ShouldBe(TagCategory.Metadata);
        categories["sky"].ShouldBe(TagCategory.General);
        categories["missing"].ShouldBe(TagCategory.Unknown);
        await client.GetTagCategoriesAsync(Dapi, names, Token);
        handler.Count.ShouldBe(1);
        await client.GetTagCategoriesAsync(Dapi with { BaseUri = new Uri("https://other.invalid/") }, names, Token);
        handler.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Safebooru_uses_one_post_page_for_types_and_filters_unrelated_links()
    {
        using var handler = new FixtureHandler("""
            <ul>
              <li class="tag-type-artist tag"><a href="index.php?page=wiki&amp;s=list&amp;search=artist_name">?</a>
                <a href="index.php?page=post&amp;s=list&amp;tags=artist_name">artist name</a></li>
              <li class="tag-type-metadata tag"><a href="index.php?page=post&amp;s=list&amp;tags=highres">highres</a></li>
              <li class="tag-type-general tag"><a href="index.php?page=post&amp;s=list&amp;tags=round_glasses">round glasses</a></li>
              <li class="tag-type-character tag"><a href="https://other.invalid/?tags=round_glasses">unrelated</a></li>
              <li class="tag-type-character tag"><a href="index.php?page=post&amp;s=list&amp;tags=not_in_post">not in post</a></li>
            </ul>
            """, "text/html");
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        string[] tags = ["round_glasses", "artist_name", "highres"];
        var result = await client.GetTagCategoriesAsync(BooruSite.Safebooru, tags, Token, 42);
        handler.Url!.Query.ShouldBe("?page=post&s=view&id=42");
        result["artist_name"].ShouldBe(TagCategory.Artist);
        result["highres"].ShouldBe(TagCategory.Metadata);
        result["round_glasses"].ShouldBe(TagCategory.General);
        result.ShouldNotContainKey("not_in_post");
        await client.GetTagCategoriesAsync(BooruSite.Safebooru, tags, Token, 43);
        handler.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Dapi_json_maps_relative_urls_and_zero_based_pagination()
    {
        using var handler = new FixtureHandler("""
            [{"id":42,"file_url":"images/full.png","sample_url":"//cdn.fixture.invalid/sample.jpg",
              "preview_url":"/thumb.jpg","width":640,"height":480,"tags":"landscape day day"}]
            """);
        using var http = new HttpClient(handler);
        var page = await new RemoteBooruClient(http).SearchAsync(Dapi, "landscape -rain", 2, 1, Token);

        handler.Url!.AbsolutePath.ShouldBe("/booru/index.php");
        handler.Url.Query.ShouldContain("pid=2");
        handler.Url.Query.ShouldContain("tags=landscape%20-rain");
        handler.Url.Query.ShouldNotContain("api_key");
        page.NextOffset.ShouldBe(3);
        page.HasMore.ShouldBeTrue();
        var post = page.Posts.Single();
        post.MediaUrl.AbsoluteUri.ShouldBe("https://fixture.invalid/booru/images/full.png");
        post.ThumbnailUrl.AbsoluteUri.ShouldBe("https://fixture.invalid/thumb.jpg");
        post.PreviewUrl.AbsoluteUri.ShouldBe("https://cdn.fixture.invalid/sample.jpg");
        post.PostUrl.AbsoluteUri.ShouldBe("https://fixture.invalid/booru/index.php?page=post&s=view&id=42");
        post.SiteId.ShouldBe(Dapi.Id);
        post.Tags.ShouldBe(new[] { "landscape", "day" });
    }

    [Fact]
    public async Task Gelbooru_envelope_credentials_and_total_count_are_supported()
    {
        using var handler = new FixtureHandler("""
            {"@attributes":{"count":31},"post":[
              {"id":"51","file_url":"http://cdn.fixture.invalid/movie.webm","preview_url":"/poster.jpg",
               "sample_url":"/sample.jpg","width":"1280","height":"720","tags":"scenery"}]}
            """);
        using var http = new HttpClient(handler);
        DapiCredentials.TryParse(" &api_key=synthetic%26key%3Donly&user_id=123 ", out var userId, out var apiKey).ShouldBeTrue();
        var site = Dapi with { UserId = userId, ApiKey = apiKey };
        var page = await new RemoteBooruClient(http).SearchAsync(site, "", 1, 30, Token);

        handler.Url!.Query.ShouldContain("user_id=123");
        handler.Url.Query.ShouldContain("api_key=synthetic%26key%3Donly");
        page.TotalCount.ShouldBe(31);
        page.HasMore.ShouldBeFalse();
        var post = page.Posts.Single();
        post.IsVideo.ShouldBeTrue();
        post.MediaUrl.Scheme.ShouldBe("https");
        post.PreviewUrl.ShouldBe(post.ThumbnailUrl);
        post.Width.ShouldBe(1280);
    }

    [Fact]
    public async Task Dapi_xml_and_legacy_directory_image_paths_are_supported()
    {
        using var handler = new FixtureHandler("""
            <?xml version="1.0"?><posts count="1" offset="0">
              <post id="7" directory="123" image="abc123.png" width="100" height="200" tags="landscape" />
            </posts>
            """, "application/xml");
        using var http = new HttpClient(handler);
        var page = await new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token);

        var post = page.Posts.Single();
        post.MediaUrl.AbsoluteUri.ShouldBe("https://fixture.invalid/booru/images/123/abc123.png");
        post.ThumbnailUrl.AbsoluteUri.ShouldBe("https://fixture.invalid/booru/thumbnails/123/thumbnail_abc123.jpg");
        page.HasMore.ShouldBeFalse();
        page.TotalCount.ShouldBe(1);
    }

    [Fact]
    public async Task Danbooru_uses_one_based_api_pages_and_basic_authentication()
    {
        using var handler = new FixtureHandler("""
            [{"id":81,"file_url":"/original.avif","large_file_url":"/sample.jpg","preview_file_url":"/preview.jpg",
              "image_width":1000,"image_height":1500,"file_ext":"avif","tag_string":"landscape sky"}]
            """);
        using var http = new HttpClient(handler);
        var site = Dapi with { Engine = BooruEngine.Danbooru, UserId = "fixture-user", ApiKey = "fixture-key" };
        var page = await new RemoteBooruClient(http).SearchAsync(site, "sky", 0, 30, Token);

        handler.Url!.AbsolutePath.ShouldBe("/booru/posts.json");
        handler.Url.Query.ShouldContain("page=1");
        handler.Url.Query.ShouldNotContain("fixture-key");
        handler.Authorization.ShouldBe("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-user:fixture-key")));
        page.NextOffset.ShouldBe(1);
        page.Posts.Single().PostUrl.AbsoluteUri.ShouldBe("https://fixture.invalid/booru/posts/81");
        page.Posts.Single().Height.ShouldBe(1500);
        page.Posts.Single().MediaItems.Single().Extension.ShouldBe("avif");
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Authentication_errors_do_not_expose_credentials(int status)
    {
        using var handler = new FixtureHandler("synthetic-secret") { Status = (HttpStatusCode)status };
        using var http = new HttpClient(handler);
        var site = Dapi with { UserId = "fixture-user", ApiKey = "synthetic-secret" };
        var error = await Should.ThrowAsync<BooruAuthenticationException>(() =>
            new RemoteBooruClient(http).SearchAsync(site, "", 0, 30, Token));

        error.ToString().ShouldNotContain("synthetic-secret");
        error.ToString().ShouldNotContain("fixture-user");
        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("{\"success\":false,\"message\":\"API key required\"}")]
    [InlineData("<response success=\"false\" reason=\"Missing api_key or user_id\" />")]
    [InlineData("API key required to access this endpoint")]
    public async Task Successful_http_responses_can_still_require_api_authentication(string body)
    {
        using var handler = new FixtureHandler(body);
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<BooruAuthenticationException>(() =>
            new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token));
    }

    [Fact]
    public async Task Unavailable_or_unsupported_posts_do_not_end_pagination_early()
    {
        using var handler = new FixtureHandler("""
            [{"id":1,"tags":"restricted"}, {"id":2,"file_url":"/animation.zip"}]
            """);
        using var http = new HttpClient(handler);
        var page = await new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 2, Token);
        page.Posts.ShouldBeEmpty();
        page.HasMore.ShouldBeTrue();
        page.NextOffset.ShouldBe(1);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"@attributes\":{\"count\":0}}")]
    [InlineData("<posts count=\"0\" />")]
    public async Task Empty_results_finish_pagination(string body)
    {
        using var handler = new FixtureHandler(body);
        using var http = new HttpClient(handler);
        var page = await new RemoteBooruClient(http).SearchAsync(Dapi, "", 4, 30, Token);
        page.Posts.ShouldBeEmpty();
        page.HasMore.ShouldBeFalse();
        page.NextOffset.ShouldBe(5);
    }

    [Fact]
    public async Task Xml_external_entities_are_rejected()
    {
        using var handler = new FixtureHandler("""
            <!DOCTYPE posts [<!ENTITY outside SYSTEM "file:///C:/never-read-fixture.txt">]>
            <posts count="1"><post id="1" file_url="/image.jpg" tags="&outside;" /></posts>
            """);
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<InvalidDataException>(() =>
            new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token));
    }

    [Fact]
    public async Task Oversized_responses_are_rejected_before_parsing()
    {
        using var handler = new FixtureHandler("[]") { DeclaredLength = 8 * 1024 * 1024 + 1 };
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<InvalidDataException>(() =>
            new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token));
    }

    [Fact]
    public async Task Unsafe_media_urls_are_skipped()
    {
        using var handler = new FixtureHandler("""
            [{"id":1,"file_url":"file:///C:/private.jpg"},
             {"id":2,"file_url":"https://secret@fixture.invalid/private.jpg"}]
            """);
        using var http = new HttpClient(handler);
        (await new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token)).Posts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancellation_is_propagated_and_partial_credentials_are_not_sent()
    {
        using var handler = new FixtureHandler("[]");
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => client.SearchAsync(Dapi, "", 0, 30, cancelled.Token));
        await Should.ThrowAsync<BooruAuthenticationException>(() =>
            client.SearchAsync(Dapi with { ApiKey = "incomplete" }, "", 0, 30, Token));
        handler.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Redirect_requires_updating_the_site_instead_of_replaying_credentials()
    {
        using var handler = new FixtureHandler("") { Status = HttpStatusCode.Redirect };
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<InvalidDataException>(() =>
            new RemoteBooruClient(http).SearchAsync(Dapi, "", 0, 30, Token));
        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("rule34.xxx")]
    [InlineData("api.rule34.xxx")]
    [InlineData("www.rule34.xxx")]
    public async Task Rule34_keeps_site_identity_and_only_authenticates_against_its_api(string host)
    {
        using var handler = new FixtureHandler("""
            [{"id":42,"file_url":"https://media.rule34.xxx/fixtures/image.png","rating":"safe","tags":"mountain day"}]
            """);
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var site = new BooruSite("Rule34 fixture", new Uri("https://" + host + "/"), BooruEngine.Dapi, "52", "test fixture key");

        var detection = await client.DetectApiAsync(site.BaseUri, Token);
        detection.ShouldBe(new BooruApiDetection(BooruEngine.Dapi, true));
        handler.Count.ShouldBe(0);
        var post = (await client.SearchAsync(site, "mountain", 1, 20, Token)).Posts.Single();
        handler.Url!.Host.ShouldBe("api.rule34.xxx");
        handler.Url.Query.ShouldContain("user_id=52");
        handler.Url.Query.ShouldContain("api_key=test%20fixture%20key");
        post.SiteId.ShouldBe(site.Id);
        post.PostUrl.AbsoluteUri.ShouldBe("https://rule34.xxx/index.php?page=post&s=view&id=42");
        KinoshitaProductions.BooruNav.Media.MediaRefererHandler.For(post.MediaUrl).ShouldBe(BooruSite.Rule34.BaseUri);
    }

    [Fact]
    public async Task Rule34_requests_credentials_without_contacting_the_api()
    {
        using var handler = new FixtureHandler("[]");
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        await Should.ThrowAsync<BooruAuthenticationException>(() => client.SearchAsync(BooruSite.Rule34, "", 0, 20, Token));
        handler.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gelbooru_continues_past_its_depth_limit_without_gaps(bool reopenedInTheMiddle)
    {
        using var http = new HttpClient(new DepthHandler(posts: 2500));
        var client = new RemoteBooruClient(http);
        var ids = new List<uint>();
        var first = reopenedInTheMiddle ? 70 : 0;
        for (var page = first; page < 200; page++)
        {
            var result = await client.SearchAsync(BooruSite.Gelbooru, "1girl", page, 30, Token);
            ids.AddRange(result.Posts.Select(post => post.Id));
            result.TotalCount.ShouldBe(2500);
            if (!result.HasMore) break;
        }
        ids.ShouldBe(Enumerable.Range(1, 2500 - first * 30).Reverse().Select(id => (uint)id));
    }

    [Fact]
    public async Task A_sorted_search_ends_at_the_depth_limit()
    {
        using var http = new HttpClient(new DepthHandler(posts: 2500));
        var result = await new RemoteBooruClient(http).SearchAsync(BooruSite.Gelbooru, "1girl sort:score", 40, 30, Token);
        result.Posts.ShouldBeEmpty();
        result.HasMore.ShouldBeFalse();
    }

    /// <summary>Gelbooru as it answers searches: the newest first, and nothing past offset 1,000.</summary>
    private sealed class DepthHandler(int posts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var fields = request.RequestUri!.Query.TrimStart('?').Split('&').Select(part => part.Split('=')).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
            int limit = int.Parse(fields["limit"]), offset = int.Parse(fields["pid"]) * limit;
            var below = fields["tags"].Split(' ').FirstOrDefault(tag => tag.StartsWith("id:<", StringComparison.Ordinal));
            var found = below is null ? posts : Math.Min(posts, int.Parse(below[4..]) - 1);
            var rows = Enumerable.Range(1, found).Reverse().Skip(offset).Take(limit).Select(id => $$"""{"id":{{id}},"file_url":"https://img.gelbooru.com/{{id}}.jpg"}""");
            var body = offset > 1000 ? "Too deep! Pull it back some."
                : $$"""{"@attributes":{"limit":{{limit}},"offset":{{offset}},"count":{{found}}},"post":[{{string.Join(',', rows)}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class FixtureHandler(string body, string contentType = "application/json") : HttpMessageHandler
    {
        public Uri? Url { get; private set; }
        public string? Authorization { get; private set; }
        public int Count { get; private set; }
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public long? DeclaredLength { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Count++;
            Url = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            var response = new HttpResponseMessage(Status) { Content = new StringContent(body, Encoding.UTF8, contentType) };
            if (DeclaredLength.HasValue)
                response.Content.Headers.ContentLength = DeclaredLength;
            return Task.FromResult(response);
        }
    }
}
