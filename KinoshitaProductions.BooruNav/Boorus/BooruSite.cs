using System;
using System.Collections.Generic;
using System.Linq;

namespace KinoshitaProductions.BooruNav.Boorus;

public enum BooruEngine { Nozomi, Dapi, Danbooru, Hitomi, Nhentai, E621, Moebooru, Pixiv = 8 }

public sealed record BooruSite(string Name, Uri BaseUri, BooruEngine Engine, string? UserId = null, string? ApiKey = null)
{
    public string Id => BaseUri.AbsoluteUri;
    public ContentRating Rating { get; init; } = ContentRating.All;
    public ContentRatingFilter? VisibleRatings { get; init; }
    internal string? PixivSessionToken { get; init; }
    public override string ToString() => Name;

    public static BooruSite Safebooru { get; } = new("Safebooru", new Uri("https://safebooru.org/"), BooruEngine.Dapi);
    public static BooruSite Gelbooru { get; } = new("Gelbooru", new Uri("https://gelbooru.com/"), BooruEngine.Dapi);
    public static BooruSite Nozomi { get; } = new("Nozomi.la", new Uri("https://nozomi.la/"), BooruEngine.Nozomi);
    public static BooruSite Hitomi { get; } = new("Hitomi.la", new Uri("https://hitomi.la/"), BooruEngine.Hitomi);
    public static BooruSite Pixiv { get; } = new("Pixiv", new Uri("https://www.pixiv.net/"), BooruEngine.Pixiv);
    public static BooruSite Nhentai { get; } = new("nhentai.net", new Uri("https://nhentai.net/"), BooruEngine.Nhentai);
    public static BooruSite Danbooru { get; } = new("Danbooru", new Uri("https://danbooru.donmai.us/"), BooruEngine.Danbooru);
    public static BooruSite E621 { get; } = new("e621.net", new Uri("https://e621.net/"), BooruEngine.E621)
        { VisibleRatings = ContentRatingFilter.Safe };
    public static BooruSite E926 { get; } = new("e926.net", new Uri("https://e926.net/"), BooruEngine.E621);
    public static BooruSite Rule34 { get; } = new("Rule34.xxx", new Uri("https://rule34.xxx/"), BooruEngine.Dapi);
    internal static Uri Rule34Api { get; } = new("https://api.rule34.xxx/");
    public static BooruSite Yandere { get; } = new("Yande.re", new Uri("https://yande.re/"), BooruEngine.Moebooru)
        { VisibleRatings = ContentRatingFilter.Safe };
    public static BooruSite Konachan { get; } = new("Konachan.com", new Uri("https://konachan.com/"), BooruEngine.Moebooru)
        { VisibleRatings = ContentRatingFilter.Safe };
    public static BooruSite KonachanSafe { get; } = new("Konachan.net", new Uri("https://konachan.net/"), BooruEngine.Moebooru);
    public static BooruSite Tbib { get; } = new("TBIB", new Uri("https://tbib.org/"), BooruEngine.Dapi)
        { VisibleRatings = ContentRatingFilter.Safe };
    public static BooruSite Xbooru { get; } = new("Xbooru", new Uri("https://xbooru.com/"), BooruEngine.Dapi)
        { VisibleRatings = ContentRatingFilter.Safe };
    public static BooruSite AiBooru { get; } = new("AIBooru", new Uri("https://aibooru.online/"), BooruEngine.Danbooru)
        { VisibleRatings = ContentRatingFilter.Safe };
    public static BooruSite Sakugabooru { get; } = new("Sakugabooru", new Uri("https://www.sakugabooru.com/"), BooruEngine.Moebooru);
    public static IReadOnlyList<BooruSite> Optional { get; } = Array.AsReadOnly(new[]
        { Danbooru, E926, KonachanSafe, Pixiv, E621, Rule34, Yandere, Konachan, Tbib, Xbooru, AiBooru, Sakugabooru, Nozomi, Hitomi, Nhentai });
    public static IReadOnlyList<BooruSite> Defaults { get; } = Array.AsReadOnly(new[] { Safebooru, Gelbooru });

    public static bool IsDefault(string id) => Defaults.Any(site => site.Id == id);

    public static BooruSite? KnownFor(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.AbsolutePath != "/" || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            return null;

        return uri.IdnHost switch
        {
            "safebooru.org" or "www.safebooru.org" => Safebooru,
            "gelbooru.com" or "www.gelbooru.com" => Gelbooru,
            "danbooru.donmai.us" => Danbooru,
            "nozomi.la" => Nozomi,
            "hitomi.la" or "www.hitomi.la" => Hitomi,
            "pixiv.net" or "www.pixiv.net" => Pixiv,
            "nhentai.net" or "www.nhentai.net" => Nhentai,
            "e621.net" or "www.e621.net" => E621,
            "e926.net" or "www.e926.net" => E926,
            "rule34.xxx" or "www.rule34.xxx" or "api.rule34.xxx" => Rule34,
            "yande.re" or "www.yande.re" => Yandere,
            "konachan.com" or "www.konachan.com" => Konachan,
            "konachan.net" or "www.konachan.net" => KonachanSafe,
            "tbib.org" or "www.tbib.org" => Tbib,
            "xbooru.com" or "www.xbooru.com" => Xbooru,
            "aibooru.online" => AiBooru,
            "sakugabooru.com" or "www.sakugabooru.com" => Sakugabooru,
            _ => null
        };
    }

    public static bool TryParseBaseUri(string input, out Uri uri)
    {
        var text = input.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var candidate) || candidate.Scheme != Uri.UriSchemeHttps ||
            candidate.HostNameType is UriHostNameType.Unknown || !string.IsNullOrEmpty(candidate.UserInfo) ||
            !string.IsNullOrEmpty(candidate.Query) || !string.IsNullOrEmpty(candidate.Fragment))
        {
            uri = null!;
            return false;
        }
        uri = new Uri(candidate.AbsoluteUri.TrimEnd('/') + '/');
        if (candidate.IsDefaultPort && candidate.AbsolutePath == "/")
        {
            if (candidate.Host is "hitomi.la" or "www.hitomi.la")
                uri = Hitomi.BaseUri;
            else if (candidate.Host is "nhentai.net" or "www.nhentai.net")
                uri = Nhentai.BaseUri;
            else if (candidate.Host is "pixiv.net" or "www.pixiv.net")
                uri = Pixiv.BaseUri;
        }
        return true;
    }
}
