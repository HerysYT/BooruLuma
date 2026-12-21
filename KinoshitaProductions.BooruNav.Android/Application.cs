using Android.App;
using Android.Runtime;
using System;
using System.Linq;
using Android.Provider;
using Avalonia;
using Avalonia.Android;
using KinoshitaProductions.BooruNav.Media;

namespace KinoshitaProductions.BooruNav.Android
{
    [Application]
    public class Application : AvaloniaAndroidApplication<App>
    {
        protected Application(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer)
        {
        }

        protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        {
            App.BackgroundDownloads = new AndroidBackgroundDownloadService();
            App.BooruKeyProtector = new AndroidBooruKeyProtector();
            App.HasDownloadFolderGrant = HasDownloadFolderGrant;
            App.DownloadDocumentExists = DownloadDocumentExists;
            VideoPlayback.CreateSession = () => new AndroidVideoPlaybackSession();
            return base.CustomizeAppBuilder(builder)
            .WithInterFont();
        }

        private bool HasDownloadFolderGrant(Uri address)
        {
            using var uri = global::Android.Net.Uri.Parse(address.OriginalString);
            return uri is not null && ContentResolver?.PersistedUriPermissions?.Any(grant =>
                grant.IsReadPermission && grant.IsWritePermission && uri.Equals(grant.Uri)) == true;
        }

        private bool? DownloadDocumentExists(Uri address, string name)
        {
            // The system external storage provider uses IDs in the form volume:relative/path.
            // Other providers can assign opaque IDs and use Avalonia's regular lookup.
            if (address.Scheme != "content" || address.Host != "com.android.externalstorage.documents" ||
                ContentResolver is not { } resolver)
                return null;

            try
            {
                using var tree = global::Android.Net.Uri.Parse(address.OriginalString);
                if (tree is null || !DocumentsContract.IsTreeUri(tree)) return null;
                var parent = DocumentsContract.IsDocumentUri(this, tree)
                    ? DocumentsContract.GetDocumentId(tree)
                    : DocumentsContract.GetTreeDocumentId(tree);
                if (string.IsNullOrEmpty(parent)) return null;
                var volume = parent.IndexOf(':');
                if (volume <= 0) return null;
                var path = volume == parent.Length - 1 ? parent + name : parent.TrimEnd('/') + "/" + name;
                using var document = DocumentsContract.BuildDocumentUriUsingTree(tree, path);
                if (document is null) return null;
                using var result = resolver.Query(document, [DocumentsContract.Document.ColumnMimeType], null, null, null);
                return result?.MoveToFirst() == true &&
                    !string.Equals(result.GetString(0), DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal);
            }
            catch (Java.IO.FileNotFoundException) { return false; }
            catch (Java.Lang.IllegalArgumentException) { return null; }
        }
    }
}
