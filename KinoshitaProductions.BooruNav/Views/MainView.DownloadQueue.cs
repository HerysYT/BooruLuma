using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.ViewModels;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private DownloadJobQueue? _downloadQueue;
    private string? _queueFolderId;
    private DownloadFolderFiles? _queueFolderFiles;
    private IBackgroundDownloadSession? _queueBackgroundSession;

    private async Task EnqueueDownloadAsync(MainViewModel model, Func<CancellationTokenSource, Task> execute,
        string? key = null)
    {
        if (_downloadQueue is null)
        {
            _downloadQueue = new DownloadJobQueue();
            _downloadQueue.CountChanged += count =>
            {
                model.QueuedDownloadCount = count;
                model.IsDownloading = count > 0;
                if (count == 0)
                {
                    _queueBackgroundSession?.Dispose();
                    _queueBackgroundSession = null;
                    _queueFolderId = null;
                    _queueFolderFiles = null;
                }
            };
        }
        try
        {
            var pending = _downloadQueue.EnqueueAsync(async cancellation =>
            {
                _downloadCancellation = cancellation;
                try { await execute(cancellation); }
                finally { _downloadCancellation = null; }
            }, key);
            await pending;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to complete queued download: {0}", error.GetType().Name);
            model.ActionMessage = LocalizationService.Instance.Get("Library_DownloadFailed");
        }
    }

    private void CancelDownloadQueue() => _downloadQueue?.Cancel();

    private async Task<DownloadFolderFiles> ReadQueueFolderFilesAsync(IStorageFolder folder, string? localPath,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folderId = folder.Path.AbsoluteUri;
        if (_queueFolderFiles is not null && _queueFolderId == folderId) return _queueFolderFiles;
        var files = await GetCurrentFolderSnapshotAsync(folderId, token) ??
            await DownloadFolderFiles.ReadAsync(folder, localPath, token);
        _queueFolderId = folderId;
        _queueFolderFiles = files;
        return files;
    }

    private async Task<IBackgroundDownloadSession?> StartQueueBackgroundDownloadAsync(CancellationTokenSource cancellation)
    {
        return _queueBackgroundSession ??= await StartBackgroundDownloadAsync(
            cancellation, () => Dispatcher.UIThread.Post(CancelDownloadQueue));
    }
}
