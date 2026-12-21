using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    private readonly FavoriteStore? _favorites;
    private readonly SemaphoreSlim _favoritesGate = new(1);
    private readonly List<GalleryTile> _favoriteTiles = new();
    private readonly HashSet<(string SiteId, uint Id)> _favoriteIds = new();
    private bool _favoritesLoaded;
    private bool _favoritesReadFailed;

    [ObservableProperty] private bool _isFavoritesView;
    [ObservableProperty] private bool _isLoadingFavorites;
    [ObservableProperty] private bool _isSavingFavorite;
    [ObservableProperty] private string? _actionMessage;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private bool _downloadIndeterminate;
    [ObservableProperty] private bool _canShowDownloadFolder;
    [ObservableProperty] private string? _downloadFolderName;

    public bool IsSelectedFavorite => SelectedPost is { } post && _favoriteIds.Contains((post.SiteId, post.Id));
    public string FavoriteAction => _text.Get(IsSelectedFavorite ? "Library_RemoveFavorite" : "Library_AddFavorite");
    public bool CanToggleFavorite => _favorites is not null && HasSelection && !IsSavingFavorite;
    public bool CanTransferFavorites => _favorites is not null && !IsSavingFavorite;
    public bool IsFavoritesStoragePath(string? path) => path is not null && _favorites?.IsStoragePath(path) == true;
    public bool HasActionMessage => !string.IsNullOrWhiteSpace(ActionMessage);

    partial void OnActionMessageChanged(string? value) => OnPropertyChanged(nameof(HasActionMessage));

    partial void OnIsFavoritesViewChanged(bool value)
    {
        if (value) CancelGalleryRestore();
        ClearBulkSelection();
        OnPropertyChanged(nameof(CanShowMore));
        OnPropertyChanged(nameof(ShowGalleryProgress));
        OnPropertyChanged(nameof(CanFindSimilarCopies));
        NotifyPreviousPageState();
    }

    partial void OnIsLoadingFavoritesChanged(bool value) => OnPropertyChanged(nameof(ShowGalleryProgress));

    partial void OnIsSavingFavoriteChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggleFavorite));
        OnPropertyChanged(nameof(CanTransferFavorites));
    }

    public async Task<int> ExportFavoritesAsync(Stream destination)
    {
        if (_favorites is null)
            throw new InvalidOperationException("Favorites are unavailable.");
        await _favoritesGate.WaitAsync();
        IsSavingFavorite = true;
        try
        {
            return await _favorites.ExportAsync(destination);
        }
        finally
        {
            IsSavingFavorite = false;
            _favoritesGate.Release();
        }
    }

    public async Task<int> ImportFavoritesAsync(Stream source)
    {
        if (_favorites is null)
            throw new InvalidOperationException("Favorites are unavailable.");
        await _favoritesGate.WaitAsync();
        IsSavingFavorite = true;
        try
        {
            var result = await _favorites.ImportAsync(source);
            ApplyFavorites(result.Posts);
            return result.AddedCount;
        }
        finally
        {
            IsSavingFavorite = false;
            _favoritesGate.Release();
        }
    }

    public async Task SwitchFavoritesAsync(bool show)
    {
        if (IsFavoritesView != show)
        {
            IsFavoritesView = show;
            ClosePreview();
            RebuildRows();
            Status = show ? FavoriteStatus() : _searchStatus;
        }

        if (show)
            await RefreshFavoritesAsync(force: true);
    }

    public async Task RefreshFavoritesAsync(bool force = false)
    {
        if (_favorites is null || (_favoritesLoaded && !force) || IsLoadingFavorites)
            return;

        IsLoadingFavorites = true;
        if (IsFavoritesView && _favoriteTiles.Count == 0)
            Status = _text.Get("Library_Loading");
        await _favoritesGate.WaitAsync();
        try
        {
            await InitializeTagBlocksAsync();
            ApplyFavorites(await _favorites.ListAsync());
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Unable to read favorites: {0}", ex.Message);
            _favoritesReadFailed = true;
        }
        finally
        {
            _favoritesGate.Release();
            IsLoadingFavorites = false;
            if (IsFavoritesView)
                Status = FavoriteStatus();
        }
    }

    public async Task ToggleFavoriteAsync(NozomiPost? post = null)
    {
        post ??= SelectedPost;
        if (post is null)
        {
            ActionMessage = _text.Get("Library_SelectPost");
            return;
        }
        if (_favorites is null || IsSavingFavorite)
            return;

        IsSavingFavorite = true;
        await _favoritesGate.WaitAsync();
        try
        {
            var change = await _favorites.ToggleAsync(post);
            ApplyFavorites(change.Posts);
            ActionMessage = _text.Get(change.IsFavorite ? "Library_FavoriteAdded" : "Library_FavoriteRemoved");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Unable to update favorites: {0}", ex.Message);
            ActionMessage = _text.Get("Library_FavoriteWriteFailed");
        }
        finally
        {
            _favoritesGate.Release();
            IsSavingFavorite = false;
        }
    }

    private void ApplyFavorites(IReadOnlyList<NozomiPost> favorites)
    {
        _favoritesLoaded = true;
        _favoritesReadFailed = false;
        if (_favoriteTiles.Select(tile => (tile.Post.SiteId, tile.Post.Id))
            .SequenceEqual(favorites.Select(post => (post.SiteId, post.Id))))
        {
            if (IsFavoritesView)
                Status = FavoriteStatus();
            return;
        }

        _favoriteIds.Clear();
        _favoriteTiles.Clear();
        foreach (var post in favorites)
        {
            _favoriteIds.Add((post.SiteId, post.Id));
            var tile = new GalleryTile(post) { IsFavorite = true };
            UpdateTileDownloadState(tile);
            _favoriteTiles.Add(tile);
        }

        foreach (var tile in _tiles)
            tile.IsFavorite = _favoriteIds.Contains((tile.Post.SiteId, tile.Post.Id));

        if (IsFavoritesView)
        {
            if (SelectedPost is { } selected && !_favoriteIds.Contains((selected.SiteId, selected.Id)))
                ClosePreview();
            else
                UpdateSelectedTile();
            RebuildRows();
            Status = FavoriteStatus();
        }
        NotifyFavoriteSelection();
    }

    private string FavoriteStatus()
    {
        if (_favoritesReadFailed)
            return _text.Get("Library_FavoriteReadFailed");
        var count = _favoriteTiles.Count(tile => !IsPostBlocked(tile.Post));
        if (count == 0)
            return _text.Get("Library_Empty");
        if (count == 1)
            return _text.Get("Library_One");
        return string.Format(_text.CurrentLanguage, _text.Get("Library_Count"), count);
    }

    private void NotifyFavoriteSelection()
    {
        OnPropertyChanged(nameof(IsSelectedFavorite));
        OnPropertyChanged(nameof(FavoriteAction));
        OnPropertyChanged(nameof(CanToggleFavorite));
    }
}
