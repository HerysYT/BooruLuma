using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public enum TagRuleMode { Negative, Positive, Disabled }
public sealed record TagRule([property: JsonRequired] string Tag, [property: JsonRequired] TagRuleMode Mode);

/// <summary>Immutable local filters. Site rules override matching global rules for the post's source.</summary>
public sealed class TagBlockState
{
    public const int MaximumInputLength = 32768;
    public const int MaximumTagCount = 1000;
    public const int MaximumTagLength = 256;
    public static TagBlockState Empty { get; } = new([], new Dictionary<string, TagRule[]>());
    private readonly Dictionary<string, TagRule> _global;
    private readonly Dictionary<string, Dictionary<string, TagRule>> _sites;
    private readonly RuleFilter _globalFilter;
    private readonly Dictionary<string, RuleFilter> _siteFilters;

    public TagBlockState(IEnumerable<string> global, IReadOnlyDictionary<string, string[]> sites)
        : this(Parse(string.Join(' ', global)).Select(tag => new TagRule(tag, TagRuleMode.Negative)),
            sites.ToDictionary(pair => pair.Key,
                pair => Parse(string.Join(' ', pair.Value)).Select(tag => new TagRule(tag, TagRuleMode.Negative)).ToArray(),
                StringComparer.Ordinal)) { }

