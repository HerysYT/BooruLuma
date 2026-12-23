using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private CancellationTokenSource? _thumbnailPrefetch;
    private (int First, int Second)? _prefetchRows;
    private bool _scrollingUp;

    private void ScheduleThumbnailPrefetch(MainViewModel model, double verticalDelta)
    {
        if (App.Services?.GetService<ImageLoader>() is not { } loader || GalleryScroll.Viewport.Height <= 0)
            return;

        if (verticalDelta != 0)
            _scrollingUp = verticalDelta < 0;
        var firstVisible = (int)Math.Floor(GalleryScroll.Offset.Y / RowHeight);
        var pastVisible = (int)Math.Ceiling((GalleryScroll.Offset.Y + GalleryScroll.Viewport.Height) / RowHeight);
        var above = firstVisible - 1;
        var below = pastVisible < model.Rows.Count ? pastVisible : -1;
        var rows = _scrollingUp ? (above, below) : (below, above);
        if (_prefetchRows == rows)
            return;

        CancelThumbnailPrefetch();
        _prefetchRows = rows;
        if (rows.Item1 < 0 && rows.Item2 < 0)
            return;

        var work = new CancellationTokenSource();
        _thumbnailPrefetch = work;
        _ = PrefetchNearbyRowsAsync(model, loader, rows, work);
    }

    private async Task PrefetchNearbyRowsAsync(MainViewModel model, ImageLoader loader,
        (int First, int Second) rows, CancellationTokenSource work)
    {
        try
        {
            // Let the last wheel event settle and give the visible controls a head start.
            await Task.Delay(100, work.Token);
            var thumbnails = new[] { rows.First, rows.Second }
                .Where(index => index >= 0 && index < model.Rows.Count)
                .SelectMany(index => model.Rows[index].Tiles)
                .Select(tile => tile.Image.Url).Distinct().ToArray();
            foreach (var uri in thumbnails)
                await loader.PrefetchThumbnailAsync(uri, work.Token);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
        }
        finally
        {
            if (_thumbnailPrefetch == work)
                _thumbnailPrefetch = null;
            work.Dispose();
        }
    }

    private void CancelThumbnailPrefetch()
    {
        _prefetchRows = null;
        var previous = _thumbnailPrefetch;
        _thumbnailPrefetch = null;
        previous?.Cancel();
    }

    private CancellationTokenSource? _previewPrefetch;

    private void SchedulePreviewPrefetch(MainViewModel model)
    {
        var previous = _previewPrefetch;
        var work = _previewPrefetch = new CancellationTokenSource();
        // Runs after the new image is on screen, so it joins a download already in progress instead of restarting it.
        Dispatcher.UIThread.Post(async () =>
        {
            if (App.Services?.GetService<ImageLoader>() is { } loader && !work.IsCancellationRequested)
            {
                var loading = loader.PrefetchPreviewsAsync(model.PreviewsToLoad, work.Token);
                previous?.Cancel();
                try { await loading; }
                catch (OperationCanceledException) when (work.IsCancellationRequested) { }
            }
            else
                previous?.Cancel();
        }, DispatcherPriority.Background);
    }

    private void CancelPreviewPrefetch()
    {
        _previewPrefetch?.Cancel();
        _previewPrefetch = null;
    }
}
