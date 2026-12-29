using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    internal TimeSpan PixivRequestTimeout { get; init; } = TimeSpan.FromSeconds(12);

    private async Task<NozomiPage> SearchPixivAsync(BooruSite site, string query, int page, int pageSize,
        uint? postId, ContentRatingFilter selection, CancellationToken token)
    {
        if (site.BaseUri != BooruSite.Pixiv.BaseUri)
            throw new ArgumentException("Configure o Pixiv com seu endereço oficial.", nameof(site));
        var session = site.PixivSessionToken;
        selection &= ContentRatings.Available(site);
        if (selection == ContentRatingFilter.None)
            return new NozomiPage([], page + 1, false, 0);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        token = deadline.Token;
        var popular = PopularOrder.Take(ref query);
        postId ??= PixivQueryId(query);
        if (postId is { } id)
        {
            var post = page == 0 ? await ReadPixivAlbumAsync(id, session, selection, token).ConfigureAwait(false) : null;
            return new NozomiPage(post is null ? [] : [post], page + 1, false, post is null ? 0 : 1);
        }

        if (PixivQueryUser(query) is { } user)
            return await ReadPixivUserAsync(user, page, session, selection, token).ConfigureAwait(false);
        return await SearchPixivWorksAsync(query, popular, page, session, selection, token).ConfigureAwait(false);
    }

    private async Task<NozomiPage> SearchPixivTagsAsync(string query, bool popular, int page, string? session,
        ContentRatingFilter selection, CancellationToken token)
    {
        // Pixiv chooses its own page size. Never truncate its page and skip the remaining works.
        var text = await PixivWordAsync(query, session, token).ConfigureAwait(false);
        if (popular && !text.Contains("users入り", StringComparison.OrdinalIgnoreCase))
        {
            // Only paid accounts can order by popularity, but popular works carry tags such as "原神1000users入り".
            // Part of the tag is enough: this finds from 1,000 to 100,000, and small subjects only have marks below that.
            var mark = _pixivSmallSubjects.ContainsKey(text) ? " users入り" : " 000users入り";
            var result = await ReadPixivSearchAsync(text + mark, page, session, selection, token).ConfigureAwait(false);
            if (result.TotalCount is not 0 || !_pixivSmallSubjects.TryAdd(text, true))
                return result;
            text += " users入り";
        }
        return await ReadPixivSearchAsync(text, page, session, selection, token).ConfigureAwait(false);
    }

    private readonly ConcurrentDictionary<string, bool> _pixivSmallSubjects = new(StringComparer.Ordinal);

    private async Task<NozomiPage> ReadPixivSearchAsync(string text, int page, string? session,
        ContentRatingFilter selection, CancellationToken token)
    {
        var word = Uri.EscapeDataString(text);
        var mode = selection switch { ContentRatingFilter.Safe => "safe", ContentRatingFilter.Explicit => "r18", _ => "all" };
        var endpoint = FormattableString.Invariant($"ajax/search/artworks/{word}?word={word}&order=date_d&mode={mode}&p={page + 1}&s_mode=s_tag&type=all&lang=en");
        using var document = await ReadPixivJsonAsync(endpoint, session, false, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("O Pixiv devolveu uma lista vazia.");
        var container = PixivBody(document.RootElement).GetProperty("illustManga");
        var items = container.GetProperty("data");
        var posts = ReadPixivCovers(items, selection, null, token);
        var total = PixivNumber(container, "total");
        // Past the last page Pixiv repeats it forever. Guests get 10 pages.
        var last = PixivNumber(container, "lastPage");
        var more = items.GetArrayLength() > 0 && (last <= 0 || page + 1 < last) && (total < 0 || (long)(page + 1) * items.GetArrayLength() < total);
        return new NozomiPage(posts, page + 1, more, total >= 0 ? total : null);
    }

    private const int PixivUserPageSize = 48;
    private const int MaximumCachedPixivUsers = 8;
    private readonly object _pixivUserWorksSync = new();
    private readonly List<(uint User, string? Session, uint[] Works)> _pixivUserWorks = [];

    private async Task<NozomiPage> ReadPixivUserAsync(uint user, int page, string? session, ContentRatingFilter selection,
        CancellationToken token)
    {
        // The profile lists every work at once, so only the first page needs to read it.
        uint[]? works = null;
        if (page > 0)
        {
            lock (_pixivUserWorksSync)
            {
                var found = _pixivUserWorks.FindIndex(entry => entry.User == user && entry.Session == session);
                if (found >= 0)
                {
                    var entry = _pixivUserWorks[found];
                    works = entry.Works;
                    if (found != _pixivUserWorks.Count - 1)
                    {
                        _pixivUserWorks.RemoveAt(found);
                        _pixivUserWorks.Add(entry);
                    }
                }
            }
        }
        if (works is null)
        {
            using var profile = await ReadPixivJsonAsync(FormattableString.Invariant($"ajax/user/{user}/profile/all?lang=en"),
                session, true, token).ConfigureAwait(false);
            if (profile is null)
                return new NozomiPage([], page + 1, false, 0);
            var body = PixivBody(profile.RootElement);
            var list = new List<uint>();
            // Pixiv sends an empty array instead of an object when there are no works of a kind.
            foreach (var kind in new[] { "illusts", "manga" })
                if (body.TryGetProperty(kind, out var ids) && ids.ValueKind == JsonValueKind.Object)
                    list.AddRange(ids.EnumerateObject().Select(item => uint.TryParse(item.Name, NumberStyles.None,
                        CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0));
            works = list.OrderDescending().ToArray();
            lock (_pixivUserWorksSync)
            {
                _pixivUserWorks.RemoveAll(entry => entry.User == user && entry.Session == session);
                if (_pixivUserWorks.Count >= MaximumCachedPixivUsers)
                    _pixivUserWorks.RemoveAt(0);
                _pixivUserWorks.Add((user, session, works));
            }
        }
        var pageIds = works.Skip((int)Math.Min((long)page * PixivUserPageSize, works.Length)).Take(PixivUserPageSize).ToArray();
        if (pageIds.Length == 0)
            return new NozomiPage([], page + 1, false, works.Length);
        var query = string.Concat(pageIds.Select(id => FormattableString.Invariant($"ids%5B%5D={id}&")));
        using var document = await ReadPixivJsonAsync(FormattableString.Invariant(
            $"ajax/user/{user}/profile/illusts?{query}work_category=illustManga&is_first_page=0&lang=en"), session, false, token)
            .ConfigureAwait(false) ?? throw new InvalidDataException("O Pixiv devolveu uma lista vazia.");
        var details = PixivBody(document.RootElement).GetProperty("works");
        var posts = details.ValueKind == JsonValueKind.Object
            ? ReadPixivCovers(details.EnumerateObject().Select(item => item.Value), selection, null, token)
                .OrderByDescending(post => post.Id).ToList() : [];
        return new NozomiPage(posts, page + 1, (long)(page + 1) * PixivUserPageSize < works.Length, works.Length);
    }

    private static uint? PixivQueryUser(string query)
    {
        var text = query.Trim();
        if (text.StartsWith("user:", StringComparison.OrdinalIgnoreCase))
            text = text[5..];
        else if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host is "pixiv.net" or "www.pixiv.net")
        {
            var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var index = Array.IndexOf(path, "users");
            text = index >= 0 && index + 1 < path.Length ? path[index + 1] : "";
        }
        else
            return null;
        return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    }

    private async Task<NozomiPage> ReadPixivRankingsAsync(int page, string? session, ContentRatingFilter selection,
        CancellationToken token)
    {
        var requests = new List<Task<NozomiPage>>(3);
        if ((selection & ContentRatingFilter.Safe) != 0)
            requests.Add(ReadPixivRankAsync("daily", ContentRatingFilter.Safe));
        if ((selection & ContentRatingFilter.Explicit) != 0)
        {
            requests.Add(ReadPixivRankAsync("daily_r18", ContentRatingFilter.Explicit));
            if (page == 0)
                requests.Add(ReadPixivRankAsync("r18g", ContentRatingFilter.Explicit));
        }
        var results = await Task.WhenAll(requests).ConfigureAwait(false);
        if (results.Length == 1)
            return results[0];

        var posts = results.SelectMany(result => result.Posts.Select((post, index) => (post, index)))
            .OrderBy(item => item.index).Select(item => item.post).DistinctBy(post => post.Id).ToArray();
        return new NozomiPage(posts, page + 1, results.Any(result => result.HasMore), null);

        async Task<NozomiPage> ReadPixivRankAsync(string mode, ContentRatingFilter category)
        {
            var endpoint = FormattableString.Invariant($"ranking.php?mode={mode}&content=illust&p={page + 1}&format=json");
            using var document = await ReadPixivJsonAsync(endpoint, session, true, token,
                allowUnavailableRanking: category == ContentRatingFilter.Explicit).ConfigureAwait(false);
            if (document is null)
                return new NozomiPage([], page + 1, false, 0);

            var container = document.RootElement;
            var posts = ReadPixivCovers(container.GetProperty("contents"), category, mode, token);
            var total = PixivNumber(container, "rank_total");
            return new NozomiPage(posts, page + 1, mode != "r18g" && PixivNumber(container, "next") > page + 1,
                total >= 0 ? total : null);
        }
    }

    private static List<NozomiPost> ReadPixivCovers(JsonElement items, ContentRatingFilter selection,
        string? rankingMode, CancellationToken token)
    {
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 200)
            throw new InvalidDataException("O Pixiv devolveu uma lista de obras inválida.");
        return ReadPixivCovers(items.EnumerateArray(), selection, rankingMode, token);
    }

    private static List<NozomiPost> ReadPixivCovers(IEnumerable<JsonElement> items, ContentRatingFilter selection,
        string? rankingMode, CancellationToken token)
    {
        var posts = new List<NozomiPost>();
        var seen = new HashSet<uint>();
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var rating = rankingMode switch
            {
                null => PixivRating(item),
                "daily" => item.TryGetProperty("illust_content_type", out var content) && PixivNumber(content, "sexual") == 0
                    ? ContentRating.Safe : ContentRating.Unknown,
                _ => ContentRating.Explicit
            };
            if ((selection & ContentRatings.ToFilter(rating)) == 0 ||
                !uint.TryParse(JsonString(item, rankingMode is null ? "id" : "illust_id"), out var itemId) ||
                itemId == 0 || !seen.Add(itemId))
                continue;
            // One broken cover must not take down the whole page.
            Uri url;
            try { url = PixivMediaUri(JsonString(item, "url")); }
            catch (InvalidDataException) { continue; }
            var preview = PixivCoverPreviewUri(url);
            var cover = new NozomiMedia(url, preview, url, false, Math.Max(0, PixivNumber(item, "width")),
                Math.Max(0, PixivNumber(item, "height")), rankingMode is null && PixivNumber(item, "illustType") == 2 || PixivNumber(item, "illust_type") == 2
                    ? "ugoira" : PixivExtension(url)) { HasOriginal = false };
            // The album brings them again with translations. Blocks and the tag list need them before that.
            var tags = item.TryGetProperty("tags", out var names) && names.ValueKind == JsonValueKind.Array
                ? names.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!)
                    .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray() : [];
            posts.Add(new NozomiPost(itemId, [cover], tags)
            {
                SiteId = BooruSite.Pixiv.Id, SourcePage = PixivSource(itemId), Rating = rating,
                Title = JsonString(item, "title"), Artist = JsonString(item, "userName") ?? JsonString(item, "user_name"),
                ArtistId = PixivAccount(JsonString(item, "userId") ?? JsonString(item, "user_id")),
                TagCategories = tags.ToDictionary(name => name, _ => TagCategory.General, StringComparer.Ordinal), NeedsAlbumDetails = true
            });
        }
        return posts;
    }

    private static uint? PixivAccount(string? value) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    private static ContentRating PixivRating(JsonElement item) => PixivNumber(item, "xRestrict") switch
    {
        0 => ContentRating.Safe,
        1 or 2 => ContentRating.Explicit,
        _ => ContentRating.Unknown
    };

    private async Task<NozomiPost?> ReadPixivAlbumAsync(uint id, string? session, ContentRatingFilter selection,
        CancellationToken token)
    {
        using var metadata = await ReadPixivJsonAsync(FormattableString.Invariant($"ajax/illust/{id}?lang=en"),
            session, true, token).ConfigureAwait(false);
        if (metadata is null) return null;
        var body = PixivBody(metadata.RootElement);
        var rating = PixivRating(body);
        if ((selection & ContentRatings.ToFilter(rating)) == 0) return null;
        if (!uint.TryParse(JsonString(body, "id"), out var returnedId) || returnedId != id)
            throw new InvalidDataException("O Pixiv devolveu outra obra.");
        var count = PixivNumber(body, "pageCount");
        if (count is < 1 or > 10000)
            throw new InvalidDataException("O Pixiv devolveu uma quantidade de páginas inválida.");
        var pages = new List<NozomiMedia>(count);
        if (count == 1 && PixivNumber(body, "illustType") == 2)
            pages.Add(await ReadPixivUgoiraAsync(id, ParsePixivPage(body), session, token).ConfigureAwait(false));
        else if (count == 1)
            pages.Add(ParsePixivPage(body));
        else
        {
            using var document = await ReadPixivJsonAsync(FormattableString.Invariant($"ajax/illust/{id}/pages?lang=en"),
                session, false, token).ConfigureAwait(false) ?? throw new InvalidDataException("O álbum não está disponível.");
            var items = PixivBody(document.RootElement);
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != count)
                throw new InvalidDataException("O Pixiv devolveu um álbum incompleto.");
            foreach (var item in items.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                pages.Add(ParsePixivPage(item));
            }
        }
        var tags = new Dictionary<string, TagCategory>(StringComparer.Ordinal);
        var translations = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.TryGetProperty("tags", out var tagContainer) && tagContainer.TryGetProperty("tags", out var tagItems) &&
            tagItems.ValueKind == JsonValueKind.Array)
            foreach (var tag in tagItems.EnumerateArray())
                if (JsonString(tag, "tag") is { Length: > 0 } name && tags.TryAdd(name, TagCategory.General) &&
                    tag.TryGetProperty("translation", out var translation) && translation.ValueKind == JsonValueKind.Object &&
                    JsonString(translation, "en") is { Length: > 0 } english && !english.Equals(name, StringComparison.OrdinalIgnoreCase))
                    translations[name] = english;
        return new NozomiPost(id, pages, tags.Keys.ToArray())
        {
            SiteId = BooruSite.Pixiv.Id, SourcePage = PixivSource(id), Rating = rating,
            Title = JsonString(body, "title"), Artist = JsonString(body, "userName"), TagCategories = tags,
            ArtistId = PixivAccount(JsonString(body, "userId")),
            TagTranslations = translations.Count > 0 ? translations : null
        };
    }

    // Animations are published as a ZIP of frames, and the still address only shows the first one.
    private async Task<NozomiMedia> ReadPixivUgoiraAsync(uint id, NozomiMedia still, string? session, CancellationToken token)
    {
        using var document = await ReadPixivJsonAsync(FormattableString.Invariant($"ajax/illust/{id}/ugoira_meta?lang=en"),
            session, false, token).ConfigureAwait(false) ?? throw new InvalidDataException("A animação não está disponível.");
        var meta = PixivBody(document.RootElement);
        var delays = meta.GetProperty("frames").EnumerateArray().Select(frame => PixivNumber(frame, "delay")).ToArray();
        if (delays.Length is 0 or > 5000)
            throw new InvalidDataException("O Pixiv devolveu uma animação inválida.");
        var original = PixivMediaUri(JsonString(meta, "originalSrc"));
        return still with
        {
            PreviewUrl = Ugoira.Address(PixivMediaUri(JsonString(meta, "src") ?? original.AbsoluteUri), delays),
            MediaUrl = Ugoira.Address(original, delays), Extension = "webp"
        };
    }

    private static NozomiMedia ParsePixivPage(JsonElement item)
    {
        var urls = item.GetProperty("urls");
        // Pixiv hides the addresses of sensitive works from guests and expired sessions.
        if (JsonString(urls, "original") is not { Length: > 0 } address)
            throw new BooruAuthenticationException();
        var original = PixivMediaUri(address);
        // Same 1200 px picture as "regular", re-encoded by Pixiv at about a fifth of the bytes.
        var preview = PixivMediaUri((JsonString(urls, "regular") ?? original.AbsoluteUri)
            .Replace("i.pximg.net/img-master/", "i.pximg.net/c/1200x1200_90_webp/img-master/", StringComparison.Ordinal));
        var thumbnail = PixivMediaUri(JsonString(urls, "small") ?? preview.AbsoluteUri);
        return new NozomiMedia(thumbnail, preview, original, false,
            Math.Max(0, PixivNumber(item, "width")), Math.Max(0, PixivNumber(item, "height")),
            PixivExtension(original)) { HasOriginal = true };
    }

    internal async Task<bool> CheckPixivSessionAsync(string session, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = CreatePixivRequest("ajax/user/extra?lang=en", session);
        using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            IsPixivLoginRedirect(response))
            return false;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            return false;
        using var document = JsonDocument.Parse(await ReadPayloadAsync(response.Content, timeout.Token).ConfigureAwait(false));
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.False &&
            document.RootElement.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object;
    }

    private async Task<JsonDocument?> ReadPixivJsonAsync(string endpoint, string? session, bool allowMissing, CancellationToken token,
        bool allowUnavailableRanking = false)
    {
        using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        attemptTimeout.CancelAfter(PixivRequestTimeout);
        try
        {
            using var request = CreatePixivRequest(endpoint, session);
            using var response = await SendAsync(request, attemptTimeout.Token).ConfigureAwait(false);
            if (allowMissing && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
            if (allowUnavailableRanking && (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden ||
                IsPixivLoginRedirect(response) || response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"))
                return null;
            if (response.StatusCode == HttpStatusCode.Unauthorized || IsPixivLoginRedirect(response))
                throw new BooruAuthenticationException();
            var retryAfter = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                if (response.Content.Headers.ContentType?.MediaType == "application/json")
                {
                    var body = Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, attemptTimeout.Token).ConfigureAwait(false));
                    if (IsPixivLoginMessage(body))
                        throw new BooruAuthenticationException();
                }
                // Momentary Pixiv/CDN blocks unrelated to login recover on retry.
                throw new DownloadHttpException("O Pixiv restringiu esta consulta. Abra a página no site para verificar o acesso.",
                    response.StatusCode, retryAfter, isTransient: true);
            }
            if (!response.IsSuccessStatusCode)
                throw new DownloadHttpException("O Pixiv não conseguiu responder à consulta.", response.StatusCode, retryAfter);
            if (response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new DownloadHttpException("O Pixiv pediu uma verificação de acesso. Abra o site e tente novamente.",
                    response.StatusCode, retryAfter, isTransient: true);
            var bytes = await ReadPayloadAsync(response.Content, attemptTimeout.Token).ConfigureAwait(false);
            return JsonDocument.Parse(bytes);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && attemptTimeout.IsCancellationRequested)
        {
            throw new TimeoutException("O Pixiv demorou demais para responder.", error);
        }
    }

    private static HttpRequestMessage CreatePixivRequest(string endpoint, string? session)
    {
        var address = new Uri(BooruSite.Pixiv.BaseUri, endpoint);
        if (!PixivSession.IsNavigationAllowed(address) || address.IdnHost != BooruSite.Pixiv.BaseUri.IdnHost)
            throw new InvalidOperationException("Endereço de consulta inválido para o Pixiv.");
        if (session is not null && !PixivSession.IsValid(session))
            throw new BooruAuthenticationException();
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = BooruSite.Pixiv.BaseUri;
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        if (session is not null)
            request.Headers.Add("Cookie", PixivSession.CookieName + "=" + session);
        return request;
    }

    private static bool IsPixivLoginRedirect(HttpResponseMessage response) =>
        (int)response.StatusCode is >= 300 and < 400 &&
        response.Headers.Location is { IsAbsoluteUri: true } location &&
        PixivSession.IsNavigationAllowed(location) && location.IdnHost == "accounts.pixiv.net";

    private static bool IsPixivLoginMessage(string text) =>
        text.Contains("login", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("log in", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("unauthoriz", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("authenticat", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("ログイン", StringComparison.Ordinal);

    private static JsonElement PixivBody(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("body", out var body) || body.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (JsonString(root, "message") is { Length: > 0 } message && IsPixivLoginMessage(message))
                throw new BooruAuthenticationException();
            throw new InvalidDataException("O Pixiv não disponibilizou esta obra ou consulta para acesso público.");
        }
        return body;
    }

    private static Uri PixivCoverPreviewUri(Uri url)
    {
        if (!url.IdnHost.Equals("i.pximg.net", StringComparison.OrdinalIgnoreCase) ||
            url.Query.Length > 0 || url.Fragment.Length > 0)
            return url;
        var match = PixivCoverPath().Match(url.AbsolutePath);
        if (!match.Success)
            return url;
        var stem = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return new Uri($"https://i.pximg.net/c/1200x1200_90_webp/img-master/img/{stem}_master1200.jpg");
    }

    [GeneratedRegex(@"^/c/[^/]+/(?:img-master/img/((?:\d+/)+\d+(?:_p\d+)?)_(?:square|master)1200|custom-thumb/img/((?:\d+/)+\d+(?:_p\d+)?)_custom1200)\.jpg$", RegexOptions.CultureInvariant)]
    private static partial Regex PixivCoverPath();

    private static int PixivNumber(JsonElement item, string name) =>
        int.TryParse(JsonString(item, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : -1;

    private static Uri PixivMediaUri(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !(uri.IdnHost == "pximg.net" || uri.IdnHost.EndsWith(".pximg.net", StringComparison.OrdinalIgnoreCase)) ||
            !uri.IsDefaultPort || uri.UserInfo.Length > 0)
            throw new InvalidDataException("O Pixiv devolveu um endereço de imagem inválido.");
        return uri;
    }

    private static string PixivExtension(Uri url) => Path.GetExtension(url.AbsolutePath).TrimStart('.');
    private static Uri PixivSource(uint id) => new(BooruSite.Pixiv.BaseUri, FormattableString.Invariant($"artworks/{id}"));

    private static uint? PixivQueryId(string query)
    {
        var text = query.Trim();
        if (uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) return id;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host is not ("pixiv.net" or "www.pixiv.net") || uri.UserInfo.Length > 0 || !uri.IsDefaultPort) return null;
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.IndexOf(path, "artworks");
        return index >= 0 && index + 2 == path.Length && uint.TryParse(path[index + 1],
            NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 ? id : null;
    }
}
