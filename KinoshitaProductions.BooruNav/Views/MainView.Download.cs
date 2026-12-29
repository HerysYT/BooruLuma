using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private CancellationTokenSource? _downloadCancellation;
    private string? _downloadFolder;

    private async void OnDownloadClick(object? sender, RoutedEventArgs e) => await SaveSelectedAsync();

    private async void OnSaveAsClick(object? sender, RoutedEventArgs e) => await SaveSelectedAsync(chooseLocation: true);

    private void OnCancelDownload(object? sender, RoutedEventArgs e) => CancelDownloadQueue();

    private async Task SaveSelectedAsync(bool chooseLocation = false)
    {
        if (Gallery is not { } model || !model.CanDownloadSelected ||
            model.SelectedPost is not { } post || model.SelectedMedia is not { } media || model.IsPostBlocked(post))
            return;

        int? number = model.HasMultipleMedia ? model.MediaNumber : null;
        var sites = model.Sites.ToArray();
        var source = sites.FirstOrDefault(site => site.Id == post.SiteId)?.Name ?? post.PostUrl.Host;
        if (!chooseLocation)
        {
            await RunBulkDownloadAsync(model, (_, token) => SingleDownloadItem(post, media, number, token),
                1, source, queueKey: post.SiteId + "|" + post.Id + "|" + number);
            return;
        }

        await EnqueueDownloadAsync(model, cancellation => SaveAsAsync(model, post, media, number, sites, cancellation),
            post.SiteId + "|" + post.Id + "|" + number);
    }

    private static async IAsyncEnumerable<BulkMediaItem> SingleDownloadItem(NozomiPost post, NozomiMedia media,
        int? number, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        yield return new BulkMediaItem(post, media, number);
        await Task.CompletedTask;
    }

    private async Task SaveAsAsync(MainViewModel model, NozomiPost post, NozomiMedia media, int? number,
        IReadOnlyList<BooruSite> sites, CancellationTokenSource cancellation)
    {
        var text = LocalizationService.Instance;
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } storage ||
            App.Services?.GetService<MediaDownloader>() is not { } downloader) return;
        IStorageFile? chosen = null;
        string? temporary = null;
        var saved = false;
        var historyName = "";
        DownloadHistoryOutcome? outcome = null;
        try
        {
            using var currentFolder = await GetDownloadFolderAsync(storage, false);
            if (currentFolder is null) return;
            media = await ResolveOriginalMediaAsync(post, media, sites, cancellation.Token);
            var localFolder = UsesDocumentDownloadFolder ? null : currentFolder.TryGetLocalPath();
            var files = await ReadQueueFolderFilesAsync(currentFolder, localFolder, cancellation.Token);
            var existing = await Task.Run(() => DownloadFileNames.FindExistingAsync(currentFolder, localFolder,
                post, media, number, cancellation.Token, files), cancellation.Token);
            if (existing is not null)
            {
                MarkDownloadPresent(currentFolder.Path.AbsoluteUri, existing, post);
                model.ActionMessage = text.Get("Library_AlreadyDownloaded");
                historyName = existing;
                outcome = DownloadHistoryOutcome.Skipped;
                return;
            }
            var name = DownloadFileNames.Canonical(post, media, number);
            historyName = name;
            chosen = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = text.Get("Library_SaveTitle"), SuggestedFileName = name,
                SuggestedStartLocation = currentFolder, ShowOverwritePrompt = true,
                DefaultExtension = OperatingSystem.IsAndroid() ? null : Path.GetExtension(name).TrimStart('.')
            });
            if (chosen is null) return;
            cancellation.Token.ThrowIfCancellationRequested();
            if (model.IsPostBlocked(post)) return;
            var destination = UsesDocumentDownloadFolder ? null : chosen.TryGetLocalPath();
            if (destination is null)
                destination = temporary = Path.Combine(Path.GetTempPath(), $"booruchan-{Guid.NewGuid():N}.download");
            outcome = DownloadHistoryOutcome.Failed;
            model.DownloadProgress = 0;
            model.DownloadIndeterminate = true;
            model.ActionMessage = text.Get("Library_Downloading");
            var background = await StartQueueBackgroundDownloadAsync(cancellation);
            var progress = new Progress<double?>(fraction =>
            {
                if (!ReferenceEquals(_downloadCancellation, cancellation) || cancellation.IsCancellationRequested) return;
                model.DownloadIndeterminate = !fraction.HasValue;
                model.DownloadProgress = fraction.GetValueOrDefault() * 100;
                background?.Report((int)model.DownloadProgress, fraction.HasValue ? 100 : null);
            });
            await Task.Run(async () =>
            {
                await new DownloadRetry().ExecuteAsync(async token =>
                {
                    await SaveMediaFileAsync(downloader, media, destination, progress, token, overwrite: true).ConfigureAwait(false);
                    return true;
                }, cancellation.Token).ConfigureAwait(false);
                if (temporary is null) return;
                await using var input = File.OpenRead(temporary);
                await using var output = await chosen.OpenWriteAsync().ConfigureAwait(false);
                await input.CopyToAsync(output, cancellation.Token).ConfigureAwait(false);
                if (output.CanSeek) output.SetLength(output.Position);
                await output.FlushAsync(cancellation.Token).ConfigureAwait(false);
            }, cancellation.Token);
            saved = true;
            outcome = DownloadHistoryOutcome.Succeeded;
            historyName = chosen.Name;
            if (localFolder is not null && string.Equals(Path.GetDirectoryName(destination), localFolder, StringComparison.OrdinalIgnoreCase))
                MarkDownloadPresent(currentFolder.Path.AbsoluteUri, chosen.Name, post);
            model.ActionMessage = string.Format(text.CurrentLanguage, text.Get("Library_DownloadSaved"), chosen.Name);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (outcome is not null) outcome = DownloadHistoryOutcome.Canceled;
            model.ActionMessage = text.Get("Library_DownloadCanceled");
        }
        catch (OriginalMediaUnavailableException) { model.ActionMessage = text.Get("Library_OriginalUnavailable"); }
        catch (UnauthorizedAccessException) { model.ActionMessage = text.Get("Library_FolderAccessFailed"); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to save selected media: {0}", error.GetType().Name);
            model.ActionMessage = text.Get("Library_DownloadFailed");
        }
        finally
        {
            if (!saved && chosen is not null && OperatingSystem.IsAndroid())
            {
                try { await Task.Run(chosen.DeleteAsync); }
                catch (Exception error) { Trace.TraceWarning("Unable to remove an incomplete document: {0}", error.GetType().Name); }
            }
            DisposeDownloadItem(chosen);
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (outcome is { } historyOutcome)
                await RecordDownloadHistoryAsync(new DownloadHistoryEntry(DateTimeOffset.UtcNow,
                    sites.FirstOrDefault(site => site.Id == post.SiteId)?.Name ?? post.PostUrl.Host,
                    historyName, false, historyOutcome, saved ? 1 : 0, historyOutcome == DownloadHistoryOutcome.Skipped ? 1 : 0,
                    historyOutcome == DownloadHistoryOutcome.Failed ? 1 : 0));
        }
    }

    private static void DisposeDownloadItem(IStorageItem? item)
    {
        try { item?.Dispose(); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to release a download document: {0}", error.GetType().Name);
        }
    }

    private static bool UsesDocumentDownloadFolder => OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();

    // "Downloads/BooruLuma" until another folder is chosen. Phones always ask for a folder.
    private static async Task<IStorageFolder?> OpenDefaultDownloadFolderAsync(IStorageProvider storage)
    {
        const string Name = "BooruLuma";
        if (UsesDocumentDownloadFolder || await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads) is not { } downloads)
            return null;
        try
        {
            if (await downloads.GetFolderAsync(Name) is { } existing) return existing;
            if (await downloads.CreateFolderAsync(Name) is { } created) return created;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Unable to create the download folder: {0}", error.GetType().Name);
        }
        return downloads;
    }

    private async Task RestoreDownloadFolderAsync()
    {
        if (Gallery is not { } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage ||
            App.Services?.GetService<DownloadFolderStore>() is not { } store) return;
        using var folder = await store.RestoreAsync(storage) ??
            await OpenDefaultDownloadFolderAsync(storage);
        if (folder is not null && ReferenceEquals(Gallery, model) && _downloadCancellation is null &&
            string.IsNullOrEmpty(model.DownloadFolderName))
            SetDownloadFolder(folder);
    }

    private async void OnChooseDownloadFolder(object? sender, RoutedEventArgs e)
    {
        if (Gallery is not { } model || _downloadCancellation is not null ||
            TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;

        BulkDownloadButton.Flyout?.Hide();
        using var cancellation = new CancellationTokenSource();
        _downloadCancellation = cancellation;
        try
        {
            using var folder = await GetDownloadFolderAsync(storage, forcePicker: true);
            if (folder is not null)
                model.ActionMessage = string.Format(LocalizationService.Instance.CurrentLanguage,
                    LocalizationService.Instance.Get("Library_FolderSelected"), folder.Name);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to select the download folder: {0}", error.GetType().Name);
            model.ActionMessage = LocalizationService.Instance.Get("Library_FolderAccessFailed");
        }
        finally { _downloadCancellation = null; }
    }

    private async Task<IStorageFolder?> GetDownloadFolderAsync(IStorageProvider storage, bool forcePicker)
    {
        var store = App.Services?.GetService<DownloadFolderStore>();
        var previous = store is null ? null : await store.RestoreAsync(storage);
        if (!forcePicker && previous is null)
            previous = await OpenDefaultDownloadFolderAsync(storage);
        if (!forcePicker && previous is not null)
        {
            SetDownloadFolder(previous);
            return previous;
        }

        using (previous)
        {
            var text = LocalizationService.Instance;
            if (!storage.CanPickFolder)
            {
                if (Gallery is { } unavailable) unavailable.ActionMessage = text.Get("Bulk_PickUnavailable");
                return null;
            }
            if (Gallery is { } model)
                model.ActionMessage = text.Get(UsesDocumentDownloadFolder ? "Library_ChooseFolderHint" : "Bulk_ChooseFolder");
            using var downloads = UsesDocumentDownloadFolder || previous is not null
                ? null : await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = text.Get("Library_ChooseFolder"), SuggestedStartLocation = previous ?? downloads, AllowMultiple = false
            });
            if (folders.Count == 0)
            {
                if (Gallery is { } canceled) canceled.ActionMessage = null;
                return null;
            }
            var selected = folders[0];
            try
            {
                if (store is not null) await store.RememberAsync(selected);
                SetDownloadFolder(selected);
                return selected;
            }
            catch
            {
                selected.Dispose();
                throw;
            }
        }
    }

    private void SetDownloadFolder(IStorageFolder folder)
    {
        _downloadFolder = UsesDocumentDownloadFolder ? null : folder.TryGetLocalPath();
        UseDownloadFolder(folder);
        if (Gallery is not { } model) return;
        // On a computer the name alone does not tell which "Downloads" it is in.
        model.DownloadFolderName = _downloadFolder ?? folder.Name;
        model.CanShowDownloadFolder = _downloadFolder is not null;
    }

    private static async Task<IBackgroundDownloadSession?> StartBackgroundDownloadAsync(CancellationTokenSource cancellation, Action? onCancel = null)
    {
        if (App.BackgroundDownloads is not { } service) return null;
        try
        {
            return await service.StartAsync(onCancel ?? cancellation.Cancel, cancellation.Token);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested)
        {
            // The Android service can be refused during the transition back from a system picker.
            Trace.TraceWarning("Download will continue in the app: {0}", error.GetType().Name);
            return null;
        }
    }

    private static async Task SaveMediaFileAsync(MediaDownloader downloader, NozomiMedia media, string path,
        IProgress<double?>? progress, CancellationToken token, bool overwrite)
    {
        if (media.HasOriginal != true)
            throw new OriginalMediaUnavailableException();
        using var cached = media.IsVideo || Ugoira.Is(media.MediaUrl) ? null : App.Services?.GetService<ImageLoader>()?.TryOpenCachedPreview(media.MediaUrl);
        if (cached is not null)
            await downloader.SaveCachedAsync(cached, path, progress, token, overwrite).ConfigureAwait(false);
        else
            await downloader.DownloadAsync(media.MediaUrl, path, progress, token, overwrite).ConfigureAwait(false);
    }

    private static async Task<NozomiMedia> ResolveOriginalMediaAsync(NozomiPost post, NozomiMedia media,
        IReadOnlyList<BooruSite> sites, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (media.HasOriginal == true) return media;
        if (media.HasOriginal == false) throw new OriginalMediaUnavailableException();
        var site = sites.FirstOrDefault(source => source.Id == post.SiteId);
        if (site is null) throw new OriginalMediaUnavailableException();
        var refreshed = site.Engine == BooruEngine.Nozomi
            ? await (App.Services?.GetService<NozomiClient>()?.GetPostAsync(post.Id, token)
                ?? Task.FromResult<NozomiPost?>(null)).ConfigureAwait(false)
            : await (App.Services?.GetService<RemoteBooruClient>()?.GetPostAsync(site, post.Id, token)
                ?? Task.FromResult<NozomiPost?>(null)).ConfigureAwait(false);
        // Match the saved item even if the source reordered a multi-image post.
        var original = refreshed?.MediaItems.FirstOrDefault(item =>
            item.MediaUrl == media.MediaUrl || item.ThumbnailUrl == media.ThumbnailUrl);
        if (original is null && post.MediaItems.Count == 1 && refreshed?.MediaItems.Count == 1)
            original = refreshed.MediaItems[0];
        if (original is not { HasOriginal: true })
            throw new OriginalMediaUnavailableException();
        return original;
    }

    private sealed class OriginalMediaUnavailableException : IOException
    {
        public OriginalMediaUnavailableException() : base("The source did not provide the original media.") { }
    }

    private async void OnShowDownloadFolder(object? sender, RoutedEventArgs e) =>
        await ShowDownloadFolderAsync();

    private async Task ShowDownloadFolderAsync()
    {
        if (_downloadFolder is not { } folder || Gallery is not { } model || TopLevel.GetTopLevel(this) is not { } owner)
            return;

        try
        {
            if (Directory.Exists(folder) && await owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder)))
                return;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Unable to open download folder: {0}", ex.Message);
        }
        model.ActionMessage = LocalizationService.Instance.Get("Library_FolderUnavailable");
    }

    // Never invokes the folder picker: restores the remembered grant or checks the default desktop folder.
    private async Task<DownloadedGalleryFolder?> ResolveDownloadedGalleryFolderAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is not null && App.Services?.GetService<DownloadFolderStore>() is { } store)
        {
            var saved = await store.RestoreAsync(storage);
            if (saved is not null)
            {
                SetDownloadFolder(saved);
                return new DownloadedGalleryFolder(saved, UsesDocumentDownloadFolder ? null : saved.TryGetLocalPath());
            }
        }

        if (UsesDocumentDownloadFolder)
            return null;

        if (_downloadFolder is { } current && Directory.Exists(current))
            return new DownloadedGalleryFolder(null, current);

        if (storage is null)
            return null;

        using var downloads = await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
        if (downloads is null)
            return null;
        var existing = await downloads.GetFolderAsync("BooruLuma");
        if (existing is null)
            return null;
        SetDownloadFolder(existing);
        return new DownloadedGalleryFolder(existing, existing.TryGetLocalPath());
    }
}
