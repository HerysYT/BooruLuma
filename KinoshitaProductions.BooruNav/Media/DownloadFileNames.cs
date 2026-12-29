using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Media;

public static class DownloadFileNames
{
    public static string Canonical(NozomiPost post, NozomiMedia media, int? mediaNumber)
    {
        var name = Legacy(post, media, mediaNumber);
        if (BooruSite.IsDefault(post.SiteId))
            return name;
        var source = SHA256.HashData(Encoding.UTF8.GetBytes(post.SiteId));
        return Convert.ToHexString(source.AsSpan(0, 6)).ToLowerInvariant() + "-" + name;
    }

    public static string Legacy(NozomiPost post, NozomiMedia media, int? mediaNumber)
    {
        var host = Uri.TryCreate(post.SiteId, UriKind.Absolute, out var site) && site.Scheme is "http" or "https"
            ? site.IdnHost : "booru";
        var prefix = host.Equals("nozomi.la", StringComparison.OrdinalIgnoreCase) ? "nozomi" :
            string.Concat(host.Select(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-'
                ? character : '-')).Trim('.', '-');
        if (prefix.Length == 0) prefix = "booru";
        if (prefix.Length > 100) prefix = prefix[..100];

        var extension = Path.GetExtension(media.MediaUrl.AbsolutePath).ToLowerInvariant();
        if (!IsMediaExtension(extension, media.IsVideo))
            extension = "." + media.Extension.TrimStart('.').ToLowerInvariant();
        if (!IsMediaExtension(extension, media.IsVideo))
            extension = ".bin";

        var id = post.Id.ToString(CultureInfo.InvariantCulture);
        var suffix = mediaNumber.HasValue ? "-" + mediaNumber.Value.ToString(CultureInfo.InvariantCulture) : "";
        return prefix + "-" + id + suffix + extension;
    }

    private const string HitomiAlbumPrefix = "hitomi.la-";

    private const string PixivAlbumPrefix = "pixiv.net-";

    private const string NhentaiAlbumPrefix = "nhentai.net-";

