using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    private readonly GallerySessionStore? _gallerySessionStore;
    private readonly Dictionary<uint, int> _postPageOffsets = new();
    private GallerySession? _gallerySession;
    private GallerySession? _pendingSessionSave;
    private Task _sessionWrite = Task.CompletedTask;
    private bool _sessionWriterRunning;
    private int _galleryGeneration;
    private int? _resumeTileIndex;
    private double _resumeRowFraction;

    public bool IsRestoringGallery { get; private set; }
    public int GalleryResumeVersion { get; private set; }

    private void BeginGallerySession(GallerySession? saved)
    {
        ++_galleryGeneration;
        _resumeTileIndex = null;
        SetRestoringGallery(saved is not null);
        _postPageOffsets.Clear();
        _gallerySession = saved ?? new GallerySession(ActiveSite.Id, _activeQuery, AspectFilter: (int)AspectFilter)
        {
            GroupDuplicates = GroupDuplicates, PopularFirst = PopularFirst
        };
        if (saved is null) QueueSessionSave();
    }

    // Called only after the authorized source catalog is loaded. A stale session cannot add a source.
    private async Task<bool> RestoreLastGalleryAsync()
    {
        if (_galleryGeneration != 0) return true;
        if (_gallerySessionStore is null) return false;
        var generation = _galleryGeneration;
        var draft = Query;
        GallerySession? saved;
        try { saved = await _gallerySessionStore.LoadAsync(); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to read gallery session: {0}", error.GetType().Name);
            return generation != _galleryGeneration || Query != draft || IsFavoritesView;
        }
        if (generation != _galleryGeneration || Query != draft || IsFavoritesView) return true;
        if (saved is null || Sites.FirstOrDefault(site => site.Id == saved.SiteId) is not { } source) return false;

        ActiveSite = source;
        Query = saved.Query;
        AspectFilter = (GalleryAspectFilter)saved.AspectFilter;
        // Duplicate grouping was removed from the UI (Herys, 13/12/2026): an old saved "on" must not come back.
        GroupDuplicates = false;
        PopularFirst = saved.PopularFirst;
        OnPropertyChanged(nameof(AspectFilter));
        OnPropertyChanged(nameof(PopularFirst));
        NotifyDuplicateFilter();
        // Capture the expected generation before starting I/O: a synchronous handler can release
        // a waiting continuation as soon as the first request starts.
        generation = _galleryGeneration + 1;
        await SearchCoreAsync(saved);
        if (generation != _galleryGeneration) return true;

        // Deleted posts / pages must not trigger a walk through the entire remote library.
        if (_visibleSearchTiles.Count == 0 && saved.PageOffset > 0 && !LoadFailed && !RequiresCredentials &&
            AspectFilter != GalleryAspectFilter.None && (!SupportsRatings || ContentRatings.GetSelection(ActiveSite) != ContentRatingFilter.None))
        {
            _nextOffset = 0;
            _firstOffset = 0;
            _tiles.Clear();
            _visibleSearchTiles.Clear();
            _seen.Clear();
            _activeSearch?.ResetExhausted();
            _postPageOffsets.Clear();
            RebuildRows();
            NotifyPreviousPageState();
            HasMore = true;
            await LoadNextAsync();
            if (generation != _galleryGeneration) return true;
        }

        if (LoadFailed || RequiresCredentials || _visibleSearchTiles.Count == 0 || IsFavoritesView)
        {
            SetRestoringGallery(false);
            return true;
        }

        var anchor = FindSearchTileIndex(saved.PostId);
        if (anchor < 0) anchor = Math.Min(saved.IndexInPage, _visibleSearchTiles.Count - 1);
        var anchorId = _visibleSearchTiles[anchor].Post.Id;
        // Provide room to scroll upward immediately, even when the saved post starts its page.
        // Earlier pages continue loading only as the reader moves toward the top.
        await LoadPreviousCoreAsync(maxPages: 1, preservePosition: false);
        if (generation != _galleryGeneration) return true;
        anchor = Math.Max(0, FindSearchTileIndex(anchorId));
        // One following page gives the viewport room to place a near-bottom anchor at the top.
        if (HasMore && _visibleSearchTiles.Count - anchor < Columns * 4)
        {
            await LoadNextAsync();
            if (generation != _galleryGeneration) return true;
            anchor = Math.Max(0, FindSearchTileIndex(anchorId));
        }
        _resumeTileIndex = anchor;
        _resumeRowFraction = saved.RowFraction;
        ++GalleryResumeVersion;
        OnPropertyChanged(nameof(GalleryResumeVersion));
        return true;
    }

    public void ApplyPendingGalleryPosition(Action<int, double> apply)
    {
        if (_resumeTileIndex is not { } index || IsFavoritesView) return;
        _resumeTileIndex = null;
        apply(index, _resumeRowFraction);
        SetRestoringGallery(false);
        CaptureGalleryPosition(index, _resumeRowFraction);
    }

    public void PrepareGalleryPositionForView()
    {
        if (IsRestoringGallery || IsFavoritesView || _gallerySession?.PostId is not { } postId) return;
        var index = FindSearchTileIndex(postId);
        if (index < 0) return;
        _resumeTileIndex = index;
        _resumeRowFraction = _gallerySession.RowFraction;
        SetRestoringGallery(true);
        ++GalleryResumeVersion;
        OnPropertyChanged(nameof(GalleryResumeVersion));
    }

    public void CaptureGalleryPosition(int firstVisibleTile, double rowFraction)
    {
        if (IsRestoringGallery || IsFavoritesView || _gallerySession is null || _visibleSearchTiles.Count == 0 ||
            _gallerySession.SiteId != ActiveSite.Id || !double.IsFinite(rowFraction)) return;
        var index = Math.Clamp(firstVisibleTile, 0, _visibleSearchTiles.Count - 1);
        var post = SearchAnchorPost(_visibleSearchTiles[index]);
        if (!_postPageOffsets.TryGetValue(post.Id, out var page)) return;
        var pageIndex = _visibleSearchTiles.Take(index)
            .Count(tile => _postPageOffsets.GetValueOrDefault(SearchAnchorPost(tile).Id, -1) == page);
        var next = _gallerySession with { PageOffset = page, PostId = post.Id, IndexInPage = pageIndex,
            RowFraction = Math.Clamp(rowFraction, 0, 0.999999), AspectFilter = (int)AspectFilter,
            GroupDuplicates = GroupDuplicates, PopularFirst = PopularFirst };
        if (_gallerySession == next) return;
        _gallerySession = next;
        QueueSessionSave();
    }

    private Nozomi.NozomiPost SearchAnchorPost(GalleryTile tile) =>
        _duplicateGroupsByPost.TryGetValue(tile.Post.Id, out var group) ? group.Copies[0].Post : tile.Post;

    private void CancelGalleryRestore()
    {
        ++_galleryGeneration;
        _resumeTileIndex = null;
        SetRestoringGallery(false);
    }

    private void SetRestoringGallery(bool value)
    {
        if (IsRestoringGallery == value) return;
        IsRestoringGallery = value;
        OnPropertyChanged(nameof(IsRestoringGallery));
    }

    private void QueueSessionSave()
    {
        if (_gallerySessionStore is null || _gallerySession is null) return;
        _pendingSessionSave = _gallerySession;
        if (_sessionWriterRunning) return;
        _sessionWriterRunning = true;
        _sessionWrite = WriteSessionAsync();
    }

    private async Task WriteSessionAsync()
    {
        try
        {
            while (_pendingSessionSave is { } value)
            {
                _pendingSessionSave = null;
                try { await _gallerySessionStore!.SaveAsync(value); }
                catch (Exception error) { Trace.TraceWarning("Unable to save gallery session: {0}", error.GetType().Name); }
                // Coalesce scroll events while keeping a recent anchor if Android kills the process.
                await Task.Delay(200);
            }
        }
        finally { _sessionWriterRunning = false; }
    }

    public Task FlushGallerySessionAsync() => _sessionWrite;

    public void SaveGallerySessionCheckpoint()
    {
        if (_gallerySessionStore is null || _gallerySession is null) return;
        _pendingSessionSave = null;
        try { _gallerySessionStore.SaveCheckpoint(_gallerySession); }
        catch (Exception error) { Trace.TraceWarning("Unable to checkpoint gallery session: {0}", error.GetType().Name); }
    }
}
