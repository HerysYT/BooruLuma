using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace KinoshitaProductions.BooruNav.Boorus;

/// <summary>Ranks tags by how closely they match what was typed, then by how many posts use them.</summary>
internal static class TagMatcher
{
    // Most used Danbooru tags, most used first. They only hint at what to ask the active site for,
    // so a tag that the site does not have is never shown.
    private static readonly Lazy<TagSuggestion[]> Popular = new(() =>
    {
        using var stream = typeof(TagMatcher).Assembly.GetManifestResourceStream("popular-tags.txt")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select((name, index) => new TagSuggestion(name, 10_000_000 / (index + 1))).ToArray();
    });
    // The same tags under their other names, so "big_ass" leads to "huge_ass".
    private static readonly Lazy<TagSuggestion[]> PopularNames = new(() =>
    {
        var counts = Popular.Value.ToDictionary(tag => tag.Name, tag => tag.Count, StringComparer.Ordinal);
        return Popular.Value.Concat(TagNames.All.SelectMany(entry => entry.Aliases.Select(alias =>
            new TagSuggestion(entry.Name, counts.GetValueOrDefault(entry.Name)) { Alias = alias }))).ToArray();
    });

    public static IReadOnlyList<TagSuggestion> FindPopular(string term, int maximum, bool allowFuzzy) =>
        Rank(PopularNames.Value, term, maximum, allowFuzzy);

    /// <summary>Misspelled matches are used only when nothing contains the typed text.</summary>
    public static IReadOnlyList<TagSuggestion> Rank(IEnumerable<TagSuggestion> tags, string term, int maximum, bool allowFuzzy)
    {
        var candidates = tags as IReadOnlyCollection<TagSuggestion> ?? tags.ToArray();
        var termKey = TagNames.Key(term);
        var ranked = Order(candidates, tag => DirectScore(tag, term, termKey), maximum);
        return ranked.Count > 0 || !allowFuzzy ? ranked : Order(candidates, tag => FuzzyScore(tag, term), maximum);
    }

