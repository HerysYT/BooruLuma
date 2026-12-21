using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    private async Task<NozomiPage> SearchPixivAsync(BooruSite site, string query, int page, int pageSize,
        uint? postId, ContentRatingFilter selection, CancellationToken token)
    {
        if (site.BaseUri != BooruSite.Pixiv.BaseUri)
            throw new ArgumentException("Configure o Pixiv com seu endereço oficial.", nameof(site));
        if ((selection & ContentRatingFilter.Safe) == 0)
            return new NozomiPage([], page + 1, false, 0);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        token = deadline.Token;
        postId ??= PixivQueryId(query);
        if (postId is { } id)
        {
            var post = page == 0 ? await ReadPixivAlbumAsync(id, token).ConfigureAwait(false) : null;
            return new NozomiPage(post is null ? [] : [post], page + 1, false, post is null ? 0 : 1);
        }

        // Pixiv chooses its own page size. Never truncate its page and skip the remaining works.
        var ranking = string.IsNullOrWhiteSpace(query);
        var word = Uri.EscapeDataString(query.Trim());
        var endpoint = ranking
            ? FormattableString.Invariant($"ranking.php?mode=daily&content=illust&p={page + 1}&format=json")
            : FormattableString.Invariant($"ajax/search/artworks/{word}?word={word}&order=date_d&mode=safe&p={page + 1}&s_mode=s_tag&type=all&lang=en");
        using var document = await ReadPixivJsonAsync(endpoint, false, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("O Pixiv devolveu uma lista vazia.");
        var container = ranking ? document.RootElement : PixivBody(document.RootElement).GetProperty("illustManga");
        var items = container.GetProperty(ranking ? "contents" : "data");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 200)
            throw new InvalidDataException("O Pixiv devolveu uma lista de obras inválida.");
        var posts = new List<NozomiPost>();
        var seen = new HashSet<uint>();
        foreach (var item in items.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var safe = ranking
                ? item.TryGetProperty("illust_content_type", out var content) && PixivNumber(content, "sexual") == 0
                : PixivNumber(item, "xRestrict") == 0;
            if (!safe || !uint.TryParse(JsonString(item, ranking ? "illust_id" : "id"), out var itemId) || itemId == 0 || !seen.Add(itemId))
                continue;
            var url = PixivMediaUri(JsonString(item, "url"));
            var cover = new NozomiMedia(url, url, url, false, Math.Max(0, PixivNumber(item, "width")),
                Math.Max(0, PixivNumber(item, "height")), PixivExtension(url)) { HasOriginal = false };
            posts.Add(new NozomiPost(itemId, [cover], [])
            {
                SiteId = BooruSite.Pixiv.Id, SourcePage = PixivSource(itemId), Rating = ContentRating.Safe,
                Title = JsonString(item, "title"), NeedsAlbumDetails = true
            });
        }
        var total = PixivNumber(container, ranking ? "rank_total" : "total");
        var more = ranking ? PixivNumber(container, "next") > page + 1
            : items.GetArrayLength() > 0 && (total < 0 || (long)(page + 1) * items.GetArrayLength() < total);
        return new NozomiPage(posts, page + 1, more, total >= 0 ? total : null);
    }

    private async Task<NozomiPost?> ReadPixivAlbumAsync(uint id, CancellationToken token)
    {
        using var metadata = await ReadPixivJsonAsync(FormattableString.Invariant($"ajax/illust/{id}?lang=en"),
            true, token).ConfigureAwait(false);
        if (metadata is null) return null;
        var body = PixivBody(metadata.RootElement);
        if (PixivNumber(body, "xRestrict") != 0) return null;
        if (!uint.TryParse(JsonString(body, "id"), out var returnedId) || returnedId != id)
            throw new InvalidDataException("O Pixiv devolveu outra obra.");
        var count = PixivNumber(body, "pageCount");
        if (count is < 1 or > 10000)
            throw new InvalidDataException("O Pixiv devolveu uma quantidade de páginas inválida.");
        var pages = new List<NozomiMedia>(count);
        if (count == 1)
            pages.Add(ParsePixivPage(body));
        else
        {
            using var document = await ReadPixivJsonAsync(FormattableString.Invariant($"ajax/illust/{id}/pages?lang=en"),
                false, token).ConfigureAwait(false) ?? throw new InvalidDataException("O álbum não está disponível.");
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
        if (body.TryGetProperty("tags", out var tagContainer) && tagContainer.TryGetProperty("tags", out var tagItems) &&
            tagItems.ValueKind == JsonValueKind.Array)
            foreach (var tag in tagItems.EnumerateArray())
                if (JsonString(tag, "tag") is { Length: > 0 } name) tags.TryAdd(name, TagCategory.General);
        return new NozomiPost(id, pages, tags.Keys.ToArray())
        {
            SiteId = BooruSite.Pixiv.Id, SourcePage = PixivSource(id), Rating = ContentRating.Safe,
            Title = JsonString(body, "title"), TagCategories = tags
        };
    }

    private static NozomiMedia ParsePixivPage(JsonElement item)
    {
        var urls = item.GetProperty("urls");
        var original = PixivMediaUri(JsonString(urls, "original"));
        var preview = PixivMediaUri(JsonString(urls, "regular") ?? original.AbsoluteUri);
        var thumbnail = PixivMediaUri(JsonString(urls, "small") ?? preview.AbsoluteUri);
        return new NozomiMedia(thumbnail, preview, original, false,
            Math.Max(0, PixivNumber(item, "width")), Math.Max(0, PixivNumber(item, "height")),
            PixivExtension(original)) { HasOriginal = true };
    }

    private async Task<JsonDocument?> ReadPixivJsonAsync(string endpoint, bool allowMissing, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BooruSite.Pixiv.BaseUri, endpoint));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = BooruSite.Pixiv.BaseUri;
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (allowMissing && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidDataException("O Pixiv restringiu esta consulta. Abra a página no site para verificar o acesso.");
        if (!response.IsSuccessStatusCode)
            throw new DownloadHttpException("O Pixiv não conseguiu responder à consulta.", response.StatusCode,
                response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("O Pixiv pediu uma verificação de acesso. Abra o site e tente novamente.");
        var bytes = await ReadPayloadAsync(response.Content, token).ConfigureAwait(false);
        return JsonDocument.Parse(bytes);
    }

    private static JsonElement PixivBody(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("body", out var body) || body.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new InvalidDataException("O Pixiv não disponibilizou esta obra ou consulta para acesso público.");
        return body;
    }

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
