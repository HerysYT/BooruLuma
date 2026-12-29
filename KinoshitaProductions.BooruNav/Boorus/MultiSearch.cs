using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

internal sealed record ParsedMultiQuery(IReadOnlyList<string> Parts, bool Popular);

/// <summary>Splits a search box query into up to six independent searches joined by "," or " | ".</summary>
internal static class MultiQuery
{
    public const int MaximumParts = 6;

    /// <summary>
    /// Raw character spans separated by "," or by "|" with whitespace on both sides.
    /// Keeps Nozomi's inline "tag|Tag" syntax (no spaces) inside a single span.
    /// </summary>
    public static IReadOnlyList<(int Start, int End)> SplitSpans(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [(0, 0)];

        var spans = new List<(int Start, int End)>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (!IsSeparatorAt(text, index))
                continue;
            spans.Add((start, index));
            start = index + 1;
        }
        spans.Add((start, text.Length));
        return spans;
    }

    public static (int Start, int End) ActivePartSpan(string? text, int caret)
    {
        if (string.IsNullOrEmpty(text))
            return (0, 0);

        caret = Math.Clamp(caret, 0, text.Length);
        foreach (var span in SplitSpans(text))
            if (caret <= span.End)
                return span;
        return (text.Length, text.Length);
    }

    public static bool HasMultipleParts(string? text) => SplitSpans(text).Count > 1;

    public static bool HasContent(string? query) =>
        !string.IsNullOrWhiteSpace(query) &&
        SplitSpans(query).Any(span => !string.IsNullOrWhiteSpace(query[span.Start..span.End]));

    public static ParsedMultiQuery Parse(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new ParsedMultiQuery([""], Popular: false);

        var popular = false;
        var parts = new List<string>(MaximumParts);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (start, end) in SplitSpans(query))
        {
            var part = query[start..end].Trim();
            if (part.Length == 0)
                continue;
            if (PopularOrder.Take(ref part))
                popular = true;
            if (part.Length == 0)
                continue;
            if (parts.Count < MaximumParts && seen.Add(NormalizeKey(part)))
                parts.Add(part);
        }

        return new ParsedMultiQuery(parts.Count > 0 ? parts : [""], popular);
    }

    private static bool IsSeparatorAt(string text, int index) =>
        text[index] == ',' ||
        (text[index] == '|' && index > 0 && char.IsWhiteSpace(text[index - 1]) &&
            index + 1 < text.Length && char.IsWhiteSpace(text[index + 1]));

    private static string NormalizeKey(string part) =>
        string.Join(' ', part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>
/// Runs one or more prepared search parts together for gallery browsing, infinite scroll,
/// previous pages and bulk downloads, bounding concurrency and keeping partial pages alive.
/// </summary>
internal sealed class MultiSearch
{
    public const int MaximumConcurrency = 2;
    private readonly Func<string, int, int, CancellationToken, Task<NozomiPage>> _fetchPart;
    private readonly SemaphoreSlim _slots = new(MaximumConcurrency, MaximumConcurrency);
    private readonly object _sync = new();
    private readonly int?[] _exhaustedFrom;
    private readonly int?[] _knownTotals;

    public MultiSearch(IReadOnlyList<string> parts, bool popular,
        Func<string, int, int, CancellationToken, Task<NozomiPage>> fetchPart)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(fetchPart);
        if (parts.Count == 0)
            throw new ArgumentException("At least one query part is required.", nameof(parts));

        Parts = parts;
        Popular = popular;
        _fetchPart = fetchPart;
        _exhaustedFrom = new int?[parts.Count];
        _knownTotals = new int?[parts.Count];
    }

    public IReadOnlyList<string> Parts { get; }
    public bool Popular { get; }

    public void ResetExhausted()
    {
        lock (_sync)
        {
            Array.Clear(_exhaustedFrom);
            Array.Clear(_knownTotals);
        }
    }

    public Task<NozomiPage> ReadPageAsync(int offset, int pageSize, CancellationToken token) =>
        Parts.Count == 1
            ? _fetchPart(Parts[0], offset, pageSize, token)
            : ReadCombinedPageAsync(offset, pageSize, token);

    private async Task<NozomiPage> ReadCombinedPageAsync(int offset, int pageSize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var activeIndices = new List<int>(Parts.Count);
        var skippedTotals = new int?[Parts.Count];
        lock (_sync)
        {
            for (var index = 0; index < Parts.Count; index++)
            {
                if (_exhaustedFrom[index] is { } exhausted && offset >= exhausted)
                    skippedTotals[index] = _knownTotals[index];
                else
                    activeIndices.Add(index);
            }
        }

        if (activeIndices.Count == 0)
            return new NozomiPage([], offset + 1, false, CombineTotals(skippedTotals, pages: null));

        var pages = new NozomiPage?[Parts.Count];
        var failures = new Exception?[Parts.Count];
        Exception? critical = null;
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(token);

        await Task.WhenAll(activeIndices.Select(FetchPartAsync)).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        if (critical is not null)
            ExceptionDispatchInfo.Throw(critical);

        var succeeded = new List<NozomiPage>(activeIndices.Count);
        foreach (var index in activeIndices)
            if (pages[index] is { } page)
                succeeded.Add(page);

        if (succeeded.Count == 0)
        {
            if (failures.FirstOrDefault(error => error is not null) is { } firstFailure)
                ExceptionDispatchInfo.Throw(firstFailure);
            return new NozomiPage([], offset + 1, false, null);
        }

        var posts = MergePosts(succeeded, Popular);
        var hasMore = succeeded.Any(page => page.HasMore && page.NextOffset > offset);
        var nextOffset = hasMore
            ? succeeded.Where(page => page.HasMore && page.NextOffset > offset).Min(page => page.NextOffset)
            : Math.Max(offset, succeeded.Max(page => page.NextOffset));
        var total = CombineTotals(skippedTotals, pages);
        return new NozomiPage(posts, nextOffset, hasMore, total);

        async Task FetchPartAsync(int index)
        {
            var entered = false;
            try
            {
                await _slots.WaitAsync(abort.Token).ConfigureAwait(false);
                entered = true;
                var page = await _fetchPart(Parts[index], offset, pageSize, abort.Token).ConfigureAwait(false);
                pages[index] = page;
                RecordPaginationState(index, offset, page);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && abort.IsCancellationRequested)
            {
            }
            catch (Exception error) when (IsCriticalFailure(error))
            {
                Interlocked.CompareExchange(ref critical, error, null);
                abort.Cancel();
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                failures[index] = error;
            }
            finally
            {
                if (entered)
                    _slots.Release();
            }
        }
    }

    private void RecordPaginationState(int index, int offset, NozomiPage page)
    {
        lock (_sync)
        {
            if (!page.HasMore)
            {
                var exhaustedAt = page.Posts.Count == 0 ? offset : Math.Max(offset + 1, page.NextOffset);
                if (_exhaustedFrom[index] is null || exhaustedAt < _exhaustedFrom[index]!.Value)
                {
                    _exhaustedFrom[index] = exhaustedAt;
                    _knownTotals[index] = page.TotalCount;
                }
                else if (page.TotalCount is not null)
                {
                    _knownTotals[index] = page.TotalCount;
                }
            }
            else if (_exhaustedFrom[index] is { } previous && offset >= previous)
            {
                _exhaustedFrom[index] = null;
                _knownTotals[index] = null;
            }
        }
    }

    private int? CombineTotals(int?[] skippedTotals, NozomiPage?[]? pages)
    {
        long sum = 0;
        for (var index = 0; index < Parts.Count; index++)
        {
            var partTotal = pages is not null && pages[index] is { } page
                ? page.TotalCount
                : skippedTotals[index];
            if (partTotal is null)
                return null;
            sum += partTotal.Value;
        }
        return (int)Math.Min(int.MaxValue, sum);
    }

    private static List<NozomiPost> MergePosts(List<NozomiPage> pages, bool popular)
    {
        var seen = new HashSet<(string SiteId, uint Id)>();
        if (popular)
        {
            var interleaved = new List<NozomiPost>();
            var maxCount = pages.Max(page => page.Posts.Count);
            for (var rank = 0; rank < maxCount; rank++)
            {
                foreach (var page in pages)
                {
                    if (rank < page.Posts.Count && page.Posts[rank] is { } post && seen.Add((post.SiteId, post.Id)))
                        interleaved.Add(post);
                }
            }
            return interleaved;
        }

        var combined = new List<NozomiPost>();
        foreach (var page in pages)
        {
            foreach (var post in page.Posts)
            {
                if (seen.Add((post.SiteId, post.Id)))
                    combined.Add(post);
            }
        }
        return combined.OrderByDescending(static post => post.Id).ToList();
    }

    // Rate limits and missing credentials apply to the whole site and must never be hidden by another part.
    private static bool IsCriticalFailure(Exception error) => error is BooruAuthenticationException or
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };
}
