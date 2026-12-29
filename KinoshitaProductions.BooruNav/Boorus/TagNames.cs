using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace KinoshitaProductions.BooruNav.Boorus;

internal sealed record TagName(string Name, string[] Japanese, string[] Aliases);

/// <summary>Recognizes one tag under its different spellings and its other names.</summary>
internal static class TagNames
{
    // From Danbooru's public aliases and wiki: "tag|Japanese names|other English names", most used tag first.
    private static readonly Lazy<TagName[]> Entries = new(() =>
    {
        return ReadLines("tag-names.txt").Select(line =>
        {
            var parts = line.Split('|');
            return new TagName(parts[0], parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries),
                parts[2].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }).ToArray();
    });

    private static readonly Lazy<Dictionary<string, TagName>> ByKey = new(() =>
    {
        var names = new Dictionary<string, TagName>(StringComparer.Ordinal);
        foreach (var entry in Entries.Value) names.TryAdd(Key(entry.Name), entry);
        foreach (var entry in Entries.Value)
            foreach (var alias in entry.Aliases) names.TryAdd(Key(alias), entry);
        return names;
    });

    // Real tags without separators. Only these are the same under "big_ass", "big-ass" and "bigass".
    private static readonly Lazy<HashSet<string>> KnownSpellings = new(() => ReadLines("popular-tags.txt")
        .Concat(Entries.Value.SelectMany(entry => entry.Aliases.Append(entry.Name))).Select(Squash)
        .Concat(ReadLines("tag-spellings.txt")).ToHashSet(StringComparer.Ordinal));

    // Characters and works of Danbooru, with the names Pixiv artists use: "c|hatsune_miku|初音ミク".
    private static readonly Lazy<Dictionary<string, TagCategory>> Kinds = new(() =>
    {
        var kinds = new Dictionary<string, TagCategory>(StringComparer.OrdinalIgnoreCase);
        foreach (var parts in ReadLines("tag-kinds.txt").Select(line => line.Split('|')))
        {
            var kind = parts[0] == "c" ? TagCategory.Character : TagCategory.Copyright;
            foreach (var name in parts[2].Split(' ', StringSplitOptions.RemoveEmptyEntries)) kinds.TryAdd(name, kind);
            kinds.TryAdd(Squash(parts[1]), kind);
            // "gawr_gura_(series)" is also "gawr gura", but one word alone could be anything.
            if (parts[1].IndexOf("_(", StringComparison.Ordinal) is var end and > 0 && parts[1][..end].Contains('_'))
                kinds.TryAdd(Squash(parts[1][..end]), kind);
        }
        return kinds;
    });

    /// <summary>Characters and works by their English name, with a Japanese one.</summary>
    public static IReadOnlyList<TagSuggestion> Characters => Named.Value;
    private static readonly Lazy<TagSuggestion[]> Named = new(() => ReadLines("tag-kinds.txt").Select(line => line.Split('|'))
        .Where(parts => parts[2].Length > 0)
        .Select(parts => new TagSuggestion(parts[1], null) { Spellings = parts[2].Split(' ')[0] }).ToArray());

    private static string[] ReadLines(string resource)
    {
        using var stream = typeof(TagNames).Assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Tells characters and works apart on sites that do not classify tags. Unknown when it is neither.</summary>
    public static TagCategory KindOf(string tag, string? translation)
    {
        foreach (var name in new[] { tag, translation })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var key = Squash(string.Join('_', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
            if ((key.Length >= 5 || !key.All(char.IsAscii)) && Kinds.Value.TryGetValue(key, out var kind)) return kind;
        }
        return TagCategory.Unknown;
    }

    /// <summary>True for a tag, character or work, under any of its names.</summary>
    public static bool IsKnown(string tag) => KnownSpellings.Value.Contains(Squash(tag)) || KindOf(tag, null) != TagCategory.Unknown;

    public static IReadOnlyList<TagName> All => Entries.Value;
    public static TagName? Find(string tag) => ByKey.Value.GetValueOrDefault(Key(tag));

    /// <summary>
    /// Equal for "big_ass", "big-ass", "bigass" and "BigAss". Any other text only ignores upper case, because the
    /// separator can be part of a name: the artists "d-art" and "dart" are different people.
    /// </summary>
    public static string Key(string tag)
    {
        var name = tag.ToLowerInvariant();
        return name.AsSpan().IndexOfAny('_', '-') >= 0 && name.Split('_', '-').All(part => part.Length >= 3) &&
            Squash(name) is var joined && KnownSpellings.Value.Contains(joined) ? joined : name;
    }

    private static string Squash(string tag) =>
        tag.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
}
