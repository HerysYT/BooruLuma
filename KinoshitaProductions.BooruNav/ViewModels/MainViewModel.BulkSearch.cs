using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Media;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    internal async IAsyncEnumerable<BulkMediaItem> EnumerateBulkSearch(BooruSite site, string query,
        [EnumeratorCancellation] CancellationToken token,
        DownloadRetry? retry = null)
    {
        await InitializeTagBlocksAsync();
        var search = await PrepareSearchAsync(site, query, PopularFirst, forBulkDownload: true, token);
        var pageSize = site.Engine == BooruEngine.Nozomi ? 48 : 60;
        var items = BulkMediaDownload.FromSearch((cursor, cancellation) => search.ReadPageAsync(cursor, pageSize, cancellation),
            token, retry, ResolveAlbumAsync);
        // Filter after raw page validation: hidden pages must not disguise repeated server results.
        await foreach (var item in items)
            if (!IsPostBlocked(item.Post))
                yield return item;
    }
}
