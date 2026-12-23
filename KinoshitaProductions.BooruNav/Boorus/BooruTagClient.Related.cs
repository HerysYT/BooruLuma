using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed record RelatedTag(string Name, TagCategory Category, string? Translation = null);

public sealed partial class BooruTagClient
{
    /// <summary>Tags that often come with this one, the most specific first.</summary>
    public async Task<IReadOnlyList<RelatedTag>> RelatedAsync(BooruSite site, string tag, CancellationToken token = default)
    {
        // The albums use names that no list relates, and an artist is not a subject.
        if (site.Engine is BooruEngine.Hitomi or BooruEngine.Nhentai || tag.StartsWith(RemoteBooruClient.PixivArtistPrefix, StringComparison.OrdinalIgnoreCase))
            return [];
        var word = Uri.EscapeDataString(tag);
        var pixiv = site.Engine == BooruEngine.Pixiv;
        // The other sites use Danbooru's names, and it is the one that publishes which tags go together.
        using var request = pixiv
            ? Prepare(new Uri(BooruSite.Pixiv.BaseUri, $"ajax/search/artworks/{word}?word={word}&order=date_d&mode=all&p=1&s_mode=s_tag&type=all&lang=en"), BooruSite.Pixiv.BaseUri)
            : Prepare(new Uri(BooruSite.Danbooru.BaseUri, $"related_tag.json?query={word}&limit=60"), BooruSite.Danbooru.BaseUri);
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Não foi possível ler as tags relacionadas.", null, response.StatusCode);
        using var document = JsonDocument.Parse(await ReadAsync(response.Content, 2 * 1024 * 1024, token).ConfigureAwait(false));
        var found = pixiv ? ReadPixivRelated(document.RootElement) : ReadDanbooruRelated(document.RootElement);
        return found.Where(related => related.Name.Length > 0 && !related.Name.Any(char.IsWhiteSpace) && related.Name[0] is not ('+' or '-') &&
            !related.Name.Equals(tag, StringComparison.OrdinalIgnoreCase)).DistinctBy(related => related.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<RelatedTag> ReadDanbooruRelated(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("related_tags", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];
        // "Frequency" would only bring "1girl" and "solo" for every tag.
        return items.EnumerateArray().OrderByDescending(item => item.TryGetProperty("cosine_similarity", out var value) &&
                value.TryGetDouble(out var similarity) ? similarity : 0)
            .Select(item => item.GetProperty("tag")).Select(tag => new RelatedTag(tag.GetProperty("name").GetString() ?? "",
                tag.GetProperty("category").GetInt32() switch
                {
                    0 => TagCategory.General, 1 => TagCategory.Artist, 3 => TagCategory.Copyright,
                    4 => TagCategory.Character, 5 => TagCategory.Metadata, _ => TagCategory.Unknown
                })).Where(tag => tag.Category is not (TagCategory.Metadata or TagCategory.Artist)).ToArray();
    }

    private static IEnumerable<RelatedTag> ReadPixivRelated(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("relatedTags", out var names) || names.ValueKind != JsonValueKind.Array)
            return [];
        // An empty object comes as an empty array.
        var translations = body.TryGetProperty("tagTranslation", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        return names.EnumerateArray().Select(name => name.GetString() ?? "")
            // "原神1000users入り" is a mark of popularity, not a subject.
            .Where(name => !name.Contains("users入り", StringComparison.OrdinalIgnoreCase))
            .Select(name => (Name: name, English: translations.ValueKind == JsonValueKind.Object && translations.TryGetProperty(name, out var item) &&
                item.ValueKind == JsonValueKind.Object && item.TryGetProperty("en", out var english) ? english.GetString() : null))
            .Select(item => new RelatedTag(item.Name, TagNames.KindOf(item.Name, item.English), item.English)).ToArray();
    }
}
