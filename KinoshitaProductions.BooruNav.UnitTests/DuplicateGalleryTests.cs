using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class DuplicateGalleryTests
{
    [Fact]
    public async Task Grouping_is_opt_in_and_a_better_copy_on_a_later_page_keeps_the_group_position()
    {
        using var source = new PagesHandler();
        using var http = new HttpClient(source);
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, remote: new RemoteBooruClient(http));

        await model.SearchAsync();
        model.GroupDuplicates.ShouldBeFalse();
        Tiles(model).Select(tile => tile.Post.Id).ShouldBe(Enumerable.Range(1, 30).Select(id => (uint)id));

        model.SetGroupDuplicates(true);
        Tiles(model).Select(tile => tile.Post.Id).ShouldBe(Enumerable.Range(1, 29).Select(id => (uint)id));
        var first = Tiles(model)[0].Post;
        model.ShowPreview(first);
        await model.LoadNextAsync();
        var tiles = Tiles(model);
        tiles.Take(3).Select(tile => tile.Post.Id).ShouldBe([31u, 2u, 3u]);
        tiles[0].HasCopies.ShouldBeTrue();
        model.GetCopies(first).Select(copy => copy.Id).ShouldBe([31u, 1u, 30u]);
        model.SelectedPost.ShouldBeSameAs(first);
        model.MovePost(1).ShouldBe(1);
        model.SelectedPost!.Id.ShouldBe(2u);

        model.SetGroupDuplicates(false);
        Tiles(model).Select(tile => tile.Post.Id).ShouldBe(Enumerable.Range(1, 31).Select(id => (uint)id));
        Tiles(model).ShouldAllBe(tile => !tile.HasCopies);
    }

    [Fact]
    public async Task Unique_videos_with_a_shared_source_and_poster_remain_visible()
    {
        using var source = new PagesHandler();
        using var http = new HttpClient(source);
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        model.SetGroupDuplicates(true);
        await model.SearchAsync();
        var videos = Tiles(model).Where(tile => tile.HasVideo).ToArray();
        videos.Select(tile => tile.Post.Id).ShouldBe([2u, 3u]);
        videos.ShouldAllBe(tile => !tile.HasCopies);
        source.RequestCount.ShouldBe(2);
    }

    [Fact]
    public async Task Parent_and_children_become_one_album_with_a_version_switch()
    {
        using var source = new FamilyHandler();
        using var http = new HttpClient(source);
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance, remote: new RemoteBooruClient(http));
        model.SetGroupDuplicates(true);
        await model.SearchAsync();

        // 10 is the parent (has_children), 11 (gif) and 12 (mp4, best) are its children; 20 is unrelated.
        Tiles(model).Select(tile => tile.Post.Id).ShouldBe([12u, 20u]);
        var best = Tiles(model)[0].Post;
        model.GetCopies(best).Select(copy => copy.Id).ShouldBe([12u, 10u, 11u]);

        model.ShowPreview(best);
        model.HasSelectedCopies.ShouldBeTrue();
        model.NextCopyCommand.Execute(null);
        model.SelectedPost!.Id.ShouldBe(10u);
        model.NextCopyCommand.Execute(null);
        model.NextCopyCommand.Execute(null);
        model.SelectedPost!.Id.ShouldBe(12u);
    }

    private sealed class FamilyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object Post(int id, string ext, int width, string parent, string children) => new
            {
                id, file_url = $"https://fixture.invalid/{id}.{ext}", preview_url = $"https://fixture.invalid/t{id}.png",
                width, height = width / 2, parent_id = parent, has_children = children, rating = "s"
            };
            var posts = new[] { Post(10, "png", 1000, "0", "true"), Post(11, "gif", 800, "10", "false"),
                Post(12, "mp4", 2000, "10", "false"), Post(20, "png", 1000, "", "false") };
            var json = JsonSerializer.Serialize(new { post = posts, count = 4 });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private static GalleryTile[] Tiles(MainViewModel model) => model.Rows.SelectMany(row => row.Tiles).ToArray();

    private sealed class PagesHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var later = request.RequestUri!.Query.Contains("pid=1", StringComparison.Ordinal);
            var posts = (later ? Enumerable.Repeat(31, 1) : Enumerable.Range(1, 30)).Select(id => new
            {
                id,
                file_url = $"https://fixture.invalid/{id}.{(id is 2 or 3 ? "mp4" : "png")}",
                preview_url = "https://fixture.invalid/thumb.png",
                source = "https://x.com/artist/status/123",
                width = later ? 3840 : 1280,
                height = later ? 2160 : 720,
                md5 = id is 1 or 30 or 31 ? "0123456789abcdef0123456789abcdef" : "",
                rating = "s"
            });
            var json = JsonSerializer.Serialize(new { post = posts, count = 31 });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
