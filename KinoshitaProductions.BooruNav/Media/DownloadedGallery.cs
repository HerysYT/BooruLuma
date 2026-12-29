using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;

namespace KinoshitaProductions.BooruNav.Media;

/// <summary>Folder handle and optional local path resolved without prompting the user.</summary>
public sealed record DownloadedGalleryFolder(IStorageFolder? Folder, string? LocalPath) : IDisposable
{
    public void Dispose() => DownloadFileNames.Release(Folder);
}

/// <summary>A single downloaded image or video stored either on disk or via an Android/SAF document.</summary>
public sealed class DownloadedMediaFile : IDisposable
{
    private IStorageFile? _storageFile;

    public DownloadedMediaFile(string name, Uri uri, string? localPath, bool isVideo, DateTimeOffset modifiedAt,
        IStorageFile? storageFile = null)
    {
        Name = name;
        Uri = uri;
        LocalPath = localPath;
        IsVideo = isVideo;
        ModifiedAt = modifiedAt;
        _storageFile = storageFile;
    }

    public string Name { get; }
    public Uri Uri { get; }
    public string? LocalPath { get; }
    public bool IsVideo { get; }
    public DateTimeOffset ModifiedAt { get; }

    public Task<Stream> OpenReadAsync()
    {
        if (LocalPath is not null)
            return Task.FromResult<Stream>(File.OpenRead(LocalPath));
        if (_storageFile is { } file)
            return file.OpenReadAsync();
        throw new FileNotFoundException("Downloaded media file is no longer available.", Name);
    }

    public void Dispose()
    {
        var file = Interlocked.Exchange(ref _storageFile, null);
        DownloadFileNames.Release(file);
    }
}

/// <summary>An item in the offline gallery: either a loose media file or an album subfolder.</summary>
public sealed class DownloadedGalleryItem : IDisposable
{
    public DownloadedGalleryItem(IReadOnlyList<DownloadedMediaFile> pages, bool isAlbum, DateTimeOffset modifiedAt,
        string sortName)
    {
        if (pages.Count == 0)
            throw new ArgumentException("A gallery item must have at least one page.", nameof(pages));
        Pages = pages;
        IsAlbum = isAlbum;
        ModifiedAt = modifiedAt;
        SortName = sortName;
    }

    public IReadOnlyList<DownloadedMediaFile> Pages { get; }
    public bool IsAlbum { get; }
    public DownloadedMediaFile Cover => Pages[0];
    public bool IsVideo => !IsAlbum && Cover.IsVideo;
    public int PageCount => Pages.Count;
    public DateTimeOffset ModifiedAt { get; }
    public string SortName { get; }

    public void Dispose()
    {
        foreach (var page in Pages)
            page.Dispose();
    }
}

/// <summary>Snapshot of the download folder contents. Disposing releases all underlying storage handles.</summary>
public sealed class DownloadedGallerySnapshot(IReadOnlyList<DownloadedGalleryItem> items) : IDisposable
{
    public static DownloadedGallerySnapshot Empty { get; } = new([]);

    public IReadOnlyList<DownloadedGalleryItem> Items { get; } = items;

    public void Dispose()
    {
        foreach (var item in Items)
            item.Dispose();
    }
}

/// <summary>Lists supported downloaded media files and one level of album subfolders off the UI thread.</summary>
public static class DownloadedGallery
{
    public static Task<DownloadedGallerySnapshot> ReadAsync(IStorageFolder? folder, string? localPath,
        CancellationToken token)
    {
        if (localPath is not null)
            return ReadLocalAsync(localPath, token);
        if (folder is null)
            return Task.FromResult(DownloadedGallerySnapshot.Empty);
        return ReadStorageAsync(folder, token);
    }