    public TagBlockState(IEnumerable<TagRule> global, IReadOnlyDictionary<string, TagRule[]> sites)
    {
        _global = Normalize(global);
        _sites = new(StringComparer.Ordinal);
        _siteFilters = new(StringComparer.Ordinal);
        _globalFilter = new(_global.Values);
        foreach (var (siteId, rules) in sites)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(siteId);
            var local = Normalize(rules);
            _sites.Add(siteId, local);
            var combined = new Dictionary<string, TagRule>(_global, StringComparer.OrdinalIgnoreCase);
            foreach (var rule in local.Values) combined[rule.Tag] = rule;
            _siteFilters.Add(siteId, new(combined.Values));
        }
    }

    // Kept for existing negative-only lists and version 1 files.
    public static string[] Parse(string? text)
    {
        text ??= "";
        if (text.Length > MaximumInputLength)
            throw new ArgumentException("The tag list is too long.", nameof(text));
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var tag = value.StartsWith('-') ? value[1..] : value;
            if (tag.Length == 0 || tag.Length > MaximumTagLength || tag.StartsWith('-'))
                throw new ArgumentException("Use tags with at most one leading minus.", nameof(text));
            tags.Add(tag.ToLowerInvariant());
            if (tags.Count > MaximumTagCount)
                throw new ArgumentException("Too many blocked tags.", nameof(text));
        }
        return tags.Order(StringComparer.Ordinal).ToArray();
    }

    public static TagRule[] ParseRules(string? text)
    {
        text ??= "";
        if (text.Length > MaximumInputLength)
            throw new ArgumentException("The tag list is too long.", nameof(text));
        var rules = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(value =>
        {
            var mode = value.StartsWith('+') ? TagRuleMode.Positive : TagRuleMode.Negative;
            var tag = value[0] is '+' or '-' ? value[1..] : value;
            if (tag.StartsWith('+')) throw new ArgumentException("Use at most one leading sign.", nameof(text));
            return new TagRule(tag, mode);
        });
        return Normalize(rules).Values.OrderBy(rule => rule.Tag, StringComparer.Ordinal).ToArray();
    }

    private static Dictionary<string, TagRule> Normalize(IEnumerable<TagRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var result = new Dictionary<string, TagRule>(StringComparer.OrdinalIgnoreCase);
        var inputLength = 0;
        foreach (var rule in rules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Tag) || rule.Tag.Length > MaximumTagLength ||
                rule.Tag.Any(char.IsWhiteSpace) || rule.Tag.StartsWith('-') || !Enum.IsDefined(rule.Mode))
                throw new ArgumentException("Invalid tag rule.", nameof(rules));
            var tag = rule.Tag.ToLowerInvariant();
            if (!result.ContainsKey(tag)) inputLength += tag.Length + (result.Count == 0 ? 0 : 1);
            result[tag] = rule with { Tag = tag };
            if (result.Count > MaximumTagCount || inputLength > MaximumInputLength)
                throw new ArgumentException("The tag list is too long.", nameof(rules));
        }
        return result;
    }

    public IReadOnlyList<TagRule> GetRules(string? siteId = null)
    {
        IEnumerable<TagRule> rules = siteId is null ? _global.Values
            : _sites.TryGetValue(siteId, out var local) ? local.Values : [];
        return rules.OrderBy(rule => rule.Tag, StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<string> GetTags(string? siteId = null) => GetRules(siteId)
        .Where(rule => rule.Mode == TagRuleMode.Negative).Select(rule => rule.Tag).ToArray();

    public int CountFor(string siteId) => (_siteFilters.GetValueOrDefault(siteId) ?? _globalFilter).Count;
    internal TagRule? GetEffectiveRule(string siteId, string tag) => (_siteFilters.GetValueOrDefault(siteId) ?? _globalFilter).Find(tag);
    internal IEnumerable<string> GetEffectiveNegativeTags(string siteId) =>
        (_siteFilters.GetValueOrDefault(siteId) ?? _globalFilter).NegativeTags;
    public bool IsBlocked(NozomiPost post) => (_siteFilters.GetValueOrDefault(post.SiteId) ?? _globalFilter).IsBlocked(post);

    internal Dictionary<string, TagRule[]> ExportRuleSites() => _sites.ToDictionary(pair => pair.Key,
        pair => pair.Value.Values.OrderBy(rule => rule.Tag, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    internal TagBlockState With(string global, string siteId, string siteTags) => With(
        Parse(global).Select(tag => new TagRule(tag, TagRuleMode.Negative)).ToArray(), siteId,
        Parse(siteTags).Select(tag => new TagRule(tag, TagRuleMode.Negative)).ToArray());

    internal TagBlockState With(IReadOnlyList<TagRule> global, string siteId, IReadOnlyList<TagRule> siteRules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siteId);
        var sites = ExportRuleSites();
        var rules = Normalize(siteRules).Values.ToArray();
        if (rules.Length == 0) sites.Remove(siteId);
        else sites[siteId] = rules;
        return new(global, sites);
    }

    private sealed class RuleFilter
    {
        private static readonly HashSet<string> Namespaces = new(["artist", "group", "series", "character", "parody", "female", "male", "tag"],
            StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TagRule> _exact = new(StringComparer.OrdinalIgnoreCase);
        // Active rules by spelling: blocking "big_ass" also blocks "big-ass" and "bigass".
        private readonly Dictionary<string, TagRule> _spellings = new(StringComparer.Ordinal);
        private readonly HashSet<string> _positive = new(StringComparer.Ordinal);
        public int Count { get; }
        public IEnumerable<string> NegativeTags => _exact.Values.Where(rule => rule.Mode == TagRuleMode.Negative).Select(rule => rule.Tag);

        public RuleFilter(IEnumerable<TagRule> rules)
        {
            foreach (var rule in rules)
            {
                _exact[rule.Tag] = rule;
                if (rule.Mode == TagRuleMode.Disabled) continue;
                Count++;
                var key = TagNames.Key(rule.Tag);
                if (rule.Mode == TagRuleMode.Positive) _positive.Add(key);
                if (rule.Mode == TagRuleMode.Negative || !_spellings.ContainsKey(key)) _spellings[key] = rule;
            }
        }

        /// <summary>The rule written for this exact tag, or else one for another spelling or for the name without "artist:".</summary>
        public TagRule? Find(string tag)
        {
            if (_exact.TryGetValue(tag, out var rule)) return rule;
            var key = TagNames.Key(tag);
            if (_spellings.TryGetValue(key, out rule)) return rule;
            var separator = tag.IndexOf(':');
            return separator > 0 && Namespaces.Contains(tag[..separator]) &&
                _spellings.TryGetValue(TagNames.Key(tag[(separator + 1)..]), out rule) ? rule : null;
        }

        public bool IsBlocked(NozomiPost post)
        {
            if (Count == 0) return false;
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tag in post.ArtistTag is { } artist ? post.Tags.Append(artist) : post.Tags)
            {
                if (Find(tag) is not { } rule) continue;
                if (rule.Mode == TagRuleMode.Negative) return true;
                found.Add(TagNames.Key(rule.Tag));
            }
            return !_positive.IsSubsetOf(found);
        }
    }
}
