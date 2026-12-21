using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using NSubstitute;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class DownloadFolderResponsivenessTests
{
    private static readonly Uri Image = new("https://images.example/post.webp");
    private static readonly NozomiMedia Media = new(Image, Image, Image, false, 800, 1000, "webp") { HasOriginal = true };

    [Fact]
    public async Task A_synchronous_document_provider_does_not_block_the_calling_thread()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var folder = Substitute.For<IStorageFolder>();
        var file = Substitute.For<IStorageFile>();
        file.Name.Returns("nozomi-72.webp");
        folder.GetItemsAsync().Returns(Items());

        async IAsyncEnumerable<IStorageItem> Items()
        {
            entered.TrySetResult();
            // Some SAF implementations block before their first asynchronous suspension.
            release.Wait(TimeSpan.FromSeconds(5));
            yield return file;
            await Task.CompletedTask;
        }

        Task<DownloadFolderFiles>? read = null;
        try
        {
            read = DownloadFolderFiles.ReadAsync(folder, null, TestContext.Current.CancellationToken);
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            read.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.Set();
            if (read is not null) await read;
        }

        (await read!).Contains(new NozomiPost(72, [Media], []), Media, null).ShouldBeTrue();
        file.Received(1).Dispose();
        await file.DidNotReceive().GetBasicPropertiesAsync();
    }

    [Fact]
    public async Task Cancellation_stops_a_provider_that_ignores_its_enumerator_token()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var folder = Substitute.For<IStorageFolder>();
        var first = Substitute.For<IStorageFile>();
        var second = Substitute.For<IStorageFile>();
        var third = Substitute.For<IStorageFile>();
        first.Name.Returns("nozomi-1.webp");
        second.Name.Returns("nozomi-2.webp");
        third.Name.Returns("nozomi-3.webp");
        first.When(file => file.Dispose()).Do(_ => cancellation.Cancel());
        folder.GetItemsAsync().Returns(Items());

        async IAsyncEnumerable<IStorageItem> Items()
        {
            yield return first;
            yield return second;
            yield return third;
            await Task.CompletedTask;
        }

        await Should.ThrowAsync<OperationCanceledException>(() => DownloadFolderFiles.ReadAsync(folder, null, cancellation.Token));

        first.Received(1).Dispose();
        second.Received(1).Dispose();
        third.DidNotReceive().Dispose();
    }

    [Fact]
    public void Shared_snapshot_handles_concurrent_queue_writes_and_gallery_reads()
    {
        var files = new DownloadFolderFiles();
        Parallel.For(1, 2001, new ParallelOptions { CancellationToken = TestContext.Current.CancellationToken }, index =>
        {
            var post = new NozomiPost((uint)index, [Media], []);
            files.Add(DownloadFileNames.Canonical(post, Media, null));
            files.Contains(post, Media, null).ShouldBeTrue();
        });

        for (uint id = 1; id <= 2000; id++)
            files.Contains(new NozomiPost(id, [Media], []), Media, null).ShouldBeTrue();
    }
}
