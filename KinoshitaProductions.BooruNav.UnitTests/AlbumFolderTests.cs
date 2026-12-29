using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using NSubstitute;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class AlbumFolderTests
{
    private static readonly Uri Image = new("https://a.hitomi.la/webp/page.webp");
    private static readonly NozomiMedia Page = new(Image, Image, Image, false, 800, 1000, "webp") { HasOriginal = true };

    private static NozomiPost Album(string? title) =>
        new(1234, [Page, Page], []) { SiteId = BooruSite.Hitomi.Id, Title = title };

    [Fact]
    public void Hitomi_albums_get_a_folder_named_by_id_and_a_safe_title()
    {
        DownloadFileNames.AlbumFolder(Album("Cool: Album / Part 2?. ")).ShouldBe("hitomi.la-1234 Cool Album Part 2");
        DownloadFileNames.AlbumFolder(Album(null)).ShouldBe("hitomi.la-1234");
        DownloadFileNames.AlbumFolder(Album(new string('a', 200)))!.Length.ShouldBe("hitomi.la-1234 ".Length + 80);
        DownloadFileNames.AlbumFolder(new NozomiPost(1, [Page], [])).ShouldBeNull();
        var nhentai = new NozomiPost(77, [Page, Page], []) { SiteId = BooruSite.Nhentai.Id, Title = "Name" };
        DownloadFileNames.AlbumFolder(nhentai).ShouldBe("nhentai.net-77 Name");
        DownloadFileNames.AlbumId("nhentai.net-77 Name").ShouldBe("77");
    }

    [Fact]
    public async Task Files_inside_album_folders_count_as_downloaded()
    {
        var token = TestContext.Current.CancellationToken;
        var post = Album("Title");
        var directory = Directory.CreateTempSubdirectory("booruchan-album-");
        try
        {
            var album = Directory.CreateDirectory(Path.Combine(directory.FullName, DownloadFileNames.AlbumFolder(post)!));
            await File.WriteAllTextAsync(Path.Combine(album.FullName, DownloadFileNames.Canonical(post, Page, 2)), "page", token);
            var other = Directory.CreateDirectory(Path.Combine(directory.FullName, "unrelated"));
            await File.WriteAllTextAsync(Path.Combine(other.FullName, DownloadFileNames.Canonical(post, Page, 1)), "page", token);

            var files = await DownloadFolderFiles.ReadAsync(Substitute.For<IStorageFolder>(), directory.FullName, token);
            files.Contains(post, Page, 2).ShouldBeTrue();
            files.Contains(post, Page, 1).ShouldBeFalse();
        }
        finally { directory.Delete(recursive: true); }
    }
}
