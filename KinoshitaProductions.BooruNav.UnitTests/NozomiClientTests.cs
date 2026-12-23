using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.Boorus;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public class NozomiClientTests
{
    [Fact]
    public async Task Tag_categories_survive_metadata_parsing()
    {
        using var http = new HttpClient(new FixtureHandler
        {
            Metadata = """
                {"imageurls":[{"dataid":"abcdef","type":"png"}],
                 "general":[{"tag":"landscape"}],"artist":[{"tag":"artist_name"}],
                 "copyright":[{"tag":"work"}],"character":[{"tag":"alice"}],"meta":[{"tag":"highres"}]}
                """
        });
        using var client = new NozomiClient(http);
        var page = await client.SearchAsync("", 0, 1, TestContext.Current.CancellationToken);
        var post = page.Posts.Single();
        post.Tags.Count.ShouldBe(5);
        post.TagCategories["artist_name"].ShouldBe(TagCategory.Artist);
        post.TagCategories["highres"].ShouldBe(TagCategory.Metadata);
        post.TagCategories["alice"].ShouldBe(TagCategory.Character);
        post.TagCategories["work"].ShouldBe(TagCategory.Copyright);
        post.TagCategories["landscape"].ShouldBe(TagCategory.General);
    }
    [Fact]
    public async Task Paging_uses_big_endian_ids_and_cdn_paths_and_preserves_order()
    {
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);

        var page = await client.SearchAsync("", 1, 2, TestContext.Current.CancellationToken);

        page.Posts.Select(post => post.Id).ShouldBe(new uint[] { 124, 125 });
        page.NextOffset.ShouldBe(3);
        page.TotalCount.ShouldBe(4);
        page.HasMore.ShouldBeTrue();
        page.Posts[0].ThumbnailUrl.AbsoluteUri.ShouldBe("https://qtn.gold-usergeneratedcontent.net/f/de/abcdef.png.webp");
        page.Posts[0].MediaUrl.AbsoluteUri.ShouldBe("https://w.gold-usergeneratedcontent.net/f/de/abcdef.webp");
        page.Posts[0].MediaItems[0].HasOriginal.ShouldBe(true);
        page.Posts[0].Width.ShouldBe(320);
        page.Posts[0].Tags.ShouldContain("landscape");
        handler.Paths.ShouldContain("/post/4/12/124.json");
        handler.Ranges.ShouldContain("bytes=4-11");
    }

    [Fact]
    public async Task Ignored_range_is_sliced_to_the_requested_page()
    {
        using var http = new HttpClient(new FixtureHandler { IgnoreRange = true });
        using var client = new NozomiClient(http);
        var page = await client.SearchAsync("", 2, 2, TestContext.Current.CancellationToken);
        page.Posts.Select(post => post.Id).ShouldBe(new uint[] { 125, 126 });
        page.HasMore.ShouldBeFalse();
        page.NextOffset.ShouldBe(4);
    }

    [Fact]
    public async Task Spellings_of_one_tag_are_read_together_newest_first()
    {
        var handler = new FixtureHandler();
        handler.Indexes["/nozomi/day_light.nozomi"] = [125, 123];
        handler.Indexes["/nozomi/daylight.nozomi"] = [126, 123];
        handler.Indexes["/nozomi/rain-y.nozomi"] = [125];
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);
        var token = TestContext.Current.CancellationToken;
        (await client.SearchAsync("daylight|day_light|day-light", 0, 4, token)).Posts.Select(post => post.Id).ShouldBe(new uint[] { 126, 125, 123 });
        (await client.SearchAsync("daylight|day_light -rainy|rain-y", 0, 4, token)).Posts.Select(post => post.Id).ShouldBe(new uint[] { 126, 123 });
    }

    [Fact]
    public async Task Included_and_excluded_tags_keep_the_primary_order_and_resume_cursor()
    {
        var handler = new FixtureHandler();
        handler.Indexes["/nozomi/landscape.nozomi"] = [123, 124, 125, 126];
        handler.Indexes["/nozomi/day.nozomi"] = [126, 124, 123];
        handler.Indexes["/nozomi/rain.nozomi"] = [124];
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);

        var page = await client.SearchAsync("landscape day -rain", 0, 2, TestContext.Current.CancellationToken);

        page.Posts.Select(post => post.Id).ShouldBe(new uint[] { 123, 126 });
        page.TotalCount.ShouldBeNull();
        page.NextOffset.ShouldBe(4);
        page.HasMore.ShouldBeFalse();
    }

    [Theory]
    [InlineData("motylek")]
    [InlineData("artist:motylek")]
    public async Task Tagged_pages_keep_the_complete_site_index_in_order(string query)
    {
        var handler = new FixtureHandler();
        uint[] index = Enumerable.Range(100, 70).Reverse().Select(id => (uint)id).ToArray();
        handler.Indexes["/nozomi/motylek.nozomi"] = index;
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);
        var token = TestContext.Current.CancellationToken;

        var first = await client.SearchAsync(query, 0, 30, token);
        var rest = await client.SearchAsync(query, first.NextOffset, 48, token);

        first.TotalCount.ShouldBe(70);
        first.HasMore.ShouldBeTrue();
        first.Posts.Concat(rest.Posts).Select(post => post.Id).ShouldBe(index);
        rest.HasMore.ShouldBeFalse();
        handler.Paths.Count(path => path == "/nozomi/motylek.nozomi").ShouldBe(1);
        handler.Ranges.ShouldBeEmpty();
    }

    [Fact]
    public async Task Deleted_metadata_is_skipped_without_losing_the_next_item()
    {
        var handler = new FixtureHandler { MissingPost = 124 };
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);
        var page = await client.SearchAsync("", 0, 2, TestContext.Current.CancellationToken);
        page.Posts.Select(post => post.Id).ShouldBe(new uint[] { 123, 125 });
        page.NextOffset.ShouldBe(3);
        page.HasMore.ShouldBeTrue();
    }

    [Fact]
    public async Task Videos_and_gifs_use_their_native_cdn_and_all_media_are_retained()
    {
        var handler = new FixtureHandler
        {
            Metadata = """
                {"imageurls":[
                  {"dataid":"abcdef","type":"webm","is_video":true,"width":640,"height":480},
                  {"dataid":"123456","type":"gif","width":100,"height":200}
                ]}
                """
        };
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);
        var post = (await client.SearchAsync("", 0, 1, TestContext.Current.CancellationToken)).Posts[0];
        post.IsVideo.ShouldBeTrue();
        post.MediaUrl.AbsoluteUri.ShouldBe("https://v.gold-usergeneratedcontent.net/f/de/abcdef.webm");
        post.PreviewUrl.ShouldBe(post.ThumbnailUrl);
        post.MediaItems.Count.ShouldBe(2);
        post.MediaItems[1].MediaUrl.AbsoluteUri.ShouldBe("https://g.gold-usergeneratedcontent.net/6/45/123456.gif");
    }

    [Fact]
    public async Task Cancellation_propagates_and_the_client_remains_usable()
    {
        using var http = new HttpClient(new FixtureHandler());
        using var client = new NozomiClient(http);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => client.SearchAsync("", cancellationToken: cancellation.Token));
        (await client.SearchAsync("", 0, 1, TestContext.Current.CancellationToken)).Posts.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Malformed_or_misaligned_index_is_rejected(bool badRange, bool truncated)
    {
        using var http = new HttpClient(new FixtureHandler { BadRange = badRange, Truncated = truncated });
        using var client = new NozomiClient(http);
        await Should.ThrowAsync<InvalidDataException>(() => client.SearchAsync("", 0, 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Untrusted_media_paths_are_not_converted_into_requests()
    {
        using var http = new HttpClient(new FixtureHandler
        {
            Metadata = """{"imageurls":[{"dataid":"../../evil","type":"png"}]}"""
        });
        using var client = new NozomiClient(http);
        (await client.SearchAsync("", 0, 1, TestContext.Current.CancellationToken)).Posts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Missing_tag_returns_an_empty_finished_page()
    {
        using var http = new HttpClient(new FixtureHandler());
        using var client = new NozomiClient(http);
        var page = await client.SearchAsync("unknown", cancellationToken: TestContext.Current.CancellationToken);
        page.Posts.ShouldBeEmpty();
        page.HasMore.ShouldBeFalse();
    }

    [Fact]
    public async Task Temporary_gateway_failure_is_retried_with_the_same_range()
    {
        var handler = new FixtureHandler { FailFirstRequest = true };
        using var http = new HttpClient(handler);
        using var client = new NozomiClient(http);
        var page = await client.SearchAsync("", 1, 1, TestContext.Current.CancellationToken);
        page.Posts[0].Id.ShouldBe(124u);
        handler.Paths.Count(path => path == "/index.nozomi").ShouldBe(2);
        handler.Ranges.Single().ShouldBe("bytes=4-7");
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        public Dictionary<string, uint[]> Indexes { get; } = new() { ["/index.nozomi"] = [123, 124, 125, 126] };
        public List<string> Paths { get; } = [];
        public List<string> Ranges { get; } = [];
        public bool IgnoreRange { get; init; }
        public bool BadRange { get; init; }
        public bool Truncated { get; init; }
        public bool FailFirstRequest { get; init; }
        public uint? MissingPost { get; init; }
        public string Metadata { get; init; } = """
            {"imageurls":[{"dataid":"abcdef","type":"png","width":320,"height":240}],
             "general":[{"tag":"landscape"}]}
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            request.Headers.Referrer!.AbsoluteUri.ShouldBe(NozomiClient.Referer);
            request.Headers.UserAgent.ToString().ShouldBe(NozomiClient.UserAgent);
            string path = request.RequestUri!.AbsolutePath;
            lock (Paths)
                Paths.Add(path);
            if (FailFirstRequest && Paths.Count == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (path.EndsWith(".json", StringComparison.Ordinal))
            {
                bool missing = MissingPost.HasValue && path.EndsWith($"/{MissingPost}.json", StringComparison.Ordinal);
                return Task.FromResult(new HttpResponseMessage(missing ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                {
                    Content = new StringContent(Metadata, Encoding.UTF8, "application/json")
                });
            }
            if (!Indexes.TryGetValue(path, out var ids))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            byte[] bytes = new byte[ids.Length * 4];
            for (int i = 0; i < ids.Length; i++)
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), ids[i]);
            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            if (range is null || IgnoreRange)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            request.Headers.AcceptEncoding.ToString().ShouldBe("identity");
            Ranges.Add(request.Headers.Range!.ToString());
            int from = (int)range.From!.Value;
            int to = Math.Min((int)range.To!.Value, bytes.Length - 1);
            if (from >= bytes.Length)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes[from..(Truncated ? to : to + 1)])
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(BadRange ? from + 1 : from,
                BadRange ? to + 1 : to, bytes.Length);
            return Task.FromResult(response);
        }
    }
}
