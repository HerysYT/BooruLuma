using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private async void OnDownloadBulkSelected(object? sender, RoutedEventArgs e)
    {
        if (Gallery is not { } model || !model.HasBulkSelection)
            return;

        var posts = model.BulkSelectedPosts.ToArray();
        BulkSaveSelectedButton.Flyout?.Hide();
        int? total = posts.Any(post => post.NeedsAlbumDetails) ? null : posts.Sum(post => post.MediaItems.Count);
        model.ClearBulkSelection();
        await RunBulkDownloadAsync(model, (retry, token) => BulkMediaDownload.FromPosts(posts, token,
            (post, cancellation) => retry.ExecuteAsync(next => model.ResolveAlbumAsync(post, next), cancellation)),
            total, model.ActiveSite.Name);
    }

    private async void OnDownloadAllCopies(object? sender, RoutedEventArgs e)
    {
        if (Gallery is not { HasSelectedCopies: true, SelectedPost: { } selected } model)
            return;
        PreviewOptionsButton.Flyout?.Hide();
        var posts = model.GetCopies(selected).ToArray();
        await RunBulkDownloadAsync(model, (retry, token) => BulkMediaDownload.FromPosts(posts, token,
            (post, cancellation) => retry.ExecuteAsync(next => model.ResolveAlbumAsync(post, next), cancellation)),
            posts.Sum(post => post.MediaItems.Count), model.ActiveSite.Name);
    }

    private async void OnDownloadBulkTags(object? sender, RoutedEventArgs e)
    {
        if (Gallery is not { IsFavoritesView: false } model)
            return;

        var text = LocalizationService.Instance;
        var tags = (sender as Button)?.CommandParameter as string;
        var query = tags?.Trim() ?? "";
        BulkDownloadButton.Flyout?.Hide();
        if (!MultiQuery.HasContent(query))
        {
            model.ActionMessage = text.Get("Bulk_TagsRequired");
            return;
        }

        var site = model.ActiveSite;
        if (ContentRatings.GetSelection(site) == ContentRatingFilter.None)
        {
            model.ActionMessage = text.Get("Bulk_NoRatings");
            return;
        }

        await RunBulkDownloadAsync(model, (retry, token) => model.EnumerateBulkSearch(site, query, token, retry),
            total: null, site.Name);
    }

    private async Task RunBulkDownloadAsync(MainViewModel model,
        Func<DownloadRetry, CancellationToken, IAsyncEnumerable<BulkMediaItem>> items, int? total, string siteName,
        string? queueKey = null)
    {
        var sites = model.Sites.ToArray();
        await EnqueueDownloadAsync(model, cancellation => ExecuteBulkDownloadAsync(model, items, total, siteName,
            sites, isBulk: queueKey is null, cancellation), queueKey);
    }

    private async Task ExecuteBulkDownloadAsync(MainViewModel model,
        Func<DownloadRetry, CancellationToken, IAsyncEnumerable<BulkMediaItem>> items, int? total, string siteName,
        IReadOnlyList<BooruSite> sites, bool isBulk, CancellationTokenSource cancellation)
    {
        var text = LocalizationService.Instance;
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage ||
            App.Services?.GetService<MediaDownloader>() is not { } downloader)
        {
            model.ActionMessage = text.Get("Bulk_PickUnavailable");
            return;
        }

        var recentFiles = new Queue<string>();
        var historySync = new object();
        var capturedProgress = new BulkDownloadProgress();
        var lastProgressReport = Stopwatch.GetTimestamp();
        var acceptsProgress = true;
        DownloadHistoryOutcome? historyOutcome = null;
        string? historyName = null;
        string Describe(BulkDownloadProgress counts) => string.Format(text.CurrentLanguage, text.Get("Bulk_Summary"),
            counts.Saved, counts.Skipped, counts.Failed);

        try
        {
            using var folder = await GetDownloadFolderAsync(storage, forcePicker: false);
            if (folder is null)
            {
                CancelDownloadQueue();
                return;
            }
            historyOutcome = DownloadHistoryOutcome.Failed;
            cancellation.Token.ThrowIfCancellationRequested();
            var localPath = UsesDocumentDownloadFolder ? null : folder.TryGetLocalPath();
            var folderId = folder.Path.AbsoluteUri;
            _downloadFolder = localPath;
            model.CanShowDownloadFolder = localPath is not null;
            model.DownloadProgress = 0;
            model.DownloadIndeterminate = true;
            model.IsDownloading = true;
            model.ActionMessage = text.Get("Bulk_Starting");
            var background = await StartQueueBackgroundDownloadAsync(cancellation);
            background?.Report(0, total);
            var files = await ReadQueueFolderFilesAsync(folder, localPath, cancellation.Token);
            model.DownloadIndeterminate = total is null;

            void UpdateProgress(BulkDownloadProgress counts)
            {
                var completed = counts.Saved + counts.Skipped + counts.Failed;
                background?.Report(completed, total);
                if (total > 0)
                    model.DownloadProgress = 100.0 * completed / total.Value;
            }

            IProgress<BulkDownloadProgress> progress = new Progress<BulkDownloadProgress>(counts =>
            {
                if (!acceptsProgress || cancellation.IsCancellationRequested) return;
                model.ActionMessage = Describe(counts);
                UpdateProgress(counts);
            });
            var retry = new DownloadRetry();
            var summary = await BulkMediaDownload.RunAsync(items(retry, cancellation.Token), async (item, token) =>
            {
                if (model.IsPostBlocked(item.Post)) return BulkDownloadOutcome.Skipped;
                string? fileName = null;
                if (!isBulk)
                    historyName = DownloadFileNames.Canonical(item.Post, item.Media, item.MediaNumber);
                var original = await ResolveOriginalMediaAsync(item.Post, item.Media, sites, token)
                    .ConfigureAwait(false);
                var result = await SaveBulkItemCoreAsync(downloader, folder, localPath, item with { Media = original }, token,
                    files, name =>
                    {
                        fileName = name;
                        files.Add(name);
                        MarkDownloadPresent(folderId, name, item.Post);
                    }).ConfigureAwait(false);
                if (fileName is not null)
                {
                    if (!isBulk)
                        historyName = fileName;
                    else if (result == BulkDownloadOutcome.Saved)
                    {
                        lock (historySync)
                        {
                            if (recentFiles.Count == DownloadHistoryStore.MaximumRecentFiles)
                                recentFiles.Dequeue();
                            recentFiles.Enqueue(fileName);
                        }
                    }
                }
                return result;
            }, new SynchronousDownloadProgress(counts =>
            {
                // Keep exact history totals while limiting progress updates on the UI thread.
                capturedProgress = counts;
                if (Stopwatch.GetElapsedTime(lastProgressReport) < TimeSpan.FromMilliseconds(200)) return;
                lastProgressReport = Stopwatch.GetTimestamp();
                progress.Report(counts);
            }), cancellation.Token, retry);
            acceptsProgress = false;
            UpdateProgress(summary);
            model.ActionMessage = !isBulk && historyName is not null
                ? summary.Saved > 0
                    ? string.Format(text.CurrentLanguage, text.Get("Library_DownloadSaved"), historyName)
                    : text.Get("Library_AlreadyDownloaded")
                : Describe(summary);
            historyOutcome = summary.Failed > 0 ? DownloadHistoryOutcome.Failed
                : summary.Saved == 0 && summary.Skipped > 0 ? DownloadHistoryOutcome.Skipped
                : DownloadHistoryOutcome.Succeeded;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (historyOutcome is not null) historyOutcome = DownloadHistoryOutcome.Canceled;
            model.ActionMessage = string.Format(text.CurrentLanguage, text.Get("Bulk_Canceled"), Describe(capturedProgress));
        }
        catch (BooruAuthenticationException)
        {
            model.ActionMessage = string.Format(text.CurrentLanguage, text.Get("Bulk_Credentials"), siteName, Describe(capturedProgress));
        }
        catch (UnauthorizedAccessException)
        {
            model.ActionMessage = text.Get("Library_FolderAccessFailed");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests)
        {
            model.ActionMessage = string.Format(text.CurrentLanguage, text.Get("Bulk_RateLimited"), Describe(capturedProgress));
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Bulk download stopped: {0}", error.GetType().Name);
            model.ActionMessage = string.Format(text.CurrentLanguage, text.Get("Bulk_Interrupted"), Describe(capturedProgress));
        }
        finally
        {
            acceptsProgress = false;
            if (historyOutcome is { } outcome)
            {
                await RecordDownloadHistoryAsync(new DownloadHistoryEntry(DateTimeOffset.UtcNow, siteName,
                    historyName, isBulk, outcome, capturedProgress.Saved, capturedProgress.Skipped, capturedProgress.Failed)
                {
                    RecentFiles = recentFiles.Count > 0 ? recentFiles.Reverse().ToArray() : null
                });
            }
        }
    }

    private sealed class SynchronousDownloadProgress(Action<BulkDownloadProgress> report) : IProgress<BulkDownloadProgress>
    {
        public void Report(BulkDownloadProgress value) => report(value);
    }

    private static Task<BulkDownloadOutcome> SaveBulkItemAsync(MediaDownloader downloader, IStorageFolder folder,
        string? localFolder, BulkMediaItem item, CancellationToken token) =>
        SaveBulkItemCoreAsync(downloader, folder, localFolder, item, token, null, null);

    private static readonly SemaphoreSlim AlbumFolderGate = new(1, 1);

    private static async Task<IStorageFolder> OpenAlbumFolderAsync(IStorageFolder parent, string? localParent, string name)
    {
        // Pages of one album download in parallel; serialize so a document provider never makes "name (1)".
        await AlbumFolderGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (localParent is not null)
                Directory.CreateDirectory(Path.Combine(localParent, name));
            return await parent.GetFolderAsync(name).ConfigureAwait(false)
                ?? await parent.CreateFolderAsync(name).ConfigureAwait(false)
                ?? throw new IOException("The selected folder refused to create the album folder.");
        }
        finally { AlbumFolderGate.Release(); }
    }

    private static async Task<BulkDownloadOutcome> SaveBulkItemCoreAsync(MediaDownloader downloader, IStorageFolder folder,
        string? localFolder, BulkMediaItem item, CancellationToken token, DownloadFolderFiles? files,
        Action<string>? onPresent)
    {
        if (item.Media.HasOriginal != true)
            throw new OriginalMediaUnavailableException();
        var name = DownloadFileNames.Canonical(item.Post, item.Media, item.MediaNumber);
        // A document provider may enumerate its directory for each name lookup.
        // Recheck the destination before creating a document, including external changes during the transfer.
        var checkBeforeTransfer = localFolder is not null || files is null || files.Contains(item.Post, item.Media, item.MediaNumber);
        var existing = checkBeforeTransfer
            ? await DownloadFileNames.FindExistingAsync(folder, localFolder, item.Post, item.Media,
                item.MediaNumber, token, files).ConfigureAwait(false)
            : null;
        if (existing is not null)
        {
            onPresent?.Invoke(existing);
            return BulkDownloadOutcome.Skipped;
        }

        // Hitomi.la albums go into their own folder; the root check above still finds older loose saves.
        using var albumFolder = DownloadFileNames.AlbumFolder(item.Post) is { } album
            ? await OpenAlbumFolderAsync(folder, localFolder, album).ConfigureAwait(false)
            : null;
        if (albumFolder is not null)
        {
            folder = albumFolder;
            localFolder = localFolder is null ? null : Path.Combine(localFolder, albumFolder.Name);
            existing = checkBeforeTransfer
                ? await DownloadFileNames.FindExistingAsync(folder, localFolder, item.Post, item.Media,
                    item.MediaNumber, token, files).ConfigureAwait(false)
                : null;
            if (existing is not null)
            {
                onPresent?.Invoke(existing);
                return BulkDownloadOutcome.Skipped;
            }
        }

        if (localFolder is not null)
        {
            var path = Path.Combine(localFolder, name);
            try
            {
                await SaveMediaFileAsync(downloader, item.Media, path, null, token, overwrite: false).ConfigureAwait(false);
                onPresent?.Invoke(name);
                return BulkDownloadOutcome.Saved;
            }
            catch (IOException) when (File.Exists(path))
            {
                onPresent?.Invoke(name);
                return BulkDownloadOutcome.Skipped;
            }
        }

        var temporary = Path.Combine(Path.GetTempPath(), $"booruchan-{Guid.NewGuid():N}.bulk");
        IStorageFile? file = null;
        var completed = false;
        try
        {
            await SaveMediaFileAsync(downloader, item.Media, temporary, null, token, overwrite: false).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            existing = await DownloadFileNames.FindExistingAsync(folder, null, item.Post, item.Media, item.MediaNumber,
                token, files).ConfigureAwait(false);
            if (existing is not null)
            {
                onPresent?.Invoke(existing);
                return BulkDownloadOutcome.Skipped;
            }
            file = await folder.CreateFileAsync(name).ConfigureAwait(false)
                ?? throw new IOException("The selected folder refused to create the file.");
            await using (var input = File.OpenRead(temporary))
            await using (var output = await file.OpenWriteAsync().ConfigureAwait(false))
            {
                await input.CopyToAsync(output, token).ConfigureAwait(false);
                if (output.CanSeek) output.SetLength(output.Position);
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            completed = true;
            onPresent?.Invoke(file.Name);
            return BulkDownloadOutcome.Saved;
        }
        finally
        {
            if (file is not null && !completed)
            {
                try { await file.DeleteAsync().ConfigureAwait(false); }
                catch (Exception error) { Trace.TraceWarning("Unable to remove incomplete document: {0}", error.GetType().Name); }
            }
            DisposeDownloadItem(file);
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
