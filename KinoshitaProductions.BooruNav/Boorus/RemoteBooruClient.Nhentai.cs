using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    private async Task<NozomiPage> SearchNhentaiAsync(BooruSite site, string query, int page, int pageSize,
        uint? albumId, CancellationToken token)
    {
        if (site.BaseUri != BooruSite.Nhentai.BaseUri)
            throw new ArgumentException("Configure o nhentai.net com seu endereço oficial.", nameof(site));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        token = deadline.Token;
        var popular = PopularOrder.Take(ref query);
        albumId ??= ParseNhentaiAlbumQuery(query);
        if (albumId is { } id)
        {
            var post = page == 0 ? await ReadNhentaiGalleryAsync(site, id, token).ConfigureAwait(false) : null;
            return new NozomiPage(post is null ? [] : [post], page + 1, false, post is null ? 0 : 1);
        }

        // Only the search has an order, and it does not accept an empty text.
        if (popular && string.IsNullOrWhiteSpace(query))
            query = "pages:>0";
        string endpoint = string.IsNullOrWhiteSpace(query)
            ? FormattableString.Invariant($"api/v2/galleries?page={page + 1}&per_page={pageSize}")
            : FormattableString.Invariant($"api/v2/search?query={Uri.EscapeDataString(FormatNhentaiQuery(query.Trim()))}{(popular ? "&sort=popular" : "")}&page={page + 1}");
        using var document = await ReadNhentaiJsonAsync(site, endpoint, allowMissing: false, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("O nhentai.net devolveu uma lista vazia.");
        var root = document.RootElement;
        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array ||
            result.GetArrayLength() > 200 || !int.TryParse(JsonString(root, "num_pages"), out int numPages) || numPages < 0)
            throw new InvalidDataException("O nhentai.net devolveu uma lista de álbuns inválida.");

        var posts = new List<NozomiPost>(result.GetArrayLength());
        var seen = new HashSet<uint>();
        foreach (var entry in result.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (entry.TryGetProperty("blacklisted", out var hidden) && hidden.ValueKind == JsonValueKind.True)
                continue;
            uint galleryId = NhentaiGalleryId(entry);
            string mediaId = NhentaiMediaId(entry);
            var thumbnail = NhentaiMediaUri(JsonString(entry, "thumbnail"), mediaId, thumbnail: true);
            var cover = new NozomiMedia(thumbnail, thumbnail, thumbnail, false,
                NhentaiDimension(entry, "thumbnail_width"), NhentaiDimension(entry, "thumbnail_height"),
                NhentaiExtension(thumbnail)) { HasOriginal = null };
            if (seen.Add(galleryId))
                posts.Add(new NozomiPost(galleryId, [cover], [])
                {
                    SiteId = BooruSite.Nhentai.Id,
                    SourcePage = NhentaiSourcePage(galleryId),
                    NeedsAlbumDetails = true
                });
        }
        int? total = int.TryParse(JsonString(root, "total"), NumberStyles.None, CultureInfo.InvariantCulture,
            out int count) && count >= 0 ? count : null;
        return new NozomiPage(posts, page + 1, result.GetArrayLength() > 0 && page + 1 < numPages, total);
    }

    private async Task<NozomiPost?> ReadNhentaiGalleryAsync(BooruSite site, uint id, CancellationToken token)
    {
        using var document = await ReadNhentaiJsonAsync(site,
            FormattableString.Invariant($"api/v2/galleries/{id}"), allowMissing: true, token).ConfigureAwait(false);
        if (document is null)
            return null;
        var root = document.RootElement;
        if (NhentaiGalleryId(root) != id ||
            !root.TryGetProperty("pages", out var pageItems) || pageItems.ValueKind != JsonValueKind.Array ||
            pageItems.GetArrayLength() is < 1 or > 10000)
            throw new InvalidDataException("O nhentai.net devolveu páginas de álbum inválidas.");

        string mediaId = NhentaiMediaId(root);
        var cover = root.TryGetProperty("cover", out var coverInfo)
            ? NhentaiMediaUri(JsonString(coverInfo, "path"), mediaId, thumbnail: true) : null;
        var numberedPages = pageItems.EnumerateArray().Select(item => (
            Number: NhentaiDimension(item, "number"), Item: item)).OrderBy(item => item.Number).ToArray();
        var pages = new List<NozomiMedia>(numberedPages.Length);
        for (int index = 0; index < numberedPages.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var (number, item) = numberedPages[index];
            if (number != index + 1)
                throw new InvalidDataException("O nhentai.net devolveu uma sequência incompleta de páginas.");
            var image = NhentaiMediaUri(JsonString(item, "path"), mediaId, thumbnail: false);
            var thumbnail = index == 0 && cover is not null ? cover :
                NhentaiMediaUri(JsonString(item, "thumbnail"), mediaId, thumbnail: true);
            pages.Add(new NozomiMedia(thumbnail, image, image, false,
                NhentaiDimension(item, "width"), NhentaiDimension(item, "height"), NhentaiExtension(image))
                { HasOriginal = true });
        }
        var tags = NhentaiTags(root);
        return new NozomiPost(id, pages, tags.Keys.ToArray())
        {
            SiteId = BooruSite.Nhentai.Id,
            SourcePage = NhentaiSourcePage(id),
            Title = root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.Object
                ? JsonString(title, "pretty") ?? JsonString(title, "english") : null,
            TagCategories = tags
        };
    }

    private async Task<JsonDocument?> ReadNhentaiJsonAsync(BooruSite site, string endpoint, bool allowMissing,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BooruSite.Nhentai.BaseUri, endpoint));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = BooruSite.Nhentai.BaseUri;
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        if (!string.IsNullOrWhiteSpace(site.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Key", site.ApiKey.Trim());
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (allowMissing && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;
        if (response.Headers.Contains("cf-mitigated"))
            throw new InvalidDataException("O nhentai.net solicitou uma verificação de acesso. Tente novamente mais tarde.");
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden &&
            !string.IsNullOrWhiteSpace(site.ApiKey))
            throw new BooruAuthenticationException();
        if (!response.IsSuccessStatusCode)
        {
            var retryAfter = response.Headers.RetryAfter;
            throw new DownloadHttpException("O nhentai.net não pôde responder à consulta. Tente novamente mais tarde.",
                response.StatusCode, retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow);
        }
        if (response.Content.Headers.ContentType?.MediaType is not ("application/json" or "application/problem+json"))
            throw new InvalidDataException("O nhentai.net devolveu uma página de verificação em vez dos dados da API.");
        byte[] payload = await ReadPayloadAsync(response.Content, token).ConfigureAwait(false);
        return JsonDocument.Parse(payload);
    }

    private static uint? ParseNhentaiAlbumQuery(string query)
    {
        string value = query.Trim();
        if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
            return id;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.Host is not ("nhentai.net" or "www.nhentai.net") || !string.IsNullOrEmpty(uri.UserInfo))
            return null;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length is 2 or 3 && parts[0] == "g" &&
            uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 ? id : null;
    }

    private static uint NhentaiGalleryId(JsonElement item) =>
        uint.TryParse(JsonString(item, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) && id > 0
            ? id : throw new InvalidDataException("O nhentai.net devolveu um identificador de álbum inválido.");

    private static string NhentaiMediaId(JsonElement item)
    {
        string? id = JsonString(item, "media_id");
        return id is { Length: > 0 and <= 20 } && id.All(char.IsAsciiDigit)
            ? id : throw new InvalidDataException("O nhentai.net devolveu um identificador de mídia inválido.");
    }

    private static int NhentaiDimension(JsonElement item, string name) =>
        int.TryParse(JsonString(item, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value : throw new InvalidDataException("O nhentai.net devolveu dimensões de imagem inválidas.");

    private static Uri NhentaiSourcePage(uint id) =>
        new(BooruSite.Nhentai.BaseUri, FormattableString.Invariant($"g/{id}/"));

    private static Uri NhentaiMediaUri(string? path, string mediaId, bool thumbnail)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\') || path.Contains('%'))
            throw new InvalidDataException("O nhentai.net devolveu um endereço de imagem inválido.");
        var host = thumbnail ? "https://t1.nhentai.net/" : "https://i1.nhentai.net/";
        if (!Uri.TryCreate(new Uri(host), path, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) || !uri.IsDefaultPort ||
            uri.Host is not ("i1.nhentai.net" or "i2.nhentai.net" or "i3.nhentai.net" or "i4.nhentai.net" or
                "t1.nhentai.net" or "t2.nhentai.net" or "t3.nhentai.net" or "t4.nhentai.net") ||
            !uri.AbsolutePath.StartsWith("/galleries/" + mediaId + "/", StringComparison.Ordinal) ||
            uri.AbsolutePath["/galleries/".Length..].Count(character => character == '/') != 1)
            throw new InvalidDataException("O nhentai.net devolveu um endereço de mídia fora dos servidores oficiais.");
        _ = NhentaiExtension(uri);
        return uri;
    }

    private static string NhentaiExtension(Uri uri)
    {
        string extension = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        return extension is "jpg" or "jpeg" or "png" or "gif" or "webp" or "avif" ? extension :
            throw new InvalidDataException("O nhentai.net devolveu um formato de imagem desconhecido.");
    }

    internal static bool IsNhentaiTagType(string? type) =>
        type is "tag" or "artist" or "group" or "parody" or "character" or "language" or "category";

    /// <summary>The list of albums has no tag names, so the site itself must leave out the blocked ones.</summary>
    internal static string ExcludeNhentaiTags(string query, IEnumerable<string> blocked)
    {
        // A number or an address opens one album. That is an explicit choice.
        if (ParseNhentaiAlbumQuery(query) is not null)
            return query;
        var excluded = blocked.Where(tag => tag.IndexOf(':') is > 0 and var separator && separator + 1 < tag.Length &&
            IsNhentaiTagType(tag[..separator]) && !tag.Contains('"')).Take(40).Select(tag => "-" + tag);
        return string.Join(' ', excluded.Prepend(query)).Trim();
    }

    private static string FormatNhentaiQuery(string query) =>
        Regex.Replace(query, @"(?:[^""\s]+|""[^""]*"")+", static match =>
        {
            var term = match.Value;
            int separator = term.IndexOf(':');
            if (separator < 0 || term.Contains('"') || !IsNhentaiTagType(term[..separator].TrimStart('-')))
                return term;
            var name = term[(separator + 1)..];
            return name.Contains('_') ? term[..(separator + 1)] + "\"" + name.Replace('_', ' ') + "\"" : term;
        });

    private static Dictionary<string, TagCategory> NhentaiTags(JsonElement gallery)
    {
        var tags = new Dictionary<string, TagCategory>(StringComparer.Ordinal);
        if (!gallery.TryGetProperty("tags", out var entries) || entries.ValueKind != JsonValueKind.Array)
            return tags;
        foreach (var entry in entries.EnumerateArray())
        {
            string? type = JsonString(entry, "type")?.ToLowerInvariant();
            string? name = JsonString(entry, "name")?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(name) || !IsNhentaiTagType(type))
                continue;
            string term = type + ":" + string.Join('_', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var category = type switch
            {
                "artist" or "group" => TagCategory.Artist,
                "parody" => TagCategory.Copyright,
                "character" => TagCategory.Character,
                "language" or "category" => TagCategory.Metadata,
                _ => TagCategory.General
            };
            tags.TryAdd(term, category);
        }
        return tags;
    }
}
