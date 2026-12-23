using System;
using System.Linq;

namespace KinoshitaProductions.BooruNav.Boorus;

/// <summary>Writes "most popular first" the way each site asks for it.</summary>
internal static class PopularOrder
{
    /// <summary>For the sites without an order inside the search, whose clients read this term themselves.</summary>
    public const string Term = "order:popular";

    /// <summary>An order that the user typed wins.</summary>
    public static string Apply(BooruSite site, string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(term =>
            term.StartsWith("sort:", StringComparison.OrdinalIgnoreCase) || term.StartsWith("order:", StringComparison.OrdinalIgnoreCase))
            ? query : (query + " " + site.Engine switch
            {
                BooruEngine.Dapi => "sort:score",
                BooruEngine.Danbooru or BooruEngine.Moebooru or BooruEngine.E621 => "order:score",
                _ => Term
            }).TrimStart();

    /// <summary>Removes the term from the search and says whether it was there.</summary>
    public static bool Take(ref string query)
    {
        var terms = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var others = terms.Where(term => !term.Equals(Term, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (others.Length == terms.Length)
            return false;
        query = string.Join(' ', others);
        return true;
    }
}
