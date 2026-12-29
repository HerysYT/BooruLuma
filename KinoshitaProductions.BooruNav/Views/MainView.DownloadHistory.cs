using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
        await overlay.ShowAsync(
            ResolveDownloadedGalleryFolderAsync,
            openFolder: UsesDocumentDownloadFolder ? null : ShowDownloadFolderAsync,
            historyStore: HistoryStore,
            videoPreferences: App.Services?.GetService<VideoPreferencesStore>());
    }

    private bool TryCloseDownloadHistory()
    {
        var overlay = this.FindControl<DownloadHistoryView>("DownloadHistoryOverlay");
        return overlay?.HandleBack() == true;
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