    // Spellings of one tag ("big_ass", "big-ass", "bigass") become a single row with the sum of their posts.
    private static IReadOnlyList<TagSuggestion> Order(IEnumerable<TagSuggestion> tags, Func<TagSuggestion, double> score, int maximum) =>
        tags.Select(tag => (Tag: tag, Score: score(tag))).Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score + 0.08 * Math.Log10((item.Tag.Count ?? 0) + 1))
            .Take(maximum * 8).Select(item => item.Tag).GroupBy(tag => TagNames.Key(tag.Name), StringComparer.Ordinal)
            .Take(maximum).Select(MergeSpellings).ToArray();

    private static TagSuggestion MergeSpellings(IEnumerable<TagSuggestion> group)
    {
        var spellings = group.DistinctBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(tag => tag.Count).ToArray();
        // A handful of misspelled posts is not worth a heavier search on the site.
        var others = spellings.Skip(1).Where(tag => tag.Count is null || tag.Count > spellings[0].Count / 5000)
            .Select(tag => tag.Name).ToArray();
        return others.Length == 0 ? spellings[0] : spellings[0] with
        {
            Count = spellings[0].Count is null ? null : spellings.Where(tag => tag.Count is not null).Sum(tag => tag.Count),
            Spellings = string.Join(' ', others)
        };
    }

    private static double DirectScore(TagSuggestion tag, string term, string termKey) => Keys(tag, term).Max(key =>
    {
        var score = DirectScore(key, term);
        if (score < 1.9 && TagNames.Key(key) == termKey) score = 1.9;
        return score > 0 ? score + Closeness(tag, key, term) : 0;
    });

    // Without a post count (Pixiv), the tags with about as many letters as the typed text come first.
    private static double Closeness(TagSuggestion tag, string key, string term)
    {
        if (tag.Count is not null || !term.Contains(':') && tag.Name.StartsWith(RemoteBooruClient.PixivArtistPrefix, StringComparison.Ordinal))
            return 0;
        // "mika_(blue_archive)" is as short as "mika", but "lumine_(genshin_impact)" is not close to "genshin".
        var end = term.Contains('(') || !key.StartsWith(term[..Math.Min(2, term.Length)], StringComparison.Ordinal) ? -1
            : key.IndexOf("_(", StringComparison.Ordinal);
        double length = end > 0 ? end : key.Length;
        // In steps, so that one letter more or less keeps the site's order.
        return 0.1 * Math.Round(4 * Math.Min(term.Length, length) / Math.Max(term.Length, length));
    }

    private static double DirectScore(string key, string term)
    {
        var index = key.IndexOf(term, StringComparison.Ordinal);
        if (index == 0)
            return key.Length == term.Length ? 2 : 0.9;
        if (index > 0 && !char.IsLetterOrDigit(key[index - 1]))
            return 0.8;
        var words = Words(term);
        if (words.Length > 1 && words.All(word => Words(key).Any(part => part.StartsWith(word, StringComparison.Ordinal))))
            return Words(key)[0].StartsWith(words[0], StringComparison.Ordinal) ? 0.75 : 0.7;
        return index > 0 && term.Length >= 3 ? 0.65 : 0;
    }

    private static double FuzzyScore(TagSuggestion tag, string term)
    {
        var allowed = AllowedEdits(term.Count(char.IsLetterOrDigit));
        if (allowed == 0)
            return 0;
        return Keys(tag, term).Max(key => Edits(key) is var edits && edits <= allowed ? 0.6 - 0.1 * edits + Closeness(tag, key, term) : 0);

        int Edits(string key)
        {
            var best = Distance(term, key);
            for (var index = key.IndexOf('_'); index >= 0 && index + 1 < key.Length; index = key.IndexOf('_', index + 1))
                best = Math.Min(best, Distance(term, key[(index + 1)..]));
            var words = Words(term);
            return words.Length < 2 ? best
                : Math.Min(best, words.Sum(word => Words(key).Select(part => WordDistance(word, part)).DefaultIfEmpty(word.Length).Min()));
        }
    }

    // One or two letters are close to almost any word: "r_mika" is not "furude_rika".
    private static int WordDistance(string word, string part) => word.Length > 2 ? Distance(word, part) : word == part ? 0 : 9;

    private static int AllowedEdits(int length) => length switch { < 3 => 0, < 6 => 1, < 10 => 2, _ => 3 };

    private static string[] Words(string text) => text.Split(['_', '(', ')'], StringSplitOptions.RemoveEmptyEntries);

    private static IEnumerable<string> Keys(TagSuggestion tag, string term)
    {
        var name = tag.Name.ToLowerInvariant();
        yield return name;
        if (!term.Contains(':') && name.IndexOf(':') is var separator and > 0)
            yield return name[(separator + 1)..];
        if (tag.Alias is { } alias)
            yield return alias.ToLowerInvariant().Replace(' ', '_');
    }

    // Edits (including swapped neighbours) to turn the text into the candidate, or into its closest beginning.
    private static int Distance(string text, string candidate)
    {
        if (candidate.Length > text.Length + 3)
            candidate = candidate[..(text.Length + 3)];
        var beforePrevious = new int[candidate.Length + 1];
        var previous = Enumerable.Range(0, candidate.Length + 1).ToArray();
        var current = new int[candidate.Length + 1];
        for (var row = 1; row <= text.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= candidate.Length; column++)
            {
                var cost = text[row - 1] == candidate[column - 1] ? 0 : 1;
                current[column] = Math.Min(Math.Min(current[column - 1], previous[column]) + 1, previous[column - 1] + cost);
                if (row > 1 && column > 1 && text[row - 1] == candidate[column - 2] && text[row - 2] == candidate[column - 1])
                    current[column] = Math.Min(current[column], beforePrevious[column - 2] + 1);
            }
            (beforePrevious, previous, current) = (previous, current, beforePrevious);
        }
        return previous.Min();
    }
}
