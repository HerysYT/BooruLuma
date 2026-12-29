using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Media;

public sealed record BulkMediaItem(NozomiPost Post, NozomiMedia Media, int? MediaNumber)
{
    /// <summary>Why the pages of this album could not be listed. The item then stands for the whole album.</summary>
    public Exception? AlbumError { get; init; }
}
public readonly record struct BulkDownloadProgress(int Saved, int Skipped, int Failed);
public enum BulkDownloadOutcome { Saved, Skipped }

public static class BulkMediaDownload
{
    public static async IAsyncEnumerable<BulkMediaItem> FromPosts(IEnumerable<NozomiPost> posts,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        Func<NozomiPost, CancellationToken, Task<NozomiPost>>? loadAlbum = null)
    {
        ArgumentNullException.ThrowIfNull(posts);
        var seen = new HashSet<(string Site, uint Id)>();
        await foreach (var item in ExpandPosts(posts, seen, loadAlbum, cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    public static async IAsyncEnumerable<BulkMediaItem> FromSearch(
        Func<int, CancellationToken, Task<NozomiPage>> fetchPage,
        [EnumeratorCancellation] CancellationToken cancellationToken = default, DownloadRetry? retry = null,
        Func<NozomiPost, CancellationToken, Task<NozomiPost>>? loadAlbum = null)
    {
        ArgumentNullException.ThrowIfNull(fetchPage);
        retry ??= new DownloadRetry();
        Func<NozomiPost, CancellationToken, Task<NozomiPost>>? resolveAlbum = loadAlbum is null ? null :
            (NozomiPost post, CancellationToken token) => retry.ExecuteAsync(next => loadAlbum(post, next), token);
        var seen = new HashSet<(string Site, uint Id)>();
        var offset = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await retry.ExecuteAsync(token => fetchPage(offset, token), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (page.HasMore && page.NextOffset <= offset)
                throw new InvalidDataException("O site não avançou para a próxima página. O lote foi interrompido.");

            var previousCount = seen.Count;
            await foreach (var item in ExpandPosts(page.Posts, seen, resolveAlbum, cancellationToken).ConfigureAwait(false))
                yield return item;

            if (!page.HasMore)
                yield break;
            if (page.Posts.Count > 0 && seen.Count == previousCount)
                throw new InvalidDataException("O site repetiu resultados anteriores. O lote foi interrompido.");
            offset = page.NextOffset;
        }
    }

    public static async Task<BulkDownloadProgress> RunAsync(IAsyncEnumerable<BulkMediaItem> items,
        Func<BulkMediaItem, CancellationToken, Task<BulkDownloadOutcome>> save,
        IProgress<BulkDownloadProgress>? progress, CancellationToken cancellationToken, DownloadRetry? retry = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(save);
        retry ??= new DownloadRetry();
        var sync = new object();
        var result = new BulkDownloadProgress();
        BooruAuthenticationException? accessError = null;
        progress?.Report(result);
        await Parallel.ForEachAsync(items,
            new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken },
            async (item, token) =>
            {
                BulkDownloadOutcome outcome = default;
                var failed = false;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (item.AlbumError is { } error && (retry.IsStopped || error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }))
                        ExceptionDispatchInfo.Throw(error);
                    failed = item.AlbumError is not null;
                    if (!failed) outcome = await retry.ExecuteAsync(cancellation => save(item, cancellation), token).ConfigureAwait(false);
                }
                catch (HttpRequestException error) when (!token.IsCancellationRequested && !retry.IsStopped &&
                    error.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    failed = true;
                }
                catch (Exception error) when (!token.IsCancellationRequested && !retry.IsStopped &&
                    error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
                {
                    failed = true;
                }

                lock (sync)
                {
                    accessError ??= item.AlbumError as BooruAuthenticationException;
                    result = failed ? result with { Failed = result.Failed + 1 } : outcome switch
                    {
                        BulkDownloadOutcome.Saved => result with { Saved = result.Saved + 1 },
                        BulkDownloadOutcome.Skipped => result with { Skipped = result.Skipped + 1 },
                        _ => throw new InvalidOperationException("Resultado de download inválido.")
                    };
                    progress?.Report(result);
                }
            }).ConfigureAwait(false);
        // One album may need an account. When nothing could be read, the account is the problem.
        return accessError is not null && result.Saved + result.Skipped == 0 ? throw accessError : result;
    }

    private static async IAsyncEnumerable<BulkMediaItem> ExpandPosts(IEnumerable<NozomiPost> posts,
        HashSet<(string Site, uint Id)> seen, Func<NozomiPost, CancellationToken, Task<NozomiPost>>? loadAlbum,
        [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var result in posts)
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add((result.SiteId, result.Id)))
                continue;
            var post = result;
            Exception? albumError = null;
            try
            {
                if (result.NeedsAlbumDetails)
                    post = await (loadAlbum ?? throw new InvalidDataException("As páginas do álbum ainda não foram carregadas."))
                        (result, token).ConfigureAwait(false);
            }
            // A deleted or private album must not cancel the others.
            catch (Exception error) when (!token.IsCancellationRequested) { albumError = error; }
            if (albumError is not null)
            {
                yield return new BulkMediaItem(result, result.MediaItems[0], null) { AlbumError = albumError };
                continue;
            }
            for (var index = 0; index < post.MediaItems.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                yield return new BulkMediaItem(post, post.MediaItems[index],
                    post.MediaItems.Count > 1 ? index + 1 : null);
            }
        }
    }
}
