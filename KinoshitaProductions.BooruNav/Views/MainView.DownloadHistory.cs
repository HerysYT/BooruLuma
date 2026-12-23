using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Media;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private DownloadHistoryStore? _downloadHistory;
    private IInputElement? _focusBeforeDownloadHistory;
    private bool _historyCloseWired;

    private DownloadHistoryStore HistoryStore => _downloadHistory ??= App.Services?.GetService<DownloadHistoryStore>() ??
        new DownloadHistoryStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BooruNav", "download-history.json"));

    private async void OnOpenDownloadHistory(object? sender, RoutedEventArgs e)
    {
        var overlay = this.FindControl<DownloadHistoryView>("DownloadHistoryOverlay");
        if (overlay is null || overlay.IsVisible) return;
        BulkDownloadButton.Flyout?.Hide();
        if (Classes.Contains("phone"))
            MobileGalleryOptionsButton.Flyout?.Hide();
        OpenDownloadsButton.Focus();
        DismissTagSuggestions();
        _focusBeforeDownloadHistory = TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement();
        if (!_historyCloseWired)
        {
            overlay.Closed += (_, _) =>
            {
                GallerySurface.IsEnabled = true;
                if (_focusBeforeDownloadHistory?.Focus() != true)
                    OpenDownloadsButton.Focus();
                _focusBeforeDownloadHistory = null;
            };
            _historyCloseWired = true;
        }
        GallerySurface.IsEnabled = false;
        await overlay.ShowAsync(HistoryStore, FindSavedFilesAsync, OpenSavedFileAsync);
    }

    private async Task<IReadOnlyDictionary<string, IStorageFile>> FindSavedFilesAsync(IReadOnlyCollection<string> names,
        CancellationToken token)
    {
        // Opening the list must never bring up the folder picker.
        if (TopLevel.GetTopLevel(this)?.StorageProvider is { } storage && App.Services?.GetService<DownloadFolderStore>() is { } store)
        {
            using var folder = await store.RestoreAsync(storage) ??
                (UsesDocumentDownloadFolder ? null : await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads));
            if (folder is not null)
                return await DownloadFolderFiles.FindAsync(folder, names, token);
        }
        return new Dictionary<string, IStorageFile>();
    }

    private async Task<bool> OpenSavedFileAsync(IStorageFile file)
    {
        try { return App.OpenDocument is { } open ? open(file.Path) : TopLevel.GetTopLevel(this) is { } owner && await owner.Launcher.LaunchFileAsync(file); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to open a saved file: {0}", error.GetType().Name);
            return false;
        }
    }

    private bool TryCloseDownloadHistory()
    {
        var overlay = this.FindControl<DownloadHistoryView>("DownloadHistoryOverlay");
        if (overlay?.IsVisible != true) return false;
        overlay.Close();
        return true;
    }

    private async Task RecordDownloadHistoryAsync(DownloadHistoryEntry entry)
    {
        try
        {
            await HistoryStore.AppendAsync(entry);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to save download history: {0}", error.GetType().Name);
        }
    }
}
