using System;
using System.Collections.Generic;
using System.Linq;

namespace KinoshitaProductions.BooruNav.Boorus;

public enum ContentRating { All, Safe, Sensitive, Questionable, Explicit, Unknown }

[Flags]
public enum ContentRatingFilter { None = 0, Safe = 1, Sensitive = 2, Questionable = 4, Explicit = 8, All = 15 }

public static class ContentRatings
{
    private static readonly IReadOnlyList<ContentRating> Unclassified = Array.AsReadOnly(new[] { ContentRating.All });
    private static readonly IReadOnlyList<ContentRating> SafeOnly =
        Array.AsReadOnly(new[] { ContentRating.All, ContentRating.Safe });
    private static readonly IReadOnlyList<ContentRating> PixivRatings =
        Array.AsReadOnly(new[] { ContentRating.All, ContentRating.Safe, ContentRating.Explicit });
    private static readonly IReadOnlyList<ContentRating> ThreeRatings = Array.AsReadOnly(new[]
        { ContentRating.All, ContentRating.Safe, ContentRating.Questionable, ContentRating.Explicit });
    private static readonly IReadOnlyList<ContentRating> FourRatings = Array.AsReadOnly(new[]
        { ContentRating.All, ContentRating.Safe, ContentRating.Sensitive, ContentRating.Questionable, ContentRating.Explicit });

    public static IReadOnlyList<ContentRating> Choices(BooruSite site) => site.Engine is BooruEngine.Nozomi or BooruEngine.Hitomi or BooruEngine.Nhentai
        ? Unclassified : IsSafeOnly(site) ? SafeOnly : site.Engine == BooruEngine.Pixiv ? PixivRatings :
        UsesFourRatings(site) ? FourRatings : ThreeRatings;

    public static ContentRatingFilter Available(BooruSite site) => site.Engine is BooruEngine.Nozomi or BooruEngine.Hitomi or BooruEngine.Nhentai
        ? ContentRatingFilter.None : IsSafeOnly(site) ? ContentRatingFilter.Safe :
        site.Engine == BooruEngine.Pixiv ? ContentRatingFilter.Safe | ContentRatingFilter.Explicit :
        UsesFourRatings(site) ? ContentRatingFilter.All
        : ContentRatingFilter.Safe | ContentRatingFilter.Questionable | ContentRatingFilter.Explicit;

    public static ContentRatingFilter ToFilter(ContentRating rating) => rating switch
    {
        ContentRating.All => ContentRatingFilter.All,
        ContentRating.Safe => ContentRatingFilter.Safe,
        ContentRating.Sensitive => ContentRatingFilter.Sensitive,
        ContentRating.Questionable => ContentRatingFilter.Questionable,
        ContentRating.Explicit => ContentRatingFilter.Explicit,
        _ => ContentRatingFilter.None
    };

    public static ContentRatingFilter GetSelection(BooruSite site)
    {
        if (site.Engine is BooruEngine.Nozomi or BooruEngine.Hitomi or BooruEngine.Nhentai)
            return ContentRatingFilter.All;
        var available = Available(site);
        if (site.VisibleRatings is { } selection)
            return selection & available;

        var legacy = ToFilter(site.Rating) & available;
        return legacy == ContentRatingFilter.None ? available : legacy;
    }

    public static ContentRating Parse(BooruSite site, string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "g" or "general" => ContentRating.Safe,
        "s" or "safe" => UsesFourRatings(site) ? ContentRating.Sensitive : ContentRating.Safe,
        "sensitive" => ContentRating.Sensitive,
        "q" or "questionable" => ContentRating.Questionable,
        "e" or "explicit" => ContentRating.Explicit,
        _ => ContentRating.Unknown
    };

    public static string Apply(BooruSite site, string? query, ContentRating rating)
    {
        if (!Choices(site).Contains(rating))
            throw new ArgumentOutOfRangeException(nameof(rating), "Esta classificação não é suportada pelo site.");
        if (rating == ContentRating.All)
            return query ?? "";

        // The visible selector takes precedence over text-based rating clauses.
        var terms = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(term => !IsRatingTerm(term));
        string remoteRating = rating switch
        {
            ContentRating.Safe => UsesFourRatings(site) ? "general" : "safe",
            ContentRating.Sensitive => IsSafebooru(site) ? "safe" : "sensitive",
            ContentRating.Questionable => "questionable",
            ContentRating.Explicit => "explicit",
            _ => throw new ArgumentOutOfRangeException(nameof(rating))
        };
        return string.Join(" ", terms.Append("rating:" + remoteRating));
    }

    public static string Apply(BooruSite site, string? query, ContentRatingFilter selection)
    {
        selection &= Available(site);
        if (selection == Available(site))
            return query ?? "";

        if (BooruSite.KnownFor(site.BaseUri) == BooruSite.Gelbooru && query is not null &&
            query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(IsRatingTerm))
            return query;

        var ratings = Choices(site).Where(rating => rating != ContentRating.All &&
            (selection & ToFilter(rating)) != ContentRatingFilter.None).ToArray();
        if (ratings.Length == 1)
            return Apply(site, query, ratings[0]);

        var terms = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(term => !IsRatingTerm(term));
        if (site.Engine == BooruEngine.Danbooru && ratings.Length > 0)
        {
            var codes = ratings.Select(rating => rating switch
            {
                ContentRating.Safe => "g",
                ContentRating.Sensitive => "s",
                ContentRating.Questionable => "q",
                ContentRating.Explicit => "e",
                _ => throw new ArgumentOutOfRangeException(nameof(selection))
            });
            terms = terms.Append("rating:" + string.Join(",", codes));
        }
        // DAPI dialects differ in OR/negation support. Fetch a broad page and
        // enforce the chosen categories against each post's returned metadata.
        return string.Join(" ", terms);
    }

    private static bool IsRatingTerm(string term)
    {
        var normalized = term.TrimStart('-', '~').ToLowerInvariant();
        return normalized.StartsWith("rating:", StringComparison.Ordinal) || normalized is
            "is:general" or "is:safe" or "is:sensitive" or "is:questionable" or "is:explicit" or "is:sfw" or "is:nsfw";
    }

    private static bool IsSafeOnly(BooruSite site) =>
        site.Engine == BooruEngine.Pixiv ? !PixivSession.IsValid(site.PixivSessionToken) :
        BooruSite.KnownFor(site.BaseUri) is { } known && (known == BooruSite.E926 || known == BooruSite.KonachanSafe);

    private static bool UsesFourRatings(BooruSite site) => site.Engine == BooruEngine.Danbooru ||
        IsSafebooru(site) || site.BaseUri.Host is "gelbooru.com" or "www.gelbooru.com";

    private static bool IsSafebooru(BooruSite site) => site.BaseUri.Host is "safebooru.org" or "www.safebooru.org";
}
