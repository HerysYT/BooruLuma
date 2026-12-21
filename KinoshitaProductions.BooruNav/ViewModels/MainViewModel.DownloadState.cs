using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    private DownloadFolderFiles _downloadedFiles = new();
    private readonly Dictionary<(string Site, uint Id), NozomiPost> _downloadAlbums = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQueuedDownloads))]
    [NotifyPropertyChangedFor(nameof(QueuedDownloadLabel))]
    private int _queuedDownloadCount;

    public bool HasQueuedDownloads => QueuedDownloadCount > 1;
    public string QueuedDownloadLabel => string.Format(_text.CurrentLanguage,
        _text.Get("Bulk_Queued"), QueuedDownloadCount - 1);

    public event EventHandler? DownloadFolderRefreshRequested;

    public void RequestDownloadFolderRefresh() => DownloadFolderRefreshRequested?.Invoke(this, EventArgs.Empty);

    public bool IsSelectedMediaDownloaded => SelectedPost is { NeedsAlbumDetails: false } post &&
        SelectedMedia is { } media && _downloadedFiles.Contains(post, media, HasMultipleMedia ? MediaNumber : null);

    public bool CanDownloadSelected => SelectedPost is { NeedsAlbumDetails: false } && SelectedMedia is not null &&
        !IsSelectedMediaDownloaded;

    internal void ReplaceDownloadedFiles(DownloadFolderFiles files)
    {
        _downloadedFiles = files;
        foreach (var tile in _tiles.Concat(_favoriteTiles))
            UpdateTileDownloadState(tile);
        PruneBulkSelection();
        NotifySelectedDownloadState();
    }

    internal void AddDownloadedFile(string fileName, NozomiPost? post)
        => AddDownloadedFiles([(fileName, post)]);

    internal void AddDownloadedFiles(IReadOnlyList<(string FileName, NozomiPost? Post)> completed)
    {
        var changed = new HashSet<(string Site, uint Id)>();
        var refreshAll = false;
        foreach (var (fileName, post) in completed)
        {
            _downloadedFiles.Add(fileName);
            if (post is null)
                refreshAll = true;
            else
            {
                changed.Add((post.SiteId, post.Id));
                RememberDownloadableAlbum(post, refreshTiles: false);
            }
        }

        foreach (var tile in _tiles.Concat(_favoriteTiles))
            if (refreshAll || changed.Contains((tile.Post.SiteId, tile.Post.Id)))
                UpdateTileDownloadState(tile);
        PruneBulkSelection();
        if (refreshAll || SelectedPost is { } selected && changed.Contains((selected.SiteId, selected.Id)))
            NotifySelectedDownloadState();
    }

    private void RefreshPostDownloadTiles(NozomiPost post)
    {
        foreach (var tile in _tiles.Concat(_favoriteTiles))
            if (tile.Post.SiteId == post.SiteId && tile.Post.Id == post.Id)
                UpdateTileDownloadState(tile);
    }

    private void RememberDownloadableAlbum(NozomiPost post, bool refreshTiles = true)
    {
        if (post.NeedsAlbumDetails || post.MediaItems.Count <= 1) return;
        var key = (post.SiteId, post.Id);
        if (_downloadAlbums.ContainsKey(key)) return;
        if (_downloadAlbums.Count >= 256)
            _downloadAlbums.Remove(_downloadAlbums.Keys.First());
        _downloadAlbums.Add(key, post);
        if (!refreshTiles) return;
        RefreshPostDownloadTiles(post);
        PruneBulkSelection();
    }

    private void UpdateTileDownloadState(GalleryTile tile)
    {
        var post = tile.Post.NeedsAlbumDetails
            ? _downloadAlbums.GetValueOrDefault((tile.Post.SiteId, tile.Post.Id))
            : tile.Post;
        if (post is null || post.MediaItems.Count == 0)
        {
            tile.IsDownloaded = false;
            return;
        }

        for (int index = 0; index < post.MediaItems.Count; index++)
        {
            if (_downloadedFiles.Contains(post, post.MediaItems[index], post.MediaItems.Count > 1 ? index + 1 : null))
                continue;
            tile.IsDownloaded = false;
            return;
        }
        tile.IsDownloaded = true;
    }

    private void NotifySelectedDownloadState()
    {
        OnPropertyChanged(nameof(IsSelectedMediaDownloaded));
        OnPropertyChanged(nameof(CanDownloadSelected));
    }
}
