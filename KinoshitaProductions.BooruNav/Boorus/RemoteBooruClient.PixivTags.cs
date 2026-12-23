using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    private readonly ConcurrentDictionary<string, string> _pixivWords = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rewrites booru-style tags ("hatsune_miku twintails") with the names Pixiv artists use. Pixiv translates a
    /// search by itself only when it is a single word. Anything it cannot translate is still searched as typed.
    /// </summary>
    private async Task<string> PixivWordAsync(string query, string? session, CancellationToken token)
    {
        query = query.Trim();
        if (_pixivWords.TryGetValue(query, out var known))
            return known;
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(text => new PixivTerm(text)).ToArray();
        // Pixiv operators (OR, parentheses, quotes) mean the search was written for Pixiv.
        if (terms.Length is 0 or > 6 || terms.Length == 1 && terms[0].Words.Length == 1 && !terms[0].HasOtherName ||
            terms.Any(term => term.Words.Length == 0 || term.Text is "OR" || term.Text[0] == '(' || term.Text.Contains('"')))
            return query;

        var phrases = new List<string[]>(terms.Where(term => term.CanTranslate).Select(term => term.Words));
        if (terms.Length <= 4)
            for (var index = 0; index + 1 < terms.Length; index++)
                if (terms[index].IsPlain && terms[index + 1].IsPlain)
                    phrases.Add([terms[index].Words[0], terms[index + 1].Words[0]]);
        // Names are often stored the other way around: "kasane teto" is "teto kasane".
        phrases.AddRange(phrases.Where(words => words.Length == 2).Select(words => new[] { words[1], words[0] }).ToArray());
        var complete = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var translations = (await Task.WhenAll(phrases.Select(PixivTagKeyword).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(ReadAsync)).ConfigureAwait(false)).SelectMany(tags => tags).ToLookup(tag => tag.Key, tag => tag.Name);

        var result = new List<string>();
        for (var index = 0; index < terms.Length; index++)
        {
            var words = terms[index].Words;
            // The longest run of separate words that is one tag wins: "hatsune miku" before "hatsune".
            for (var last = Math.Min(terms.Length, index + 4) - 1; last > index; last--)
            {
                var run = terms[index..(last + 1)];
                if (!run.All(term => term.IsPlain) || !translations.Contains(PixivTagKey(run.Select(term => term.Words[0]))))
                    continue;
                words = run.Select(term => term.Words[0]).ToArray();
                index = last;
                break;
            }
            var term = terms[index];
            var names = term.CanTranslate ? translations[PixivTagKey(words)].Distinct().Take(4).ToArray() : [];
            // Pixiv translates common single words by itself, but not "milf" or "big_ass".
            if (names.Length == 0 && (words.Length > 1 || term.HasOtherName) && TagNames.Find(string.Join('_', words)) is { } famous)
                names = famous.Japanese;
            if (names.Length == 0)
            {
                // Tags match partially, so separate words also find "long_hair" and "LongHair". An exclusion must stay whole.
                result.Add(term.IsExcluded ? term.Text : term.CanTranslate ? string.Join(' ', words) : term.Text);
                continue;
            }
            // A name with parentheses cannot be part of a group.
            var group = names[0].IndexOfAny(['(', ')']) >= 0 ? [names[0]]
                : names.Where(name => name.IndexOfAny(['(', ')']) < 0)
                    .Append(string.Concat(words)).Append(string.Join('_', words)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            result.Add(term.IsExcluded ? string.Join(' ', group.Select(name => "-" + name))
                : group.Length == 1 ? group[0] : "(" + string.Join(" OR ", group) + ")");
        }
        var word = string.Join(' ', result);
        if (complete)
        {
            if (_pixivWords.Count > 200)
                _pixivWords.Clear();
            _pixivWords[query] = word;
        }
        return word;

        async Task<List<(string Key, string Name)>> ReadAsync(string keyword)
        {
            var found = new List<(string, string)>();
            try
            {
                using var document = await ReadPixivJsonAsync("rpc/cps.php?keyword=" + Uri.EscapeDataString(keyword) + "&lang=en",
                    session, false, deadline.Token).ConfigureAwait(false);
                if (document is not null && document.RootElement.TryGetProperty("candidates", out var tags) &&
                    tags.ValueKind == JsonValueKind.Array)
                    foreach (var tag in tags.EnumerateArray())
                        if (JsonString(tag, "tag_name") is { Length: > 0 } name && !name.Any(char.IsWhiteSpace) &&
                            JsonString(tag, "tag_translation") is { Length: > 0 } translation)
                            found.Add((PixivTagKey(translation.Split([' ', '_', '-'], StringSplitOptions.RemoveEmptyEntries)), name));
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // The translation only improves the search. The typed words still work without it.
                complete = false;
            }
            return found;
        }
    }

    /// <summary>Pixiv's tag list answers "hatsune" and "hatsune m", but usually nothing for the whole name.</summary>
    internal static string PixivTagKeyword(string[] words) => words.Length == 1 ? words[0] : words[0] + " " + words[1][0];

    // Some translations carry the same name in another script after the English one.
    private static string PixivTagKey(IEnumerable<string> words) => string.Join(' ', words
        .Select(word => string.Concat(word.Where(char.IsAscii)).ToLowerInvariant()).Where(word => word.Length > 0).Order(StringComparer.Ordinal));

    private sealed class PixivTerm
    {
        public PixivTerm(string text)
        {
            Text = text;
            IsExcluded = text[0] == '-';
            var name = IsExcluded ? text[1..] : text;
            Words = name.Any(char.IsLetterOrDigit) ? name.Split('_', StringSplitOptions.RemoveEmptyEntries) : [];
            CanTranslate = Words.Length is > 0 and <= 4 && name.All(char.IsAscii);
            IsPlain = CanTranslate && !IsExcluded && Words.Length == 1;
            HasOtherName = CanTranslate && TagNames.Find(name) is { } known && TagNames.Key(known.Name) != TagNames.Key(name);
        }

        public string Text { get; }
        public bool IsExcluded { get; }
        public string[] Words { get; }
        public bool CanTranslate { get; }
        public bool IsPlain { get; }
        public bool HasOtherName { get; }
    }
}
