using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;

namespace KinoshitaProductions.BooruNav.ViewModels;

public enum PostTagFilterMode { Neutral, Include, Block }

public partial class MainViewModel
{
    public PostTagFilterMode GetPostTagFilter(string siteId, string tag)
    {
        var terms = (Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Any(term => term[0] == '-' && TagOf(term[1..]).Equals(tag, StringComparison.OrdinalIgnoreCase)))
            return PostTagFilterMode.Block;
        var rule = _tagBlockState.GetEffectiveRule(siteId, tag);
        if (rule?.Mode == TagRuleMode.Negative)
            return PostTagFilterMode.Block;
        return terms.Any(term => TagOf(term.TrimStart('+')).Equals(tag, StringComparison.OrdinalIgnoreCase)) ? PostTagFilterMode.Include : PostTagFilterMode.Neutral;
    }

    public async Task<string> ApplyPostTagFiltersAsync(string siteId, IReadOnlyDictionary<string, PostTagFilterMode> changes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siteId);
        ArgumentNullException.ThrowIfNull(changes);
        var query = Query ?? "";
        var requested = new Dictionary<string, PostTagFilterMode>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, mode) in changes)
        {
            if (string.IsNullOrWhiteSpace(tag) || tag.StartsWith('+') || tag.StartsWith('-') ||
                tag.Any(char.IsWhiteSpace) || !Enum.IsDefined(mode))
                throw new ArgumentException("Invalid post tag filter.", nameof(changes));
            requested[tag.ToLowerInvariant()] = mode;
        }
        // Reuse the blacklist's size limits before any file operation.
        _ = TagBlockState.Empty.With([], siteId,
            requested.Keys.Select(tag => new TagRule(tag, TagRuleMode.Negative)).ToArray());
        if (requested.Count == 0)
            return query;

        await _tagBlocksGate.WaitAsync();
        IsSavingTagBlocks = true;
        try
        {
            var state = _tagBlockStore is null
                ? UpdatePostTagRules(_tagBlockState, siteId, requested)
                : await _tagBlockStore.UpdateAsync(current => UpdatePostTagRules(current, siteId, requested));
            _tagBlockState = state;
            _tagBlocksInitialized = true;
            ApplyTagBlocks();
        }
        finally
        {
            IsSavingTagBlocks = false;
            _tagBlocksGate.Release();
        }

        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(term => !requested.ContainsKey(TagOf(term[0] is '+' or '-' ? term[1..] : term)));
        // The account goes along with the name, because two artists can have the same one.
        return string.Join(' ', terms.Concat(requested.Where(pair => pair.Value == PostTagFilterMode.Include)
            .Select(pair => SelectedPost is { ArtistId: { } account } post && post.ArtistTag == pair.Key
                ? FormattableString.Invariant($"{pair.Key}#{account}") : pair.Key)));
    }

    private static string TagOf(string term) => RemoteBooruClient.ArtistTerm(term).Tag;

    private static TagBlockState UpdatePostTagRules(TagBlockState state, string siteId,
        IReadOnlyDictionary<string, PostTagFilterMode> changes)
    {
        var local = state.GetRules(siteId).ToDictionary(rule => rule.Tag, StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var (tag, mode) in changes)
        {
            if (mode == PostTagFilterMode.Block)
            {
                if (local.GetValueOrDefault(tag)?.Mode != TagRuleMode.Negative)
                {
                    local[tag] = new TagRule(tag, TagRuleMode.Negative);
                    changed = true;
                }
                continue;
            }
            if (IsBlocked(tag) is false)
                continue;
            local.Remove(tag);
            // Still blocked by a global rule or by another spelling: keep only this tag free.
            if (IsBlocked(tag))
                local[tag] = new TagRule(tag, TagRuleMode.Disabled);
            changed = true;
        }
        return changed ? state.With(state.GetRules(), siteId, local.Values.ToArray()) : state;

        bool IsBlocked(string tag) => state.With(state.GetRules(), siteId, local.Values.ToArray())
            .GetEffectiveRule(siteId, tag)?.Mode == TagRuleMode.Negative;
    }
}
