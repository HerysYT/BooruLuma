using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Boorus;

namespace KinoshitaProductions.BooruNav.Nozomi;

public sealed class NozomiClient : IDisposable
{
    public const string Referer = "https://nozomi.la/";
    public const string UserAgent = "BooruNav/1.0";
    private const string DataHost = "https://j.gold-usergeneratedcontent.net/";
    private const int MaximumIndexBytes = 32 * 1024 * 1024;
    private const int MaximumMetadataBytes = 2 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private const int MaximumCachedFilters = 6;
    private readonly SemaphoreSlim _searchGate = new(1, 1);
    private readonly List<CachedFilter> _filterCache = [];

    public NozomiClient(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 8
        }) { Timeout = TimeSpan.FromSeconds(45) };
    }

    public Task<NozomiPage> SearchAsync(string query, int offset = 0, int pageSize = 48,
        CancellationToken cancellationToken = default) => SearchAsync(query, offset, pageSize, true, cancellationToken);

    internal Task<NozomiPage> SearchForDownloadAsync(string query, int offset, int pageSize, CancellationToken token) =>
        SearchAsync(query, offset, pageSize, false, token);

    private async Task<NozomiPage> SearchAsync(string query, int offset, int pageSize, bool retryRequests,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (pageSize is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        var popular = PopularOrder.Take(ref query);
        var terms = ParseTerms(query);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        cancellationToken = deadline.Token;
        await _searchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var filterQuery = string.Join(" ", terms) + (popular ? " " + PopularOrder.Term : "");
            CachedFilter? cached = null;
            if (offset > 0)
            {
                var found = _filterCache.FindIndex(entry => entry.Query == filterQuery);
                if (found >= 0)
                {
                    cached = _filterCache[found];
                    if (found != _filterCache.Count - 1)
                    {
                        _filterCache.RemoveAt(found);
                        _filterCache.Add(cached);
                    }
                }
            }
            if (cached is null)
            {
                string primary = terms.FirstOrDefault(term => !term.StartsWith('-')) ?? "";
                var filterTerms = terms.Where(term => term != primary).ToArray();
                uint[]? primaryIds = null;
                var filters = new List<(uint[] Ids, bool Exclude)>(filterTerms.Length);
                if (primary.Length > 0)
                    (primary, primaryIds) = await ReadTagIndexAsync(primary, retryRequests, cancellationToken, popular: popular)
                        .ConfigureAwait(false);
                foreach (string term in filterTerms)
                {
                    bool exclude = term.StartsWith('-');
                    var (_, ids) = await ReadTagIndexAsync(exclude ? term[1..] : term, retryRequests, cancellationToken,
                        allowRangeFallback: false)
                        .ConfigureAwait(false);
                    if (ids is null)
                        throw new InvalidDataException("Não foi possível carregar o índice de uma tag.");
                    if (filters.Sum(filter => (long)filter.Ids.Length) + ids.Length > MaximumIndexBytes / 2)
                        throw new InvalidDataException("As tags desta busca têm índices muito grandes. Refine a busca.");
                    Array.Sort(ids);
                    filters.Add((ids, exclude));
                }
                cached = new CachedFilter(filterQuery, primary, primaryIds, filters);
                _filterCache.RemoveAll(entry => entry.Query == filterQuery);
                var entryBytes = cached.ByteSize;
                while (_filterCache.Count > 0 && (_filterCache.Count >= MaximumCachedFilters ||
                    _filterCache.Sum(entry => entry.ByteSize) + entryBytes > MaximumIndexBytes))
                    _filterCache.RemoveAt(0);
                _filterCache.Add(cached);
            }

            var posts = new List<NozomiPost>(pageSize);
            int cursor = offset;
            int? totalCount = null;
            bool hasMore = true;
            // Bound work for very sparse intersections. The returned cursor lets the UI continue safely.
            for (int batch = 0; batch < 64 && posts.Count < pageSize && hasMore; batch++)
            {
                int requested = pageSize - posts.Count;
                var index = cached.PrimaryIds is { } ids
                    ? SliceIndex(ids, cursor, requested)
                    : await ReadIndexRangeAsync(cached.PrimaryTerm, cursor, requested, retryRequests, popular, cancellationToken)
                        .ConfigureAwait(false);
                totalCount = index.TotalCount;
                cursor += index.Ids.Length;
                hasMore = index.HasMore;
                uint[] matchingIds = index.Ids.Where(id => cached.Filters.All(filter =>
                    (Array.BinarySearch(filter.Ids, id) >= 0) != filter.Exclude)).Distinct().ToArray();
                var loaded = new NozomiPost?[matchingIds.Length];
                await Parallel.ForEachAsync(Enumerable.Range(0, matchingIds.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken },
                    async (i, token) => loaded[i] = await ReadPostAsync(matchingIds[i], retryRequests, token).ConfigureAwait(false))
                    .ConfigureAwait(false);
                posts.AddRange(loaded.OfType<NozomiPost>());
                cancellationToken.ThrowIfCancellationRequested();
            }
            return new NozomiPage(posts, cursor, hasMore, cached.Filters.Count == 0 ? totalCount : null);
        }
        finally
        {
            _searchGate.Release();
        }
    }

    private static string[] ParseTerms(string query)
    {
        var terms = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(term => AnyCase(term.Replace("/", "", StringComparison.Ordinal))).Distinct().ToArray();
        if (terms.Length > 8 || terms.Any(term => term.Length is 0 or > 200 || term == "-"))
            throw new ArgumentException("Use até oito tags válidas, separadas por espaços.", nameof(query));
        return terms;
    }

    // The site keeps "milf", "Milf" and "MILF" in separate indexes, and most posts are in the lower case one.
    private static string AnyCase(string term)
    {
        var lower = term.ToLowerInvariant();
        return lower == term || term.Contains('|') ? term : lower + "|" + (term[0] == '-' ? term[1..] : term);
    }

    private static string IndexUrl(string term, bool popular) => DataHost + (term.Length == 0
        ? popular ? "index-Popular.nozomi" : "index.nozomi"
        : popular ? "nozomi/popular/" + Uri.EscapeDataString(term) + "-Popular.nozomi" : "nozomi/" + Uri.EscapeDataString(term) + ".nozomi");

    private static (uint[] Ids, int? TotalCount, bool HasMore) SliceIndex(uint[] ids, int offset, int count)
    {
        int length = Math.Min(count, Math.Max(0, ids.Length - offset));
        return (length == 0 ? [] : ids.AsSpan(offset, length).ToArray(), ids.Length, offset + length < ids.Length);
    }

    private async Task<(string Term, uint[]? Ids)> ReadTagIndexAsync(string term, bool retryRequests,
        CancellationToken token, bool allowRangeFallback = true, bool popular = false)
    {
        // "big_ass|bigass" are spellings of one tag that the site indexes apart. Newest posts have the highest IDs.
        if (term.Contains('|'))
        {
            var names = term.Split('|', StringSplitOptions.RemoveEmptyEntries);
            var indexes = new List<uint[]>(names.Length);
            foreach (var name in names)
            {
                if ((await ReadTagIndexAsync(name, retryRequests, token, allowRangeFallback, popular).ConfigureAwait(false)).Ids is not { } found)
                    return (names[0], null);
                indexes.Add(found);
            }
            return (term, (popular
                ? indexes.SelectMany(found => found.Select((id, rank) => (id, rank))).OrderBy(item => item.rank).Select(item => item.id).Distinct()
                : indexes.SelectMany(found => found).Distinct().OrderDescending()).ToArray());
        }
        while (true)
        {
            using var request = CreateRequest(IndexUrl(term, popular));
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await SendAsync(request, retryRequests, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Nozomi uses an unqualified index for some artists, including motylek.
                const string artistPrefix = "artist:";
                if (term.StartsWith(artistPrefix, StringComparison.OrdinalIgnoreCase) && term.Length > artistPrefix.Length)
                {
                    term = term[artistPrefix.Length..];
                    continue;
                }
                return (term, []);
            }
            EnsureSuccess(response);
            if (allowRangeFallback && response.Content.Headers.ContentLength is null or > MaximumIndexBytes)
                return (term, null);

            byte[] bytes = await ReadBoundedAsync(response.Content, MaximumIndexBytes, token).ConfigureAwait(false);
            return (term, DecodeIds(bytes));
        }
    }

    private async Task<(uint[] Ids, int? TotalCount, bool HasMore)> ReadIndexRangeAsync(
        string term, int offset, int count, bool retryRequests, bool popular, CancellationToken token)
    {
        long start = (long)offset * 4;
        using var request = CreateRequest(IndexUrl(term, popular));
        request.Headers.Range = new RangeHeaderValue(start, start + count * 4 - 1);
        // The CDN compresses full responses when gzip is offered, defeating byte-range pagination.
        request.Headers.AcceptEncoding.ParseAdd("identity");
        using var response = await SendAsync(request, retryRequests, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.RequestedRangeNotSatisfiable)
            return ([], null, false);
        EnsureSuccess(response);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range?.From != start || range.To is null || range.To < start ||
                range.To - start + 1 > count * 4 || range.Length is not long totalBytes || totalBytes % 4 != 0 ||
                totalBytes / 4 > int.MaxValue || range.To >= totalBytes)
                throw new InvalidDataException("O Nozomi retornou uma faixa de índice inválida.");
            byte[] bytes = await ReadBoundedAsync(response.Content, count * 4, token).ConfigureAwait(false);
            if (bytes.Length != range.To - start + 1)
                throw new InvalidDataException("O índice do Nozomi foi recebido incompleto.");
            uint[] ids = DecodeIds(bytes);
            return (ids, (int)(totalBytes / 4), start + bytes.Length < totalBytes);
        }

        // Some caches ignore Range. Skip in the stream to avoid downloading the entire global index.
        long? length = response.Content.Headers.ContentLength;
        if (length is not null && (length % 4 != 0 || length / 4 > int.MaxValue))
            throw new InvalidDataException("O tamanho do índice do Nozomi é inválido.");
        await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] skipBuffer = new byte[65536];
        long skipped = 0;
        while (skipped < start)
        {
            int read = await stream.ReadAsync(skipBuffer.AsMemory(0, (int)Math.Min(skipBuffer.Length, start - skipped)), token)
                .ConfigureAwait(false);
            if (read == 0)
            {
                if (skipped % 4 != 0 || length is not null && skipped != length)
                    throw new InvalidDataException("O índice do Nozomi foi recebido incompleto.");
                return ([], (int)(skipped / 4), false);
            }
            skipped += read;
        }
        byte[] window = new byte[(count + 1) * 4];
        int received = 0;
        while (received < window.Length)
        {
            int read = await stream.ReadAsync(window.AsMemory(received), token).ConfigureAwait(false);
            if (read == 0)
                break;
            received += read;
        }
        if (received % 4 != 0 || received < window.Length && length is not null && skipped + received != length)
            throw new InvalidDataException("O índice do Nozomi foi recebido incompleto.");
        uint[] page = DecodeIds(window.AsSpan(0, Math.Min(count * 4, received)).ToArray());
        int? total = length is not null ? (int)(length / 4) : received < window.Length ? offset + received / 4 : null;
        return (page, total, received > count * 4);
    }

    public Task<NozomiPost?> GetPostAsync(uint id, CancellationToken cancellationToken = default)
    {
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id));
        return ReadPostAsync(id, retryRequests: true, cancellationToken);
    }

    private async Task<NozomiPost?> ReadPostAsync(uint id, bool retryRequests, CancellationToken token)
    {
        string key = id.ToString(CultureInfo.InvariantCulture);
        using var request = CreateRequest(DataHost + "post/" + ShardedPath(key) + ".json");
        using var response = await SendAsync(request, retryRequests, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;
        EnsureSuccess(response);
        byte[] bytes = await ReadBoundedAsync(response.Content, MaximumMetadataBytes, token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (!root.TryGetProperty("imageurls", out var imageUrls) || imageUrls.ValueKind != JsonValueKind.Array)
            return null;
        var media = new List<NozomiMedia>();
        foreach (var item in imageUrls.EnumerateArray())
        {
            string? dataId = StringProperty(item, "dataid");
            string? type = StringProperty(item, "type")?.ToLowerInvariant();
            if (string.IsNullOrEmpty(dataId) || dataId.Length > 128 || !dataId.All(char.IsAsciiHexDigit) ||
                type is not ("jpg" or "jpeg" or "png" or "webp" or "avif" or "gif" or "webm" or "mp4"))
                continue;
            bool video = type is "webm" or "mp4" ||
                (item.TryGetProperty("is_video", out var isVideo) && isVideo.ValueKind == JsonValueKind.True);
            string path = ShardedPath(dataId);
            var thumbnail = new Uri($"https://qtn.gold-usergeneratedcontent.net/{path}.{type}.webp");
            string host = video ? "v" : type == "gif" ? "g" : "w";
            string extension = video || type == "gif" ? type : "webp";
            var full = new Uri($"https://{host}.gold-usergeneratedcontent.net/{path}.{extension}");
            media.Add(new NozomiMedia(thumbnail, video ? thumbnail : full, full, video,
                IntProperty(item, "width"), IntProperty(item, "height"), extension) { HasOriginal = true });
        }
        if (media.Count == 0)
            return null;
        var tags = new Dictionary<string, TagCategory>(StringComparer.Ordinal);
        foreach (var (category, type) in new[] { ("general", TagCategory.General), ("artist", TagCategory.Artist),
                     ("copyright", TagCategory.Copyright), ("character", TagCategory.Character), ("meta", TagCategory.Metadata) })
        {
            if (!root.TryGetProperty(category, out var group) || group.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var tag in group.EnumerateArray())
            {
                string? name = StringProperty(tag, "tag");
                if (!string.IsNullOrWhiteSpace(name))
                    tags[name] = type;
            }
        }
        return new NozomiPost(id, media, tags.Keys.ToArray()) { TagCategories = tags };
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int IntProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number > 0 ? number : 0;

    private static string ShardedPath(string value) => value.Length < 3
        ? value : $"{value[^1]}/{value[^3..^1]}/{value}";

    private static uint[] DecodeIds(byte[] bytes)
    {
        if (bytes.Length % 4 != 0)
            throw new InvalidDataException("O índice do Nozomi contém um identificador incompleto.");
        var ids = new uint[bytes.Length / 4];
        for (int i = 0; i < ids.Length; i++)
            ids[i] = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(i * 4, 4));
        return ids;
    }

    public static HttpRequestMessage CreateRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Referrer = new Uri(Referer);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        return request;
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;
        var retryAfter = response.Headers.RetryAfter;
        throw new DownloadHttpException($"O Nozomi respondeu com HTTP {(int)response.StatusCode}.",
            response.StatusCode, retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage template, bool retryRequests, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var request = CreateRequest(template.RequestUri!.AbsoluteUri);
            request.Headers.Range = template.Headers.Range;
            foreach (var encoding in template.Headers.AcceptEncoding)
                request.Headers.AcceptEncoding.Add(encoding);
            try
            {
                var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                if (!retryRequests || attempt >= 2 || response.StatusCode is not (HttpStatusCode.RequestTimeout or
                    HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
                    return response;
                var retryAfter = response.Headers.RetryAfter;
                var delay = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromMilliseconds(300 * (attempt + 1));
                if (delay > TimeSpan.FromSeconds(5))
                    return response;
                response.Dispose();
                await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, token).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (retryRequests && attempt < 2 && !token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300 * (attempt + 1)), token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken token)
    {
        if (content.Headers.ContentLength > limit)
            throw new InvalidDataException("A resposta do Nozomi ultrapassa o limite seguro de carregamento. Refine a busca.");
        await using Stream stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[Math.Min(limit + 1, 65536)];
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > limit)
                throw new InvalidDataException("A resposta do Nozomi ultrapassa o limite seguro de carregamento. Refine a busca.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    private sealed record CachedFilter(string Query, string PrimaryTerm, uint[]? PrimaryIds,
        IReadOnlyList<(uint[] Ids, bool Exclude)> Filters)
    {
        public long ByteSize => ((long)(PrimaryIds?.Length ?? 0) + Filters.Sum(filter => (long)filter.Ids.Length)) * 4L;
    }
}
