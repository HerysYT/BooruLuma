using System.Net;
using System.Text;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Media;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class PixivGalleryTests
{
    [Fact]
    public async Task Public_search_returns_covers_and_loads_pages_only_on_open()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var page = await client.SearchAsync(BooruSite.Pixiv, "mountain & lake", 0, 30, token);
        page.NextOffset.ShouldBe(1);
        page.HasMore.ShouldBeTrue();
        var cover = page.Posts.ShouldHaveSingleItem();
        cover.NeedsAlbumDetails.ShouldBeTrue();
        cover.MediaItems[0].HasOriginal.ShouldBe(false);
        handler.Paths.ShouldHaveSingleItem().ShouldContain("mountain%20%26%20lake");
        MediaRefererHandler.For(cover.ThumbnailUrl).ShouldBe(BooruSite.Pixiv.BaseUri);

        var album = (await client.GetPostAsync(BooruSite.Pixiv, cover.Id, token)).ShouldNotBeNull();
        album.NeedsAlbumDetails.ShouldBeFalse();
        album.MediaItems.Select(media => media.MediaUrl.AbsolutePath).ShouldBe(["/one.jpg", "/two.png"]);
        album.MediaItems.ShouldAllBe(media => media.HasOriginal == true);
        album.Tags.ShouldBe(["landscape"]);
        DownloadFileNames.AlbumFolder(album).ShouldBe("pixiv.net-42");
    }

    [Fact]
    public async Task Artwork_links_open_directly_and_restricted_works_do_not_load_pages()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var client = new RemoteBooruClient(http);
        var token = TestContext.Current.CancellationToken;
        var a = await client.SearchAsync(BooruSite.Pixiv, "https://www.pixiv.net/en/artworks/42", 0, 30, token);
        a.Posts.ShouldHaveSingleItem().MediaItems.Count.ShouldBe(2);
        (await client.GetPostAsync(BooruSite.Pixiv, 99, token)).ShouldBeNull();
        handler.Paths.Count.ShouldBe(3);
        handler.Paths[^1].ShouldStartWith("/ajax/illust/99?");
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            request.Headers.Referrer.ShouldBe(BooruSite.Pixiv.BaseUri);
            var address = request.RequestUri!;
            Paths.Add(address.PathAndQuery);
            var json = address.AbsolutePath switch
            {
                "/ajax/illust/42" => """
                    {"error":false,"body":{"id":"42","title":"Morning","pageCount":2,"xRestrict":0,
                        "tags":{"tags":[{"tag":"landscape"}]}}}
                    """,
                "/ajax/illust/42/pages" => """
                    {"error":false,"body":[
                        {"width":600,"height":900,"urls":{"original":"https://i.pximg.net/one.jpg"}},
                        {"width":900,"height":600,"urls":{"original":"https://i.pximg.net/two.png"}}]}
                    """,
                "/ajax/illust/99" => """{"error":false,"body":{"id":"99","xRestrict":1}}""",
                _ => """
                    {"error":false,"body":{"illustManga":{"total":90,"data":[
                        {"id":"42","title":"Morning","url":"https://i.pximg.net/cover.jpg","xRestrict":0},
                        {"id":"99","url":"https://unused.invalid/restricted.jpg","xRestrict":1}]}}}
                    """
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
