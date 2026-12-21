using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;

namespace KinoshitaProductions.BooruNav.Media;

/// <summary>Persists the grant returned by the system folder picker, including Android content URIs.</summary>
public sealed class DownloadFolderStore(string path, Func<Uri, bool>? hasDocumentGrant = null)
{
    public Task<IStorageFolder?> RestoreAsync(IStorageProvider provider) =>
        Task.Run(() => RestoreCoreAsync(provider));

    private async Task<IStorageFolder?> RestoreCoreAsync(IStorageProvider provider)
    {
        IStorageFolder? folder = null;
        try
        {
            if (!File.Exists(path)) return null;
            var bookmark = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(bookmark)) return null;
            folder = await provider.OpenFolderBookmarkAsync(bookmark).ConfigureAwait(false);
            if (folder?.Path is { Scheme: "content" } address)
            {
                if (hasDocumentGrant is not null)
                {
                    if (!hasDocumentGrant(address))
                        throw new UnauthorizedAccessException("The selected folder's access grant was revoked.");
                }
                else
                {
                    await using var children = folder.GetItemsAsync().GetAsyncEnumerator();
                    if (await children.MoveNextAsync().ConfigureAwait(false))
                        children.Current.Dispose();
                }
            }
            else if (folder is not null)
                await folder.GetBasicPropertiesAsync().ConfigureAwait(false);
            return folder;
        }
        catch (Exception error)
        {
            folder?.Dispose();
            Trace.TraceWarning("Unable to restore the download folder: {0}", error.GetType().Name);
            return null;
        }
    }

    public async Task RememberAsync(IStorageFolder folder)
    {
        if (!folder.CanBookmark)
            throw new UnauthorizedAccessException("The selected folder cannot retain an access grant.");
        var bookmark = await folder.SaveBookmarkAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(bookmark))
            throw new UnauthorizedAccessException("The system did not grant persistent folder access.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, bookmark).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