    public static Task<DownloadedGallerySnapshot> ReadLocalAsync(string localPath, CancellationToken token) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(localPath))
                return DownloadedGallerySnapshot.Empty;

            var items = new List<DownloadedGalleryItem>();
            var root = new DirectoryInfo(localPath);
            foreach (var entry in root.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry is FileInfo file)
                {
                    if (!DownloadFileNames.IsSupportedMedia(file.Name))
                        continue;
                    var modified = SafeLastWriteUtc(file);
                    var media = new DownloadedMediaFile(file.Name, new Uri(file.FullName), file.FullName,
                        DownloadFileNames.IsVideo(file.Name), modified);
                    items.Add(new DownloadedGalleryItem([media], isAlbum: false, modified, file.Name));
                }
                else if (entry is DirectoryInfo dir)
                {
                    var pages = ReadLocalAlbumPages(dir, token);
                    if (pages.Count == 0)
                        continue;
                    var modified = SafeLastWriteUtc(dir);
                    foreach (var page in pages)
                    {
                        if (page.ModifiedAt > modified)
                            modified = page.ModifiedAt;
                    }
                    items.Add(new DownloadedGalleryItem(pages, isAlbum: true, modified, dir.Name));
                }
            }

            SortNewestFirst(items);
            return new DownloadedGallerySnapshot(items);
        }, token);

    private static List<DownloadedMediaFile> ReadLocalAlbumPages(DirectoryInfo directory, CancellationToken token)
    {
        var pages = new List<DownloadedMediaFile>();
        try
        {
            foreach (var file in directory.EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                if (!DownloadFileNames.IsSupportedMedia(file.Name))
                    continue;
                pages.Add(new DownloadedMediaFile(file.Name, new Uri(file.FullName), file.FullName,
                    DownloadFileNames.IsVideo(file.Name), SafeLastWriteUtc(file)));
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            Trace.TraceWarning("Unable to inspect album subfolder: {0}", error.GetType().Name);
            return [];
        }

        pages.Sort((a, b) => NaturalNameComparer.Instance.Compare(a.Name, b.Name));
        return pages;
    }

    private static DateTimeOffset SafeLastWriteUtc(FileSystemInfo info)
    {
        try { return new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero); }
        catch (Exception) { return DateTimeOffset.MinValue; }
    }

    private static Task<DownloadedGallerySnapshot> ReadStorageAsync(IStorageFolder folder, CancellationToken token) =>
        Task.Run(async () =>
        {
            var items = new List<DownloadedGalleryItem>();
            try
            {
                await foreach (var entry in folder.GetItemsAsync().WithCancellation(token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    if (entry is IStorageFile file)
                    {
                        if (!DownloadFileNames.IsSupportedMedia(file.Name))
                        {
                            DownloadFileNames.Release(file);
                            continue;
                        }

                        var modified = await SafeModifiedAsync(file).ConfigureAwait(false);
                        var media = new DownloadedMediaFile(file.Name, file.Path, localPath: null,
                            DownloadFileNames.IsVideo(file.Name), modified, file);
                        items.Add(new DownloadedGalleryItem([media], isAlbum: false, modified, file.Name));
                    }
                    else if (entry is IStorageFolder subfolder)
                    {
                        try
                        {
                            var folderModified = await SafeModifiedAsync(subfolder).ConfigureAwait(false);
                            var pages = await ReadStorageAlbumPagesAsync(subfolder, token).ConfigureAwait(false);
                            if (pages.Count == 0)
                                continue;
                            var modified = folderModified;
                            foreach (var page in pages)
                            {
                                if (page.ModifiedAt > modified)
                                    modified = page.ModifiedAt;
                            }
                            items.Add(new DownloadedGalleryItem(pages, isAlbum: true, modified, subfolder.Name));
                        }
                        finally
                        {
                            DownloadFileNames.Release(subfolder);
                        }
                    }
                    else
                    {
                        DownloadFileNames.Release(entry);
                    }
                }

                SortNewestFirst(items);
                return new DownloadedGallerySnapshot(items);
            }
            catch
            {
                foreach (var item in items)
                    item.Dispose();
                throw;
            }
        }, token);

    private static async Task<List<DownloadedMediaFile>> ReadStorageAlbumPagesAsync(IStorageFolder subfolder,
        CancellationToken token)
    {
        var pages = new List<DownloadedMediaFile>();
        try
        {
            await foreach (var entry in subfolder.GetItemsAsync().WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (entry is IStorageFile file && DownloadFileNames.IsSupportedMedia(file.Name))
                {
                    var modified = await SafeModifiedAsync(file).ConfigureAwait(false);
                    pages.Add(new DownloadedMediaFile(file.Name, file.Path, localPath: null,
                        DownloadFileNames.IsVideo(file.Name), modified, file));
                }
                else
                {
                    DownloadFileNames.Release(entry);
                }
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var page in pages)
                page.Dispose();
            throw;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to inspect album subfolder: {0}", error.GetType().Name);
            foreach (var page in pages)
                page.Dispose();
            return [];
        }

        pages.Sort((a, b) => NaturalNameComparer.Instance.Compare(a.Name, b.Name));
        return pages;
    }

    private static async Task<DateTimeOffset> SafeModifiedAsync(IStorageItem item)
    {
        try
        {
            var properties = await item.GetBasicPropertiesAsync().ConfigureAwait(false);
            return properties.DateModified ?? properties.DateCreated ?? DateTimeOffset.MinValue;
        }
        catch (Exception)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static void SortNewestFirst(List<DownloadedGalleryItem> items)
    {
        items.Sort((a, b) =>
        {
            var byDate = b.ModifiedAt.CompareTo(a.ModifiedAt);
            return byDate != 0 ? byDate : NaturalNameComparer.Instance.Compare(b.SortName, a.SortName);
        });
    }
}

/// <summary>Natural numeric sorting so album pages order as 1, 2, 10 instead of 1, 10, 2.</summary>
internal sealed class NaturalNameComparer : IComparer<string>
{
    public static NaturalNameComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int ix = 0, iy = 0;
        while (ix < x.Length && iy < y.Length)
        {
            if (char.IsAsciiDigit(x[ix]) && char.IsAsciiDigit(y[iy]))
            {
                var startX = ix;
                while (ix < x.Length && char.IsAsciiDigit(x[ix])) ix++;
                var startY = iy;
                while (iy < y.Length && char.IsAsciiDigit(y[iy])) iy++;

                var spanX = x.AsSpan(startX, ix - startX).TrimStart('0');
                var spanY = y.AsSpan(startY, iy - startY).TrimStart('0');
                var cmp = spanX.Length.CompareTo(spanY.Length);
                if (cmp == 0)
                    cmp = spanX.CompareTo(spanY, StringComparison.Ordinal);
                if (cmp == 0)
                    cmp = (ix - startX).CompareTo(iy - startY);
                if (cmp != 0)
                    return cmp;
            }
            else
            {
                var cx = char.ToUpperInvariant(x[ix]);
                var cy = char.ToUpperInvariant(y[iy]);
                if (cx != cy)
                    return cx.CompareTo(cy);
                ix++;
                iy++;
            }
        }

        return (x.Length - ix).CompareTo(y.Length - iy);
    }
}
