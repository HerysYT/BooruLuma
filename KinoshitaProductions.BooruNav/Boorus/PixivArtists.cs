using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace KinoshitaProductions.BooruNav.Boorus;

internal sealed record PixivArtist(string Name, string[] OtherNames, uint[] Accounts);

/// <summary>Reads Danbooru's public list of artists, which links each name to its Pixiv accounts.</summary>
internal static class PixivArtists
{
    private const string Fields = "&limit=20&only=name,other_names,urls%5Burl,is_active%5D";

    public static Uri NameStartsWith(string name) => new(BooruSite.Danbooru.BaseUri,
        "artists.json?search%5Bname_like%5D=" + Uri.EscapeDataString(Clean(name) + "*") + Fields);

    public static Uri AnyName(string name) => new(BooruSite.Danbooru.BaseUri,
        "artists.json?search%5Bany_name_matches%5D=" + Uri.EscapeDataString(Clean(name)) + Fields);

    /// <summary>Upper case and spaces do not matter. A hyphen does: "d-art" is not "dart".</summary>
    public static string Key(string name) =>
        string.Join('_', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    public static List<PixivArtist> Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var artists = new List<PixivArtist>();
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return artists;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("name", out var name) || name.GetString() is not { Length: > 0 } text)
                continue;
            var others = item.TryGetProperty("other_names", out var names) && names.ValueKind == JsonValueKind.Array
                ? names.EnumerateArray().Select(other => other.GetString() ?? "").ToArray() : [];
            var accounts = item.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array
                ? urls.EnumerateArray().Select(url => (Id: Account(url), Active: url.TryGetProperty("is_active", out var active) && active.ValueKind == JsonValueKind.True))
                    .Where(url => url.Id > 0).OrderByDescending(url => url.Active).Select(url => url.Id).Distinct().ToArray() : [];
            artists.Add(new PixivArtist(text, others, accounts));
        }
        return artists;
    }

    /// <summary>Pixiv names often carry a notice, as in "name@C109" or "name / commissions open".</summary>
    public static bool IsSameName(string? shown, string name) => shown is { Length: > 0 } && Key(name) is { Length: > 0 } key &&
        (Key(shown) == key || shown.IndexOfAny(['@', '＠', '/', '／', '|', '｜', '(', '（', '【']) is > 0 and var end && Key(shown[..end]) == key);

    /// <summary>Reads the accounts with this name from the data that Pixiv embeds in its page of artists.</summary>
    public static uint[] ParseUserSearch(string html, string name)
    {
        const string mark = "id=\"__NEXT_DATA__\"";
        var start = html.IndexOf(mark, StringComparison.Ordinal);
        start = start < 0 ? -1 : html.IndexOf('>', start) + 1;
        var end = start <= 0 ? -1 : html.IndexOf("</script>", start, StringComparison.Ordinal);
        if (end < 0)
            return [];
        try
        {
            using var document = JsonDocument.Parse(html.AsMemory(start, end - start));
            var page = Child(Child(document.RootElement, "props"), "pageProps");
            var found = Read(page);
            // The profiles may come inside the page as a second JSON text.
            if (found.Count == 0 && Child(page, "serverSerializedPreloadedState") is { ValueKind: JsonValueKind.String } state)
            {
                using var inner = JsonDocument.Parse(state.GetString()!);
                found = Read(inner.RootElement);
            }
            var order = Child(page, "userIds") is { ValueKind: JsonValueKind.Array } ids
                ? ids.EnumerateArray().Select(id => id.ToString()).ToList() : [];
            return found.OrderBy(id => order.IndexOf(id.ToString(CultureInfo.InvariantCulture)) is >= 0 and var place ? place : int.MaxValue)
                .Take(5).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }

        List<uint> Read(JsonElement source) => Child(Child(source, "userData"), "users") is { ValueKind: JsonValueKind.Object } users
            ? users.EnumerateObject().Where(user => IsSameName(Child(user.Value, "name").ToString(), name))
                .Select(user => uint.TryParse(user.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0).ToList() : [];

        static JsonElement Child(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    }

    private static uint Account(JsonElement url) => url.TryGetProperty("url", out var value) &&
        Uri.TryCreate(value.GetString(), UriKind.Absolute, out var address) && address.IdnHost is "www.pixiv.net" or "pixiv.net" &&
        address.AbsolutePath.StartsWith("/users/", StringComparison.Ordinal) &&
        uint.TryParse(address.AbsolutePath["/users/".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;

    // "*" searches by pattern and is too slow there.
    private static string Clean(string name) => name.Replace("*", "", StringComparison.Ordinal);
}
