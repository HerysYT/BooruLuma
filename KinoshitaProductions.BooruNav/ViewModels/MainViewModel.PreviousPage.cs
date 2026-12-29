using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    private int _firstOffset;
    private bool _previousPageNeedsAction;

    public bool CanLoadPrevious => _firstOffset > 0 && !IsFavoritesView &&
        AspectFilter != GalleryAspectFilter.None && !RequiresCredentials;
    public bool ShowPreviousPageAction => CanLoadPrevious && _previousPageNeedsAction;

    public Task LoadPreviousAsync() => LoadPreviousCoreAsync(maxPages: 3, preservePosition: true);

    private async Task LoadPreviousCoreAsync(int maxPages, bool preservePosition)
    {
        if (!CanLoadPrevious || _request is not null || preservePosition && IsRestoringGallery) return;

        using var request = new CancellationTokenSource();
        _request = request;
        var generation = _galleryGeneration;
        var firstOffset = _firstOffset;
        var incoming = new List<(NozomiPost Post, int Offset)>();
        var incomingIds = new HashSet<(string SiteId, uint Id)>();
        var failed = false;
        IsLoading = true;
        _previousPageNeedsAction = false;
        NotifyPreviousPageState();
        try
        {
            for (var checkedPages = 0; checkedPages < maxPages && firstOffset > 0; checkedPages++)
            {
                var site = ActiveSite;
                var search = _activeSearch ??= await PrepareSearchAsync(site, _activeQuery, PopularFirst,
                    forBulkDownload: false, request.Token);
                var count = site.Engine == BooruEngine.Nozomi ? Math.Min(firstOffset, _activeQuery.Length > 0 ? 64 : 48) : 1;
                var offset = firstOffset - count;
                var pageSize = site.Engine == BooruEngine.Nozomi ? count : 30;
                var page = site.Engine == BooruEngine.Nozomi
                    ? await search.ReadPageAsync(offset, pageSize, request.Token)
                    : await new DownloadRetry().ExecuteAsync(token => search.ReadPageAsync(offset, pageSize, token), request.Token);
                if (_request != request || generation != _galleryGeneration) return;

                var posts = page.Posts.Where(post => !_seen.Contains((post.SiteId, post.Id)) &&
                    incomingIds.Add((post.SiteId, post.Id))).ToArray();
                incoming.InsertRange(0, posts.Select(post => (post, offset)));
                firstOffset = offset;
                if (posts.Any(post => !IsPostBlocked(post) && MatchesAspect(post))) break;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to load earlier gallery results: {0}", error.GetType().Name);
            failed = true;
        }
        finally
        {
            if (_request == request)
            {
                if (generation == _galleryGeneration && !request.IsCancellationRequested)
                {
                    var anchorId = _gallerySession?.PostId ?? _visibleSearchTiles.FirstOrDefault()?.Post.Id;
                    var fraction = _gallerySession?.RowFraction ?? 0;
                    var visibleAdded = incoming.Any(entry => !IsPostBlocked(entry.Post) && MatchesAspect(entry.Post));
                    if (preservePosition && visibleAdded) SetRestoringGallery(true);
                    var tiles = new List<GalleryTile>(incoming.Count);
                    foreach (var (post, offset) in incoming)
                    {
                        _seen.Add((post.SiteId, post.Id));
                        _postPageOffsets[post.Id] = offset;
                        var tile = new GalleryTile(post) { IsFavorite = _favoriteIds.Contains((post.SiteId, post.Id)) };
                        UpdateTileDownloadState(tile);
                        tiles.Add(tile);
                    }
                    _firstOffset = firstOffset;
                    _tiles.InsertRange(0, tiles);
                    if (visibleAdded) RebuildRows();
                    _previousPageNeedsAction = failed || !visibleAdded;
                    NotifyPreviousPageState();
                    UpdateSearchResultsStatus();
                    if (preservePosition && visibleAdded)
                    {
                        _resumeTileIndex = Math.Max(0, FindSearchTileIndex(anchorId));
                        _resumeRowFraction = fraction;
                        ++GalleryResumeVersion;
                        OnPropertyChanged(nameof(GalleryResumeVersion));
                    }
                }
                _request = null;
                IsLoading = false;
            }
        }
    }

    private void NotifyPreviousPageState()
    {
        OnPropertyChanged(nameof(CanLoadPrevious));
        OnPropertyChanged(nameof(ShowPreviousPageAction));
    }
}
