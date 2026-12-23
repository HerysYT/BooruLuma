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
        var ratings = ContentRatings.GetSelection(site);
        // The order does not change what a full download saves, and Gelbooru stops ordered searches early.
        // On Pixiv it is a filter.
        query = await BuildServerQueryAsync(site, query, PopularFirst && site.Engine == BooruEngine.Pixiv, token);
        var items = BulkMediaDownload.FromSearch((cursor, cancellation) => site.Engine == BooruEngine.Nozomi
            ? _client.SearchForDownloadAsync(query, cursor, 48, cancellation)
            : _remote!.SearchAsync(site, query, cursor, 60, ratings, cancellation), token, retry, ResolveAlbumAsync);
        // Filter after raw page validation: hidden pages must not disguise repeated server results.
        await foreach (var item in items)
            if (!IsPostBlocked(item.Post))
                yield return item;
    }
}
