using System.Reflection;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Mcp;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public class McpTests
{
    [Fact]
    public void Download_folder_uses_the_bookmark_format_the_app_reads()
    {
        const string folder = @"E:\Coração\BooruLuma";
        var encode = typeof(Avalonia.Platform.Storage.IStorageFolder).Assembly
            .GetType("Avalonia.Platform.Storage.FileIO.StorageBookmarkHelper")!
            .GetMethod("EncodeBclBookmark", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

        DownloadFolder.Encode(folder).ShouldBe(encode.Invoke(null, [folder]));
        DownloadFolder.Decode(DownloadFolder.Encode(folder)).ShouldBe(folder);
        DownloadFolder.Decode("not a bookmark").ShouldBeNull();
    }

    [Fact]
    public void Download_folder_is_created_and_read_back()
    {
        var root = Directory.CreateTempSubdirectory("booru-mcp-").FullName;
        try
        {
            var settings = Path.Combine(root, "data", "download-folder.txt");
            var folder = Path.Combine(root, "BooruLuma");
            DownloadFolder.Write(settings, folder);
            Directory.Exists(folder).ShouldBeTrue();
            DownloadFolder.Read(settings).ShouldBe(folder);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Pick_counts_only_accepted_files()
    {
        var media = new NozomiMedia(new("https://a/t"), new("https://a/p"), new("https://a/m.png"), false, 1, 1, "png");
        var posts = Enumerable.Range(1, 9).Select(id => new NozomiPost((uint)id, [media], []));
        var picked = new List<uint>();
        await foreach (var item in BooruTools.Pick(BulkMediaDownload.FromPosts(posts), 2, item => item.Post.Id % 3 == 0))
            picked.Add(item.Post.Id);
        picked.ShouldBe([3u, 6u]);
    }

    [Fact]
    public void Sites_match_by_exact_name_before_prefix()
    {
        BooruSite[] sites = [BooruSite.KonachanSafe, BooruSite.Konachan];
        BooruTools.Find(sites, "konachan.com").ShouldBe(BooruSite.Konachan);
        BooruTools.Find(sites, "kona").ShouldBe(BooruSite.KonachanSafe);
        BooruTools.Find(sites, "pixiv").ShouldBeNull();
    }
}

public class McpHttpTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly ModelContextProtocol.Protocol.Implementation Info = new() { Name = "test", Version = "1" };

    [Theory]
    [InlineData(null)]
    [InlineData("curta")]
    public void Http_refuses_to_start_without_a_strong_token(string? token) =>
        Should.Throw<InvalidOperationException>(() => HttpHost.Create(0, token, Info, ""));

    [Fact]
    public async Task Http_requires_the_token_and_hides_the_folder_tool()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        await using var app = HttpHost.Create(port, Token, Info, "");
        await app.StartAsync(cancellation);
        using var client = new HttpClient();

        async Task<HttpResponseMessage> Send(string? authorization)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://localhost:{port}/mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
                    System.Text.Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
            return await client.SendAsync(request, cancellation);
        }

        (await Send(null)).StatusCode.ShouldBe(System.Net.HttpStatusCode.Unauthorized);
        (await Send("Bearer " + Token + "x")).StatusCode.ShouldBe(System.Net.HttpStatusCode.Unauthorized);
        var tools = await (await Send("Bearer " + Token)).Content.ReadAsStringAsync(cancellation);
        tools.ShouldContain("download_search");
        tools.ShouldNotContain("set_download_folder");
    }
}
