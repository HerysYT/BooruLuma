using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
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
    private CancellationTokenSource? _albumRetry;
    private bool _albumBackgroundRetry;
    internal TimeSpan AlbumRetryDelay { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeProvider? RetryTimeProvider { get; init; }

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
        if (SelectedPost is not { NeedsAlbumDetails: true } cover)
            return;
        if (_albumRequest is not null)
        {
            if (!_albumBackgroundRetry)
                return;
            var previous = _albumRequest;
            _albumRequest = null;
            _albumBackgroundRetry = false;
            previous.Cancel();
        }
        await LoadAlbumCoreAsync(cover, backgroundRetry: false);
    }

    private async Task LoadAlbumCoreAsync(NozomiPost cover, bool backgroundRetry)
    {
        CancelAlbumRetry();
        using var request = new CancellationTokenSource();
        _albumRequest = request;
        _albumBackgroundRetry = backgroundRetry;
        if (!backgroundRetry)
        {
            AlbumLoadFailed = false;
            AlbumNeedsLogin = false;
        }
        IsLoadingAlbum = true;
        TimeSpan? retryAfter = null;
        try
        {
            var album = backgroundRetry
                ? await ResolveAlbumAsync(cover, request.Token)
                : await DownloadRetry.KeepTryingAsync(token => ResolveAlbumAsync(cover, token), RetryDelays, null, request.Token, RetryTimeProvider);
            if (_albumRequest != request || !ReferenceEquals(SelectedPost, cover))
                return;
            AlbumLoadFailed = false;
            AlbumNeedsLogin = false;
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
                // Keep retrying with a pause while the work stays open if the failure is transient.
                if (DownloadRetry.CanRetryTransient(error, out var serverDelay))
                    retryAfter = serverDelay is { } asked && asked > AlbumRetryDelay ? asked : AlbumRetryDelay;
            }
        }
        finally
        {
            if (_albumRequest == request)
            {
                _albumRequest = null;
                _albumBackgroundRetry = false;
                IsLoadingAlbum = false;
            }
        }
        if (retryAfter is { } pause && ReferenceEquals(SelectedPost, cover) && _albumRequest is null)
            ScheduleAlbumRetry(cover, pause);
    }

    private void ScheduleAlbumRetry(NozomiPost cover, TimeSpan delay)
    {
        CancelAlbumRetry();
        var retry = new CancellationTokenSource();
        _albumRetry = retry;
        _ = RetryAlbumAfterDelayAsync(cover, delay, retry);
    }

    private async Task RetryAlbumAfterDelayAsync(NozomiPost cover, TimeSpan delay, CancellationTokenSource retry)
    {
        try
        {
            await Task.Delay(delay, retry.Token);
            if (_albumRetry != retry || retry.IsCancellationRequested || !ReferenceEquals(SelectedPost, cover) || _albumRequest is not null)
                return;
            _albumRetry = null;
            await LoadAlbumCoreAsync(cover, backgroundRetry: true);
        }
        catch (OperationCanceledException) when (retry.IsCancellationRequested) { }
        finally
        {
            if (_albumRetry == retry)
                _albumRetry = null;
            retry.Dispose();
        }
    }

    private void CancelAlbumRetry()
    {
        var retry = _albumRetry;
        _albumRetry = null;
        retry?.Cancel();
    }

    internal async Task<NozomiPost> ResolveAlbumAsync(NozomiPost post, CancellationToken token)
    {
        if (!post.NeedsAlbumDetails)
            return post;
        var site = Sites.FirstOrDefault(site => site.Id == post.SiteId);
        if (_remote is null || site is not { Engine: BooruEngine.Nhentai or BooruEngine.Pixiv })
            throw new InvalidDataException("A fonte do álbum precisa estar cadastrada.");
        var album = await _remote.GetPostAsync(site, post.Id, token);
        if (album is null)
            throw new HttpRequestException("A fonte não retornou as páginas do álbum.", null, HttpStatusCode.NotFound);
        return album.NeedsAlbumDetails
            ? throw new InvalidDataException("A fonte não retornou as páginas do álbum.")
            : album;
    }

    private void CancelAlbumLoading()
    {
        CancelAlbumRetry();
        var request = _albumRequest;
        _albumRequest = null;
        _albumBackgroundRetry = false;
        _albumCover = null;
        request?.Cancel();
        IsLoadingAlbum = false;
        AlbumLoadFailed = false;
    }
}
