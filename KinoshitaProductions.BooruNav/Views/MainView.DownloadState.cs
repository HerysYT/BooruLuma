using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private MainViewModel? _downloadStateModel;
    private Window? _downloadStateWindow;
    private string? _downloadStateFolder;
    private string? _downloadStateLocalPath;
    private CancellationTokenSource? _folderRead;
    private Task<DownloadFolderFiles?>? _folderReadTask;
    private DownloadFolderFiles? _lastFolderFiles;
    private DateTime _lastFolderRead;
    private readonly HashSet<string> _filesAddedDuringRead = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _downloadMarksSync = new();
    private readonly Dictionary<(string Folder, string Name), NozomiPost?> _pendingDownloadMarks = new();
    private bool _downloadMarksScheduled;

    private void ObserveDownloadFolderRefresh(MainViewModel? model)
    {
        if (_downloadStateModel is not null)
            _downloadStateModel.DownloadFolderRefreshRequested -= OnDownloadFolderRefreshRequested;
        if (_downloadStateWindow is not null)
            _downloadStateWindow.Activated -= OnDownloadFolderRefreshRequested;

        _folderRead?.Cancel();
        _folderRead = null;
        _folderReadTask = null;
        _lastFolderFiles = null;
        _downloadStateFolder = null;
        _downloadStateLocalPath = null;
        _downloadStateModel = model;
        _downloadStateWindow = model is null ? null : TopLevel.GetTopLevel(this) as Window;
        if (model is not null)
            model.DownloadFolderRefreshRequested += OnDownloadFolderRefreshRequested;
        if (_downloadStateWindow is not null)
            _downloadStateWindow.Activated += OnDownloadFolderRefreshRequested;
    }

    private void OnDownloadFolderRefreshRequested(object? sender, EventArgs e) => RefreshDownloadedFiles(force: true);

    private void UseDownloadFolder(IStorageFolder folder)
    {
        if (Gallery is not { } model) return;
        var identifier = folder.Path.AbsoluteUri;
        if (_downloadStateFolder == identifier)
        {
            RefreshDownloadedFiles();
            return;
        }

        _folderRead?.Cancel();
        _folderRead = null;
        _folderReadTask = null;
        _lastFolderFiles = null;
        _downloadStateFolder = identifier;
        _downloadStateLocalPath = UsesDocumentDownloadFolder ? null : folder.TryGetLocalPath();
        model.ReplaceDownloadedFiles(new DownloadFolderFiles());
        RefreshDownloadedFiles(force: true);
    }

    private void RefreshDownloadedFiles(bool force = false)
    {
        if (_downloadStateFolder is not { } identifier || _folderRead is not null ||
            !force && DateTime.UtcNow - _lastFolderRead < TimeSpan.FromSeconds(3) ||
            Gallery is not { } model)
            return;

        _folderReadTask = ReadDownloadedFilesAsync(model, identifier, _downloadStateLocalPath);
    }

    private async Task<DownloadFolderFiles?> GetCurrentFolderSnapshotAsync(string folderId, CancellationToken token)
    {
        if (folderId != _downloadStateFolder) return null;
        if (_folderRead is not null && _folderReadTask is { } pending)
            return await pending.WaitAsync(token);
        return DateTime.UtcNow - _lastFolderRead < TimeSpan.FromSeconds(3) ? _lastFolderFiles : null;
    }

    private async Task<DownloadFolderFiles?> ReadDownloadedFilesAsync(MainViewModel model, string identifier, string? localPath)
    {
        using var cancellation = new CancellationTokenSource();
        _folderRead = cancellation;
        _lastFolderRead = DateTime.UtcNow;
        _lastFolderFiles = null;
        _filesAddedDuringRead.Clear();
        try
        {
            DownloadFolderFiles files;
            if (localPath is not null)
                files = await DownloadFolderFiles.ReadLocalAsync(localPath, cancellation.Token);
            else
            {
                var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
                var store = App.Services?.GetService<DownloadFolderStore>();
                if (storage is null || store is null) return null;
                var folder = await store.RestoreAsync(storage);
                try
                {
                    if (folder is null || folder.Path.AbsoluteUri != identifier) return null;
                    files = await DownloadFolderFiles.ReadAsync(folder, null, cancellation.Token);
                }
                finally { DownloadFileNames.Release(folder); }
            }

            if (_folderRead != cancellation || !ReferenceEquals(Gallery, model)) return null;
            foreach (var name in _filesAddedDuringRead)
                files.Add(name);
            _lastFolderFiles = files;
            _lastFolderRead = DateTime.UtcNow;
            model.ReplaceDownloadedFiles(files);
            return files;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (DirectoryNotFoundException)
        {
            if (_folderRead == cancellation && ReferenceEquals(Gallery, model))
                model.ReplaceDownloadedFiles(new DownloadFolderFiles());
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to read saved downloads: {0}", error.GetType().Name);
        }
        finally
        {
            if (_folderRead == cancellation) _folderRead = null;
        }
        return null;
    }

    private void MarkDownloadPresent(string folderId, string fileName, NozomiPost? post = null)
    {
        lock (_downloadMarksSync)
        {
            _pendingDownloadMarks[(folderId, fileName)] = post;
            if (_downloadMarksScheduled) return;
            _downloadMarksScheduled = true;
        }
        _ = FlushDownloadMarksAsync();
    }

    private async Task FlushDownloadMarksAsync()
    {
        // A batch of tiny files should trigger one gallery refresh, not one per document.
        await Task.Delay(100).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            KeyValuePair<(string Folder, string Name), NozomiPost?>[] pending;
            lock (_downloadMarksSync)
            {
                pending = _pendingDownloadMarks.ToArray();
                _pendingDownloadMarks.Clear();
                _downloadMarksScheduled = false;
            }
            if (_downloadStateFolder is not { } folder || Gallery is not { } model) return;
            var completed = pending.Where(pair => pair.Key.Folder == folder)
                .Select(pair => (FileName: pair.Key.Name, Post: pair.Value)).ToArray();
            if (completed.Length == 0) return;
            foreach (var (name, _) in completed)
            {
                if (_folderRead is not null) _filesAddedDuringRead.Add(name);
                _lastFolderFiles?.Add(name);
            }
            model.AddDownloadedFiles(completed);
        }, DispatcherPriority.Background);
    }
}