    /// <summary>Album subfolder, or null for files saved directly in the download folder.</summary>
    public static string? AlbumFolder(NozomiPost post)
    {
        if (post.SiteId == BooruSite.Pixiv.Id && post.MediaItems.Count > 1)
            return PixivAlbumPrefix + post.Id.ToString(CultureInfo.InvariantCulture);
        var prefix = post.SiteId == BooruSite.Hitomi.Id ? HitomiAlbumPrefix
            : post.SiteId == BooruSite.Nhentai.Id && post.MediaItems.Count > 1 ? NhentaiAlbumPrefix : null;
        if (prefix is null) return null;
        var name = prefix + post.Id.ToString(CultureInfo.InvariantCulture);
        var title = string.Concat((post.Title ?? "").Select(character =>
            char.IsControl(character) || Path.GetInvalidFileNameChars().Contains(character) ||
            character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' ? ' ' : character));
        title = string.Join(' ', title.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (title.Length > 80) title = title[..80].TrimEnd();
        // Windows and Android document providers reject names ending in a dot or space.
        title = title.TrimEnd('.', ' ');
        return title.Length == 0 ? name : name + " " + title;
    }

    internal static bool IsAlbumFolder(string name) =>
        name.StartsWith(HitomiAlbumPrefix, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(PixivAlbumPrefix, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(NhentaiAlbumPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The post an album folder belongs to: "123" for "pixiv.net-123" or "hitomi.la-123 title".</summary>
    internal static string? AlbumId(string folder) => IsAlbumFolder(folder)
        ? folder[(folder.IndexOf('-', StringComparison.Ordinal) + 1)..].Split(' ')[0] : null;

    internal static IEnumerable<string> Candidates(NozomiPost post, NozomiMedia media, int? mediaNumber)
    {
        var canonical = Canonical(post, media, mediaNumber);
        yield return canonical;
        // Old single-file saves used the host alone. A custom subpath or port can share that host and post ID.
        if (!BooruSite.IsDefault(post.SiteId) && Uri.TryCreate(post.SiteId, UriKind.Absolute, out var site) &&
            site.IsDefaultPort && site.AbsolutePath == "/")
            yield return Legacy(post, media, mediaNumber);
    }

    public static async Task<string?> FindExistingAsync(IStorageFolder folder, string? localPath,
        NozomiPost post, NozomiMedia media, int? mediaNumber, CancellationToken token,
        DownloadFolderFiles? snapshot = null)
    {
        foreach (var canonical in Candidates(post, media, mediaNumber))
        {
            token.ThrowIfCancellationRequested();
            if (await ExistsAsync(folder, localPath, canonical).ConfigureAwait(false)) return canonical;
            if (snapshot?.Find(canonical) is { } previous &&
                !StringComparer.Ordinal.Equals(previous, canonical) &&
                await ExistsAsync(folder, localPath, previous).ConfigureAwait(false)) return previous;
        }
        return null;
    }

    private static async Task<bool> ExistsAsync(IStorageFolder folder, string? localPath, string name)
    {
        if (localPath is not null) return File.Exists(Path.Combine(localPath, name));
        if (App.DownloadDocumentExists is { } check && check(folder.Path, name) is { } exists) return exists;
        var file = await folder.GetFileAsync(name).ConfigureAwait(false);
        Release(file);
        return file is not null;
    }

    internal static void Release(IStorageItem? item)
    {
        try { item?.Dispose(); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to close a download folder item: {0}", error.GetType().Name);
        }
    }

    internal static bool IsImage(string fileName) => IsMediaExtension(Path.GetExtension(fileName).ToLowerInvariant(), isVideo: false);

    internal static bool IsVideo(string fileName) => IsMediaExtension(Path.GetExtension(fileName).ToLowerInvariant(), isVideo: true);

    internal static bool IsSupportedMedia(string fileName) => IsImage(fileName) || IsVideo(fileName);

    private static bool IsMediaExtension(string extension, bool isVideo) => isVideo
        ? extension is ".mp4" or ".webm" or ".m4v" or ".mov" or ".mkv" or ".avi" or ".ogv"
        : extension is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif" or ".bmp" or ".tif" or ".tiff" or ".jxl";
}

public sealed class DownloadFolderFiles
{
    private readonly object _sync = new();
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    public bool Add(string fileName)
    {
        if (Path.GetFileName(fileName) != fileName || fileName.IndexOfAny(['/', '\\']) >= 0)
            return false;

        var extension = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var suffix = stem.LastIndexOf(" (", StringComparison.Ordinal);
        lock (_sync)
        {
            if (suffix >= 0 && stem.EndsWith(')') && int.TryParse(stem.AsSpan(suffix + 2, stem.Length - suffix - 3),
                NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1)
                return _names.TryAdd(stem[..suffix] + extension, fileName);
            // A plain filename takes precedence over an older suffixed copy.
            bool added = !_names.ContainsKey(fileName);
            _names[fileName] = fileName;
            return added;
        }
    }

    internal string? Find(string name)
    {
        lock (_sync) return _names.GetValueOrDefault(name);
    }

    public bool Contains(NozomiPost post, NozomiMedia media, int? mediaNumber) =>
        DownloadFileNames.Candidates(post, media, mediaNumber).Any(name => Find(name) is not null);

    internal static Task<DownloadFolderFiles> ReadLocalAsync(string localPath, CancellationToken token) =>
        Task.Run(() =>
        {
            var files = new DownloadFolderFiles();
            foreach (var path in Directory.EnumerateFiles(localPath))
            {
                token.ThrowIfCancellationRequested();
                files.Add(Path.GetFileName(path));
            }
            // Album files live one level down; their canonical names stay unique per post and page.
            foreach (var album in Directory.EnumerateDirectories(localPath))
                if (DownloadFileNames.IsAlbumFolder(Path.GetFileName(album)))
                    foreach (var path in Directory.EnumerateFiles(album))
                    {
                        token.ThrowIfCancellationRequested();
                        files.Add(Path.GetFileName(path));
                    }
            return files;
        }, token);

    /// <summary>Opens the saved files with these names, including the ones inside album subfolders.</summary>
    public static Task<IReadOnlyDictionary<string, IStorageFile>> FindAsync(IStorageFolder folder,
        IReadOnlyCollection<string> names, CancellationToken token) => Task.Run(async () =>
    {
        var found = new Dictionary<string, IStorageFile>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await FindItemsAsync(folder, names.ToHashSet(StringComparer.OrdinalIgnoreCase), found, albums: true, token)
                .ConfigureAwait(false);
            return (IReadOnlyDictionary<string, IStorageFile>)found;
        }
        catch
        {
            foreach (var file in found.Values) DownloadFileNames.Release(file);
            throw;
        }
    }, token);

    private static async Task FindItemsAsync(IStorageFolder folder, HashSet<string> names,
        Dictionary<string, IStorageFile> found, bool albums, CancellationToken token)
    {
        await foreach (var item in folder.GetItemsAsync().WithCancellation(token).ConfigureAwait(false))
        {
            if (item is IStorageFile file && names.Contains(file.Name) && found.TryAdd(file.Name, file))
                continue;
            try
            {
                if (albums && item is IStorageFolder album && DownloadFileNames.AlbumId(album.Name) is { } id &&
                    names.Any(name => name.Contains("-" + id + "-", StringComparison.Ordinal) || name.Contains("-" + id + ".", StringComparison.Ordinal)))
                    await FindItemsAsync(album, names, found, albums: false, token).ConfigureAwait(false);
            }
            finally { DownloadFileNames.Release(item); }
        }
    }

    public static Task<DownloadFolderFiles> ReadAsync(IStorageFolder folder, string? localPath,
        CancellationToken token)
    {
        if (localPath is not null) return ReadLocalAsync(localPath, token);
        // Document providers may perform synchronous Binder queries before their first await.
        return Task.Run(async () =>
        {
            var files = new DownloadFolderFiles();
            await AddItemsAsync(folder, files, albums: true, token).ConfigureAwait(false);
            return files;
        }, token);
    }

    private static async Task AddItemsAsync(IStorageFolder folder, DownloadFolderFiles files, bool albums,
        CancellationToken token)
    {
        await foreach (var item in folder.GetItemsAsync().WithCancellation(token).ConfigureAwait(false))
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (item is IStorageFile) files.Add(item.Name);
                else if (albums && item is IStorageFolder album && DownloadFileNames.IsAlbumFolder(item.Name))
                    await AddItemsAsync(album, files, albums: false, token).ConfigureAwait(false);
            }
            finally { DownloadFileNames.Release(item); }
        }
    }
}
