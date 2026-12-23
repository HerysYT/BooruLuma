using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    private CancellationTokenSource? _albumRequest;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAlbumStatus))]
    private bool _isLoadingAlbum;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAlbumStatus))]
    private bool _albumLoadFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AlbumErrorText))]
    private bool _albumNeedsLogin;

    private Uri? _albumCover;

    public string AlbumErrorText => _text.Get(AlbumNeedsLogin ? "Pixiv_PostNeedsLogin" : "Album_LoadFailed");

    public bool ShowAlbumStatus => IsLoadingAlbum || AlbumLoadFailed;

    [RelayCommand]
    private async Task LoadSelectedAlbumAsync()
    {
        if (SelectedPost is not { NeedsAlbumDetails: true } cover || _albumRequest is not null)
            return;

        using var request = new CancellationTokenSource();
        _albumRequest = request;
        AlbumLoadFailed = false;
        AlbumNeedsLogin = false;
        IsLoadingAlbum = true;
        try
        {
            var album = await DownloadRetry.KeepTryingAsync(token => ResolveAlbumAsync(cover, token), RetryDelays, null, request.Token);
            if (_albumRequest != request || !ReferenceEquals(SelectedPost, cover))
                return;
            if (IsPostBlocked(album))
            {
                ClosePreview();
                ActionMessage = _text.Get("TagBlocks_PostBlocked");
                return;
            }
            _albumCover = cover.PreviewUrl;
            ApplyPreview(album);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_albumRequest == request)
            {
                Trace.TraceWarning("Unable to load album pages: {0}", error.GetType().Name);
                AlbumNeedsLogin = error is BooruAuthenticationException;
                AlbumLoadFailed = true;
            }
        }
        finally
        {
            if (_albumRequest == request)
            {
                _albumRequest = null;
                IsLoadingAlbum = false;
            }
        }
    }

    internal async Task<NozomiPost> ResolveAlbumAsync(NozomiPost post, CancellationToken token)
    {
        if (!post.NeedsAlbumDetails)
            return post;
        var site = Sites.FirstOrDefault(site => site.Id == post.SiteId);
        if (_remote is null || site is not { Engine: BooruEngine.Nhentai or BooruEngine.Pixiv })
            throw new InvalidDataException("A fonte do álbum precisa estar cadastrada.");
        var album = await _remote.GetPostAsync(site, post.Id, token);
        return album is { NeedsAlbumDetails: false } ? album :
            throw new InvalidDataException("A fonte não retornou as páginas do álbum.");
    }

    private void CancelAlbumLoading()
    {
        var request = _albumRequest;
        _albumRequest = null;
        request?.Cancel();
        IsLoadingAlbum = false;
        AlbumLoadFailed = false;
    }
}
