using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Media;
using NSubstitute;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class DownloadFolderStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "BooruNav-folder-tests", Guid.NewGuid().ToString("N"));
    private const string AndroidBookmark = "content://com.android.externalstorage.documents/tree/primary%3ADownload%2FBooru%E3%81%A1%E3%82%83%E3%82%93";
    private string StorePath => Path.Combine(_directory, "download-folder.txt");

    [Theory]
    [InlineData("pixiv.net-123", "123")]
    [InlineData("hitomi.la-456 A title", "456")]
    [InlineData("Holiday-789", null)]
    public void Album_folders_tell_the_post_they_belong_to(string folder, string? id) =>
        DownloadFileNames.AlbumId(folder).ShouldBe(id);

    [Fact]
    public async Task Content_folder_grant_round_trips_across_store_instances()
    {
        var picked = Substitute.For<IStorageFolder>();
        picked.CanBookmark.Returns(true);
        picked.SaveBookmarkAsync().Returns(AndroidBookmark);
        await new DownloadFolderStore(StorePath).RememberAsync(picked);

        var restored = Substitute.For<IStorageBookmarkFolder>();
        restored.Path.Returns(new Uri(AndroidBookmark));
        var children = Substitute.For<IAsyncEnumerable<IStorageItem>>();
        var entries = Substitute.For<IAsyncEnumerator<IStorageItem>>();
        children.GetAsyncEnumerator().Returns(entries);
        restored.GetItemsAsync().Returns(children);
        var provider = Substitute.For<IStorageProvider>();
        provider.OpenFolderBookmarkAsync(AndroidBookmark).Returns(restored);
        using var folder = await new DownloadFolderStore(StorePath).RestoreAsync(provider);

        folder.ShouldBeSameAs(restored);
        await provider.Received(1).OpenFolderBookmarkAsync(AndroidBookmark);
        await provider.DidNotReceiveWithAnyArgs().TryGetFolderFromPathAsync(default!);
        Directory.GetFiles(_directory, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public async Task Revoked_folder_grant_is_disposed_and_requires_selection_again()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(StorePath, AndroidBookmark, TestContext.Current.CancellationToken);
        var restored = Substitute.For<IStorageBookmarkFolder>();
        restored.Path.Returns(new Uri(AndroidBookmark));
        var children = Substitute.For<IAsyncEnumerable<IStorageItem>>();
        var entries = Substitute.For<IAsyncEnumerator<IStorageItem>>();
        entries.MoveNextAsync().Returns(new ValueTask<bool>(Task.FromException<bool>(new UnauthorizedAccessException())));
        children.GetAsyncEnumerator().Returns(entries);
        restored.GetItemsAsync().Returns(children);
        var provider = Substitute.For<IStorageProvider>();
        provider.OpenFolderBookmarkAsync(AndroidBookmark).Returns(restored);

        (await new DownloadFolderStore(StorePath).RestoreAsync(provider)).ShouldBeNull();
        restored.Received(1).Dispose();
    }

    [Fact]
    public async Task Denied_bookmark_does_not_erase_the_existing_destination()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(StorePath, AndroidBookmark, TestContext.Current.CancellationToken);
        var picked = Substitute.For<IStorageFolder>();
        picked.CanBookmark.Returns(true);
        picked.SaveBookmarkAsync().Returns((string?)null);

        await Should.ThrowAsync<UnauthorizedAccessException>(new DownloadFolderStore(StorePath).RememberAsync(picked));

        (await File.ReadAllTextAsync(StorePath, TestContext.Current.CancellationToken)).ShouldBe(AndroidBookmark);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Content_grant_can_be_checked_without_listing_children(bool granted)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(StorePath, AndroidBookmark, TestContext.Current.CancellationToken);
        var restored = Substitute.For<IStorageBookmarkFolder>();
        var address = new Uri(AndroidBookmark);
        restored.Path.Returns(address);
        var provider = Substitute.For<IStorageProvider>();
        provider.OpenFolderBookmarkAsync(AndroidBookmark).Returns(restored);
        var store = new DownloadFolderStore(StorePath, candidate => granted && candidate == address);

        using var result = await store.RestoreAsync(provider);

        if (granted)
            result.ShouldBeSameAs(restored);
        else
        {
            result.ShouldBeNull();
            restored.Received(1).Dispose();
        }
        restored.DidNotReceive().GetItemsAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
