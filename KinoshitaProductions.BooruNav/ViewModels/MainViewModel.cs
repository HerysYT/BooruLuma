using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly NozomiClient _client;
    private readonly ILocalizationService _text;
    private readonly BooruTagClient? _tags;
    private readonly List<GalleryTile> _tiles = new();
    private readonly List<GalleryTile> _visibleSearchTiles = new();
    private readonly List<GalleryTile> _visibleFavoriteTiles = new();
    private readonly HashSet<(string SiteId, uint Id)> _seen = new();
    private CancellationTokenSource? _request;
    private string _activeQuery = "";
    // Prepared multi-part search for _activeQuery. Kept for the whole search so its pages stay aligned.
    private MultiSearch? _activeSearch;
    private bool _queryWasCorrected;
    private string _searchStatus;
    private int _nextOffset;
    private int _mediaIndex;
    private int _selectedTileIndex = -1;
    private GalleryTile? _selectedTile;

    public MainViewModel(NozomiClient client, ILocalizationService text, FavoriteStore? favorites = null,
        RemoteBooruClient? remote = null, BooruCatalogStore? catalog = null, TagBlockStore? tagBlocks = null,
        SearchLibraryStore? searchLibrary = null, VideoPreferencesStore? videoPreferences = null,
        GallerySessionStore? gallerySession = null, BooruTagClient? tags = null)
    {
        _tags = tags;
        _client = client;
        _text = text;
        _favorites = favorites;
        _remote = remote;
        _catalog = catalog;
        _tagBlockStore = tagBlocks;
        _searchLibraryStore = searchLibrary;
        _videoPreferences = videoPreferences;
        _gallerySessionStore = gallerySession;
        _activeSite = remote is null ? BooruSite.Nozomi : BooruSite.Safebooru;
        _status = _searchStatus = _text.Get("Gallery_Ready");
    }

    public ObservableCollection<GalleryRow> Rows { get; } = new();
    public bool IsEmpty => Rows.Count == 0;
    public int Columns { get; private set; } = 4;
    [ObservableProperty] private string? _query = "";
    [ObservableProperty] private string _status;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private bool _loadFailed;
    [ObservableProperty] private bool _pageScanPaused;
    [ObservableProperty] private NozomiPost? _selectedPost;
    [ObservableProperty] private NozomiMedia? _selectedMedia;

    public bool ShowGalleryProgress => IsFavoritesView ? IsLoadingFavorites : IsLoading;
    public bool CanShowMore => HasMore && !IsFavoritesView && AspectFilter != GalleryAspectFilter.None;
    public bool HasMediaDetails => SelectedMedia is { Width: > 0, Height: > 0 };
    public string? MediaDetails => SelectedMedia is { } media ? $"{media.Width} × {media.Height}" : null;
    public int MediaNumber => _mediaIndex + 1;

    partial void OnHasMoreChanged(bool value) => OnPropertyChanged(nameof(CanShowMore));

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowGalleryProgress));

    public bool HasSelection => SelectedPost is not null;
    public string? SelectedSourceName => SelectedPost is { } post
        ? Sites.FirstOrDefault(site => site.Id == post.SiteId)?.Name ?? post.PostUrl.Host : null;
    public IReadOnlyList<string>? SelectedTags => SelectedPost?.Tags;
    public bool HasPreviousPost => _selectedTileIndex > 0;
    public bool HasNextPost => _selectedTileIndex >= 0 && _selectedTileIndex + 1 < VisibleTiles.Count;
    public bool HasMultipleMedia => SelectedPost?.MediaItems.Count > 1;
    public string MediaPosition => $"{_mediaIndex + 1} / {SelectedPost?.MediaItems.Count ?? 0}";
    public bool HasPreviousMedia => _mediaIndex > 0;
    public bool HasNextMedia => _mediaIndex + 1 < SelectedPost?.MediaItems.Count;
    public bool CanPlayVideo => SelectedMedia?.IsVideo == true &&
        (VideoPlayback.IsAvailable || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS());
    public bool CanOpenImage => SelectedPost is { NeedsAlbumDetails: false } && SelectedMedia is { IsVideo: false };
    public ImageRequest? SelectedPreview
    {
        get
        {
            if (SelectedMedia is not { } media) return null;
            var preview = PreviewRequest(media);
            return ShowOriginal && !media.IsVideo
                ? new ImageRequest(media.MediaUrl, preview.Url, media.Width, media.Height,
                    AnimateGif: Ugoira.Is(media.MediaUrl), IsOriginal: true)
                : _mediaIndex == 0 ? preview with { Replaces = _albumCover } : preview;
        }
    }

    /// <summary>True after the reader asks for the full file. Every newly opened media starts with its light preview.</summary>
    [ObservableProperty] private bool _showOriginal;

    public bool CanShowOriginal => !ShowOriginal && SelectedPost is { NeedsAlbumDetails: false } &&
        SelectedMedia is { HasOriginal: true } media &&
        (media.IsVideo ? media.VideoPreview is { } light && light.Url != media.MediaUrl : PreviewRequest(media).Url != media.MediaUrl);
    public bool CanShowOriginalImage => CanShowOriginal && SelectedMedia is { IsVideo: false };
    public bool CanShowOriginalVideo => CanShowOriginal && CanPlayVideo;

    partial void OnShowOriginalChanged(bool value)
    {
        OnPropertyChanged(nameof(CanShowOriginalImage));
        OnPropertyChanged(nameof(CanShowOriginalVideo));
        if (value)
            OnPropertyChanged(nameof(SelectedPreview));
    }

    [RelayCommand]
    private void ViewOriginal() => ShowOriginal = CanShowOriginal || ShowOriginal;

    /// <summary>The open media, the next album pages and the neighbouring posts, in the order to download them.</summary>
    public IReadOnlyList<Uri> PreviewsToLoad
    {
        get
        {
            if (SelectedPost is not { } post) return [];
            // Large GIF originals and videos wait until the reader opens them.
            var neighbours = new[] { 1, -1, 2 }
                .Select(step => _selectedTileIndex < 0 ? null : VisibleTiles.ElementAtOrDefault(_selectedTileIndex + step)?.Post)
                .Where(near => near is not null)
                .Select(near => (Media: near!.MediaItems[0], Request: PreviewRequest(near.MediaItems[0])))
                .Where(near => !near.Media.IsVideo && near.Request.Url == near.Media.PreviewUrl && !Ugoira.Is(near.Request.Url))
                .Select(near => near.Request.Url);
            return post.MediaItems.Skip(_mediaIndex).Take(4).Where(media => !media.IsVideo)
                .Select(media => PreviewRequest(media).Url).Concat(neighbours).Distinct().ToArray();
        }
    }

    private static ImageRequest PreviewRequest(NozomiMedia media)
    {
        var isGif = !media.IsVideo && (media.Extension.TrimStart('.').Equals("gif", StringComparison.OrdinalIgnoreCase) ||
            media.MediaUrl.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase));
        return new ImageRequest(isGif ? media.MediaUrl : media.PreviewUrl, media.ThumbnailUrl,
            media.Width, media.Height, AnimateGif: !media.IsVideo);
    }

    /// <summary>Pages read before asking to continue when local filters hide every post.</summary>
    internal int PageScanLimit { get; init; } = 200;
    // A reopened gallery fills in the background, so it stops sooner and lets the reader go back a page.
    private const int RestoredPageScanLimit = 32;
    private bool _isRestoredSearch;
    private string? _correctionMessage;
    internal TimeSpan[] RetryDelays { get; init; } = DownloadRetry.PatientDelays;

    // An empty result describes the submitted search, not the one being typed now.
    partial void OnQueryChanged(string? value)
    {
        if (!IsLoading && _searchStatus == _text.Get("Gallery_Empty") && (value?.Trim() ?? "") != _activeQuery)
            SetSearchStatus(_text.Get("Gallery_Ready"));
    }

    public Task SearchAsync() => SearchCoreAsync(null);

    /// <summary>True while this same search waits for its first posts. Starting it again would only discard the progress.</summary>
    public bool IsAlreadySearching => IsLoading && _seen.Count == 0 && _activeQuery == (Query?.Trim() ?? "");

    private async Task SearchCoreAsync(GallerySession? saved, bool corrected = false)
    {
        _queryWasCorrected = corrected;
        _isRestoredSearch = saved is not null;
        // The "nothing found, showing X" notice belongs to the previous search only.
        if (!corrected && _correctionMessage is not null)
        {
            if (ActionMessage == _correctionMessage)
                ActionMessage = null;
            _correctionMessage = null;
        }
        ClearBulkSelection();
        CancelPending();
        _activeQuery = Query?.Trim() ?? "";
        _activeSearch = null;
        BeginGallerySession(saved);
        _nextOffset = saved?.PageOffset ?? 0;
        _firstOffset = _nextOffset;
        _previousPageNeedsAction = false;
        NotifyPreviousPageState();
        PageScanPaused = false;
        _tiles.Clear();
        _visibleSearchTiles.Clear();
        _seen.Clear();
        if (!IsFavoritesView)
            RebuildRows();
        else
            ResetDuplicateGroups();
        ClosePreview();
        if (SupportsRatings && ContentRatings.GetSelection(ActiveSite) == ContentRatingFilter.None)
        {
            HasMore = false;
            LoadFailed = false;
            RequiresCredentials = false;
            SetSearchStatus(_text.Get("Gallery_RatingsEmpty"));
            return;
        }
        HasMore = true;
        if (AspectFilter == GalleryAspectFilter.None)
        {
            LoadFailed = false;
            RequiresCredentials = false;
            UpdateSearchResultsStatus();
            return;
        }
        await LoadNextAsync();
    }

    public async Task LoadNextAsync()
    {
        if (!CanShowMore || _request is not null)
            return;

        string? correctedQuery = null;
        using var request = new CancellationTokenSource();
        _request = request;
        PageScanPaused = false;
        IsLoading = true;
        LoadFailed = false;
        RequiresCredentials = false;
        SetSearchStatus(_text.Get("Gallery_LoadingPosts"));

        try
        {
            await InitializeTagBlocksAsync();
            if (_request != request) return;
            var site = ActiveSite;
            var search = _activeSearch ?? await PrepareSearchAsync(site, _activeQuery, PopularFirst,
                forBulkDownload: false, request.Token);
            if (_request != request) return;
            _activeSearch = search;
            var hasQuery = search.Parts.Any(part => part.Length > 0);
            var initialVisibleCount = _visibleSearchTiles.Count;
            var repeatedPages = 0;
            // Fill a useful batch even when server pages are mostly hidden by local filters.
            // Restoring an anchor reads its own page first, preserving the saved position.
            var pageLimit = IsRestoringGallery ? 1 : PageScanLimit;
            for (var checkedPages = 0; checkedPages < pageLimit; checkedPages++)
            {
                request.Token.ThrowIfCancellationRequested();
                var offset = _nextOffset;
                var pageSize = site.Engine == BooruEngine.Nozomi ? (hasQuery ? 64 : offset == 0 ? 30 : 48) : 30;
                var page = await DownloadRetry.KeepTryingAsync(token => search.ReadPageAsync(offset, pageSize, token),
                    RetryDelays, () => { if (_request == request) SetSearchStatus(_text.Get("Gallery_Reconnecting")); },
                    request.Token, RetryTimeProvider);
                if (_request != request) return;

                var seenCount = _seen.Count;
                foreach (var post in page.Posts)
                {
                    if (_seen.Add((post.SiteId, post.Id)))
                    {
                        _postPageOffsets[post.Id] = offset;
                        AddTile(new GalleryTile(post) { IsFavorite = _favoriteIds.Contains((post.SiteId, post.Id)) });
                    }
                }
                if (GroupDuplicates && SelectedPost is not null && !IsFavoritesView)
                    UpdateSelectedTile();
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(HasNextPost));

                HasMore = page.HasMore && page.NextOffset > offset;
                _nextOffset = page.NextOffset;
                repeatedPages = page.Posts.Count > 0 && _seen.Count == seenCount ? repeatedPages + 1 : 0;
                UpdateSearchResultsStatus();
                if (!HasMore || !CanShowMore || _visibleSearchTiles.Count - initialVisibleCount >= 30)
                    break;
                // The first few results do not end the scan: keep going until the batch is useful.
                if (repeatedPages >= 2 || checkedPages + 1 >= (_isRestoredSearch && _visibleSearchTiles.Count > 0
                    ? Math.Min(pageLimit, RestoredPageScanLimit) : pageLimit))
                {
                    PageScanPaused = !IsRestoringGallery;
                    break;
                }
                if (_visibleSearchTiles.Count == 0)
                    SetSearchStatus(string.Format(_text.CurrentLanguage, _text.Get("Gallery_Searching"), _seen.Count));
                // Give input/rendering a turn and pace requests even for cached synchronous pages.
                await Task.Delay(100, request.Token);
                if (_request != request) return;
            }
            if (!HasMore && _seen.Count == 0 && _activeQuery.Length > 0 && !_queryWasCorrected && !IsRestoringGallery)
            {
                // Not final yet: do not claim that nothing exists while a similar tag is being looked up.
                SetSearchStatus(_text.Get("Gallery_LoadingPosts"));
                IReadOnlyList<string> similar;
                (correctedQuery, similar) = await FindOtherTagsAsync(site, request.Token);
                if (_request == request && correctedQuery is null)
                {
                    UpdateSearchResultsStatus();
                    if (similar.Count > 0)
                        SetSearchStatus(string.Format(_text.CurrentLanguage, _text.Get("Gallery_SimilarTags"), string.Join(", ", similar)));
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.UnprocessableEntity && ActiveSite.Engine == BooruEngine.Danbooru)
        {
            if (_request == request)
            {
                HasMore = false;
                SetSearchStatus(_text.Get(PopularFirst ? "Gallery_TooManyTagsPopular" : "Gallery_TooManyTags"));
            }
        }
        catch (PixivArtistUnavailableException)
        {
            if (_request == request)
            {
                HasMore = false;
                SetSearchStatus(_text.Get("Pixiv_ArtistUnavailable"));
            }
        }
        catch (BooruAuthenticationException)
        {
            if (_request == request)
            {
                RequiresCredentials = true;
                HasMore = false;
                SetSearchStatus(ActiveSite.Engine == BooruEngine.Pixiv
                    ? _text.Get("Pixiv_LoginRequired")
                    : string.Format(_text.CurrentLanguage, _text.Get("Booru_SignInRequired"), ActiveSite.Name));
            }
        }
        catch (Exception ex)
        {
            if (_request == request)
            {
                Trace.TraceWarning("Unable to load booru posts: {0}", ex.GetType().Name);
                LoadFailed = true;
                SetSearchStatus(_text.Get("Gallery_SearchFailed"));
            }
        }
        finally
        {
            if (_request == request)
            {
                _request = null;
                IsLoading = false;
            }
            else
                correctedQuery = null;
        }

        // Do not replace what is being typed for the next search.
        if (correctedQuery is not null && (Query?.Trim() ?? "") == _activeQuery)
        {
            var original = _activeQuery;
            Query = correctedQuery;
            ActionMessage = _correctionMessage =
                string.Format(_text.CurrentLanguage, _text.Get("Gallery_Corrected"), original, correctedQuery);
            await SearchCoreAsync(null, corrected: true);
        }
    }

    private async Task<MultiSearch> PrepareSearchAsync(BooruSite site, string query, bool popularFirst,
        bool forBulkDownload, CancellationToken token)
    {
        var parsed = MultiQuery.Parse(query);
        // The order does not change what a full download saves, and Gelbooru stops ordered searches early.
        // On Pixiv it is a filter; an explicit order:popular in any part always applies to all parts.
        var popular = parsed.Popular || (forBulkDownload ? popularFirst && site.Engine == BooruEngine.Pixiv : popularFirst);
        var prepared = new string[parsed.Parts.Count];
        for (var index = 0; index < parsed.Parts.Count; index++)
        {
            var part = parsed.Parts[index];
            part = site.Engine == BooruEngine.Nhentai
                ? RemoteBooruClient.ExcludeNhentaiTags(part, _tagBlockState.GetEffectiveNegativeTags(site.Id))
                : _tags is null || part.Length == 0 ? part : await _tags.ExpandQueryAsync(site, part, token);
            if (popular)
                part = PopularOrder.Apply(site, part);
            prepared[index] = part;
        }
        var unique = prepared.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var ratings = ContentRatings.GetSelection(site);
        return new MultiSearch(unique, popular, (part, offset, pageSize, cancellation) => site.Engine == BooruEngine.Nozomi
            ? forBulkDownload
                ? _client.SearchForDownloadAsync(part, offset, pageSize, cancellation)
                : _client.SearchAsync(part, offset, pageSize, cancellation)
            : (_remote ?? throw new InvalidOperationException())
                .SearchAsync(site, part, offset, pageSize, ratings, cancellation));
    }

    private async Task<(string? Corrected, IReadOnlyList<string> Similar)> FindOtherTagsAsync(BooruSite site, CancellationToken token)
    {
        if (_tags is null)
            return (null, []);
        try
        {
            return await _tags.CorrectQueryAsync(site, _activeQuery, token) is { } corrected
                ? (corrected, []) : (null, await _tags.SimilarAsync(site, _activeQuery, token));
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Trace.TraceWarning("Unable to look up similar tags: {0}", error.GetType().Name);
            return (null, []);
        }
    }

    private void SetSearchStatus(string status)
    {
        _searchStatus = status;
        if (!IsFavoritesView)
            Status = status;
    }

    public void CancelPending()
    {
        var previous = _request;
        _request = null;
        previous?.Cancel();
        IsLoading = false;
    }

    public void SetColumns(int columns)
    {
        if (Columns == columns)
            return;

        Columns = columns;
        RebuildRows();
    }

    private void RebuildRows()
    {
        ResetDuplicateGroups();
        _visibleSearchTiles.Clear();
        foreach (var tile in _tiles.Where(tile => !IsPostBlocked(tile.Post) && MatchesAspect(tile.Post)))
            AddVisibleSearchTile(tile, updateRows: false);
        _visibleFavoriteTiles.Clear();
        _visibleFavoriteTiles.AddRange(_favoriteTiles.Where(tile => !IsPostBlocked(tile.Post)));
        var tiles = VisibleTiles;
        Rows.Clear();
        for (int index = 0; index < tiles.Count; index += Columns)
        {
            var row = new GalleryRow(Columns);
            for (int tileIndex = index; tileIndex < Math.Min(index + Columns, tiles.Count); tileIndex++)
                row.Tiles.Add(tiles[tileIndex]);
            Rows.Add(row);
        }
        OnPropertyChanged(nameof(IsEmpty));
        UpdateSelectedTile();
    }

    private void AddTile(GalleryTile tile)
    {
        UpdateTileDownloadState(tile);
        _tiles.Add(tile);
        if (IsPostBlocked(tile.Post) || !MatchesAspect(tile.Post)) return;
        AddVisibleSearchTile(tile, updateRows: !IsFavoritesView);
    }

    public void ShowPreview(NozomiPost post)
    {
        if (IsPostBlocked(post)) return;
        CancelAlbumLoading();
        ApplyPreview(post);
        if (post.NeedsAlbumDetails)
            _ = LoadSelectedAlbumAsync();
    }

    private void ApplyPreview(NozomiPost post)
    {
        RememberDownloadableAlbum(post);
        SelectedPost = post;
        UpdateSelectedTags();
        UpdateSelectedTile();
        SelectMedia(0);
    }

    public int? MovePost(int direction)
    {
        if (_selectedTileIndex < 0)
            return null;

        var index = _selectedTileIndex + direction;
        var tiles = VisibleTiles;
        if (index < 0 || index >= tiles.Count)
            return null;

        ShowPreview(tiles[index].Post);
        return index;
    }

    [RelayCommand]
    private void ClosePreview()
    {
        CancelAlbumLoading();
        SelectedPost = null;
        UpdateSelectedTags();
        UpdateSelectedTile();
        SelectMedia(0);
    }

    private List<GalleryTile> VisibleTiles => IsFavoritesView ? _visibleFavoriteTiles : _visibleSearchTiles;

    private void UpdateSelectedTile()
    {
        if (_selectedTile is not null)
            _selectedTile.IsSelected = false;
        var tiles = VisibleTiles;
        _selectedTileIndex = SelectedPost is { } post
            ? tiles.FindIndex(tile => tile.Post.Id == post.Id && tile.Post.SiteId == post.SiteId) : -1;
        if (_selectedTileIndex < 0 && GroupDuplicates && !IsFavoritesView && SelectedPost is { } copy &&
            copy.SiteId == ActiveSite.Id)
            _selectedTileIndex = FindSearchTileIndex(copy.Id);
        _selectedTile = _selectedTileIndex >= 0 ? tiles[_selectedTileIndex] : null;
        if (_selectedTile is not null)
            _selectedTile.IsSelected = true;
        OnPropertyChanged(nameof(HasPreviousPost));
        OnPropertyChanged(nameof(HasNextPost));
        OnPropertyChanged(nameof(CanFindSimilarCopies));
    }

    [RelayCommand]
    private void PreviousMedia()
    {
        if (HasPreviousMedia)
            SelectMedia(_mediaIndex - 1);
    }

    [RelayCommand]
    private void NextMedia()
    {
        if (HasNextMedia)
            SelectMedia(_mediaIndex + 1);
    }

    private void SelectMedia(int index)
    {
        _mediaIndex = index;
        ShowOriginal = false;
        SelectedMedia = SelectedPost?.MediaItems.ElementAtOrDefault(index);
        NotifySelectedDownloadState();
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedSourceName));
        OnPropertyChanged(nameof(SelectedTags));
        OnPropertyChanged(nameof(SelectedPreview));
        OnPropertyChanged(nameof(HasMultipleMedia));
        OnPropertyChanged(nameof(MediaPosition));
        OnPropertyChanged(nameof(HasPreviousMedia));
        OnPropertyChanged(nameof(HasNextMedia));
        OnPropertyChanged(nameof(CanPlayVideo));
        OnPropertyChanged(nameof(CanOpenImage));
        OnPropertyChanged(nameof(CanShowOriginalImage));
        OnPropertyChanged(nameof(CanShowOriginalVideo));
        OnPropertyChanged(nameof(HasMediaDetails));
        OnPropertyChanged(nameof(MediaDetails));
        NotifyFavoriteSelection();
    }
}
