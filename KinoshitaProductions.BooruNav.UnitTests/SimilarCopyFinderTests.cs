using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Nozomi;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public class SimilarCopyFinderTests
{
    [Fact]
    public async Task Reported_video_hash_is_only_a_suggestion_sorted_by_resolution_without_network()
    {
        using var client = new HttpClient(new NoNetwork());
        using var loader = new ImageLoader(client);
        var selected = Video(1, 720);
        var candidates = new[] { Video(2, 720), Video(3, 1080), Video(4, 720, "different") };

        var result = await Find(selected, candidates, loader, CancellationToken.None);

        result.Count.ShouldBe(2);
        result[0].Id.ShouldBe(3u);
        result[1].Id.ShouldBe(2u);
    }

    [Fact]
    public async Task Shared_creator_profile_cannot_establish_video_similarity()
    {
        using var client = new HttpClient(new NoNetwork());
        using var loader = new ImageLoader(client);
        var selected = Video(1, 720, null) with { OriginalSource = "https://x.com/artist" };
        var other = Video(2, 720, null) with { OriginalSource = "https://x.com/artist" };

        (await Find(selected, [other], loader, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancellation_stops_scan_without_network()
    {
        using var client = new HttpClient(new NoNetwork());
        using var loader = new ImageLoader(client);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => Find(Video(1, 720), [Video(2, 720)], loader, cancel.Token));
    }

    private static NozomiPost Video(uint id, int height, string? hash = "samehash")
    {
        var url = new Uri($"https://example.com/{id}.mp4");
        return new NozomiPost(id, [new NozomiMedia(url, url, url, true, height * 16 / 9, height, "mp4")
        {
            ReportedFileHash = hash
        }], []);
    }

    private static Task<IReadOnlyList<NozomiPost>> Find(NozomiPost selected,
        IReadOnlyList<NozomiPost> candidates, ImageLoader loader, CancellationToken token)
    {
        var finder = typeof(ImageLoader).Assembly.GetType("KinoshitaProductions.BooruNav.Gallery.SimilarCopyFinder")!;
        return (Task<IReadOnlyList<NozomiPost>>)finder.GetMethod("FindAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [selected, candidates, loader, token])!;
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("A similarity scan must use cached thumbnails only.");
    }
}
