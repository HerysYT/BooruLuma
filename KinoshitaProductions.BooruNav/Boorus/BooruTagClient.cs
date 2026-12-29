using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed record TagSuggestion(string Name, long? Count)
{
    /// <summary>Another name for the tag, such as its translation or the misspelling the site corrected.</summary>
    public string? Alias { get; init; }

    /// <summary>The same tag written in other ways on the site, separated by spaces. Their posts are part of the count.</summary>
    public string? Spellings { get; init; }

    public string? Detail => Alias is null ? Spellings : Spellings is null ? Alias : Alias + " · " + Spellings;
}

public sealed partial class BooruTagClient(HttpClient client)
{
    private const int MaximumResults = 12;
    private readonly SemaphoreSlim _requests = new(2);
    private readonly object _sync = new();
    private readonly Dictionary<(BooruSite Site, string Prefix), CacheEntry> _cache = new();
    private readonly Dictionary<char, CacheEntry> _nozomiLetters = new();
    private readonly Dictionary<char, Task<IReadOnlyList<TagSuggestion>>> _nozomiPending = new();

    /// <summary>True means complete cached coverage. False may provide provisional matches from a shorter prefix.</summary>
    public bool TryGetCached(BooruSite site, string prefix, out IReadOnlyList<TagSuggestion> suggestions)
    {
        ArgumentNullException.ThrowIfNull(site);
        prefix = Normalize(prefix);
        suggestions = Array.Empty<TagSuggestion>();
        if (!ValidPrefix(prefix))
            return true;
        CacheEntry? entry;
        bool complete;
        lock (_sync)
        {
            entry = ExactCache(site, prefix);
            complete = entry is not null;
            if (complete && site.Engine == BooruEngine.Nozomi && prefix.Length >= 3)
            {
                // The letter is known, but famous tags with another name may still be missing.
                complete = _cache.TryGetValue((site, prefix), out var named) && Fresh(named);
                suggestions = Match(entry!.ForPrefix(prefix).Concat(complete ? named!.Tags : []), prefix, allowFuzzy: complete);
                return complete;
            }
            if (!complete && site.Engine != BooruEngine.Nozomi)
                entry = _cache.Where(item => item.Key.Site == site &&
                        prefix.StartsWith(item.Key.Prefix, StringComparison.Ordinal) && Fresh(item.Value))
                    .OrderByDescending(item => item.Key.Prefix.Length).Select(item => item.Value).FirstOrDefault();
        }
        if (entry is not null)
            suggestions = Match(entry.ForPrefix(prefix), prefix, allowFuzzy: complete);
        return complete;
    }

    private static string Normalize(string prefix) => (prefix ?? "").Trim().ToLowerInvariant();
    private static bool ValidPrefix(string prefix) => prefix.Length is > 0 and <= 200 && !prefix.Any(char.IsWhiteSpace);
    private static char Letter(string prefix) => prefix[0] is >= 'a' and <= 'z' ? prefix[0] : '0';
    private static bool Fresh(CacheEntry entry) => DateTimeOffset.UtcNow - entry.Created < TimeSpan.FromMinutes(5);

    // Caller holds _sync. Keep the full Nozomi letter index so narrowing never needs another download.
    private CacheEntry? ExactCache(BooruSite site, string prefix)
    {
        var entry = site.Engine == BooruEngine.Nozomi
            ? _nozomiLetters.GetValueOrDefault(Letter(prefix)) : _cache.GetValueOrDefault((site, prefix));
        return entry is not null && Fresh(entry) ? entry : null;
    }

    public async Task<IReadOnlyList<TagSuggestion>> SuggestAsync(BooruSite site, string prefix,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(site);
        cancellationToken.ThrowIfCancellationRequested();
        prefix = Normalize(prefix);
        if (!ValidPrefix(prefix))
            return Array.Empty<TagSuggestion>();
        if (!BooruSite.TryParseBaseUri(site.Id, out _))
            throw new ArgumentException("Configure um endereÃ§o HTTPS vÃ¡lido.", nameof(site));

        if (TryGetCached(site, prefix, out var cached))
            return cached;
        if (site.Engine != BooruEngine.Nozomi)
            return Match(await LoadAsync(site, prefix, cancellationToken).ConfigureAwait(false), prefix);

        var letter = Letter(prefix);
        Task<IReadOnlyList<TagSuggestion>> pending;
        TaskCompletionSource<IReadOnlyList<TagSuggestion>>? owner = null;
        lock (_sync)
        {
            if (ExactCache(site, prefix) is { } entry)
                pending = Task.FromResult(entry.Tags);
            else if (!_nozomiPending.TryGetValue(letter, out pending!))
            {
                owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = owner.Task;
                _nozomiPending[letter] = pending;
                // The download outlives cancelled keystrokes. Observe faults even when all waiters leave.
                _ = pending.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        if (owner is not null)
            _ = CompleteNozomiAsync(letter, owner);
        var tags = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        return Match(prefix.Length < 3 ? tags
            : tags.Concat(await NozomiOtherNamesAsync(prefix, cancellationToken).ConfigureAwait(false)), prefix);
    }

    // Nozomi lists tags by first letter, so "big_ass" never shows "huge_ass". The size of a tag's index is its post count.
    private async Task<IReadOnlyList<TagSuggestion>> NozomiOtherNamesAsync(string prefix, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var found = await Task.WhenAll(TagMatcher.FindPopular(prefix, 5, allowFuzzy: false).Where(tag => tag.Alias is not null)
                .Select(async tag =>
                {
                    using var request = Prepare(new Uri("https://j.gold-usergeneratedcontent.net/nozomi/" +
                        Uri.EscapeDataString(tag.Name) + ".nozomi"), BooruSite.Nozomi.BaseUri);
                    request.Method = HttpMethod.Head;
                    // A compressed answer hides the size of the index, and the client offers compression unless it is refused.
                    request.Headers.AcceptEncoding.ParseAdd("identity, gzip;q=0, deflate;q=0, br;q=0");
                    using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
                    return tag with { Count = response.IsSuccessStatusCode ? response.Content.Headers.ContentLength / 4 : 0 };
                })).ConfigureAwait(false);
            var tags = found.Where(tag => tag.Count > 0).ToArray();
            lock (_sync) StoreCache((BooruSite.Nozomi, prefix), new CacheEntry(tags, DateTimeOffset.UtcNow));
            return tags;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or OperationCanceledException)
        {
            return [];
        }
    }

    // Caller holds _sync.
    private void StoreCache((BooruSite Site, string Prefix) key, CacheEntry entry)
    {
        if (_cache.Count >= 128 && !_cache.ContainsKey(key))
            _cache.Remove(_cache.MinBy(item => item.Value.Created).Key);
        _cache[key] = entry;
    }

    private async Task CompleteNozomiAsync(char letter, TaskCompletionSource<IReadOnlyList<TagSuggestion>> completion)
    {
        try
        {
            var tags = await LoadAsync(BooruSite.Nozomi, letter.ToString(), CancellationToken.None).ConfigureAwait(false);
            lock (_sync) _nozomiPending.Remove(letter);
            completion.TrySetResult(tags);
        }
        catch (Exception exception)
        {
            // Remove before waking waiters: an immediate retry must start a fresh request.
            lock (_sync) _nozomiPending.Remove(letter);
            completion.TrySetException(exception);
        }
    }

    private async Task<IReadOnlyList<TagSuggestion>> LoadAsync(BooruSite site, string prefix, CancellationToken cancellationToken)
    {
        var letter = Letter(prefix);
        var key = (site, prefix);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await _requests.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            IReadOnlyList<TagSuggestion> candidates;
            lock (_sync)
            {
                if (ExactCache(site, prefix) is { } cache)
                    return cache.Tags;
            }

            candidates = await FetchAsync(site, prefix, deadline.Token).ConfigureAwait(false);
            if (site.Engine != BooruEngine.Nozomi)
                candidates = await ExpandAsync(site, prefix, candidates, deadline.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var entry = new CacheEntry(candidates, DateTimeOffset.UtcNow);
            lock (_sync)
            {
                if (site.Engine == BooruEngine.Nozomi)
                {
                    if (_nozomiLetters.Count >= 4 && !_nozomiLetters.ContainsKey(letter))
                        _nozomiLetters.Remove(_nozomiLetters.MinBy(item => item.Value.Created).Key);
                    _nozomiLetters[letter] = entry;
                }
                else
                    StoreCache(key, entry);
            }
            return candidates;
        }
        finally
        {
            _requests.Release();
        }
    }

    private static IReadOnlyList<TagSuggestion> Match(IEnumerable<TagSuggestion> tags, string prefix, bool allowFuzzy = true) =>
        TagMatcher.Rank(tags, prefix, MaximumResults, allowFuzzy);

    /// <summary>
    /// Joins the words of a search that found nothing when the site has exactly that tag ("hatsune miku"). It never
    /// swaps the text for a similar tag: that is the user's choice, from <see cref="SimilarAsync"/>.
    /// </summary>
    public async Task<string?> CorrectQueryAsync(BooruSite site, string query, CancellationToken cancellationToken = default)
    {
        var spans = MultiQuery.SplitSpans(query);
        if (spans.Count > 1)
        {
            var changed = false;
            var result = new StringBuilder(query.Length);
            var position = 0;
            foreach (var (start, end) in spans)
            {
                if (start > position)
                    result.Append(query, position, start - position);
                var raw = query[start..end];
                var trimmed = raw.Trim();
                if (trimmed.Length == 0)
                    result.Append(raw);
                else if (await CorrectPartAsync(site, trimmed, cancellationToken).ConfigureAwait(false) is { } corrected)
                {
                    changed = true;
                    AppendPreservingPadding(result, raw, corrected);
                }
                else
                    result.Append(raw);
                position = end;
            }
            if (position < query.Length)
                result.Append(query, position, query.Length - position);
            return changed ? result.ToString() : null;
        }
        return await CorrectPartAsync(site, query, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> CorrectPartAsync(BooruSite site, string query, CancellationToken cancellationToken)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length is < 2 or > 6 || !terms.All(IsPlainTerm))
            return null;
        var joined = string.Join('_', terms);
        return (await SuggestAsync(site, joined, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(tag => tag.Name.Equals(joined, StringComparison.OrdinalIgnoreCase))?.Name;
    }

    /// <summary>Tags of the site that look like the ones in a search that found nothing.</summary>
    public async Task<IReadOnlyList<string>> SimilarAsync(BooruSite site, string query, CancellationToken cancellationToken = default)
    {
        var similar = new List<string>();
        var terms = MultiQuery.Parse(query).Parts
            .SelectMany(part => part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(IsPlainTerm)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3);
        foreach (var term in terms)
            similar.AddRange((await SuggestAsync(site, term, cancellationToken).ConfigureAwait(false)).Select(tag => tag.Name)
                .Where(name => !name.Equals(term, StringComparison.OrdinalIgnoreCase)).Take(3));
        return similar.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// The search to send to the site: words of a known tag typed with a space are joined, and the spellings of a
    /// tag that the site keeps apart are searched together.
    /// </summary>
    public async Task<string> ExpandQueryAsync(BooruSite site, string query, CancellationToken cancellationToken = default)
    {
        var spans = MultiQuery.SplitSpans(query);
        if (spans.Count > 1)
        {
            var result = new StringBuilder(query.Length);
            var position = 0;
            foreach (var (start, end) in spans)
            {
                if (start > position)
                    result.Append(query, position, start - position);
                var raw = query[start..end];
                var trimmed = raw.Trim();
                if (trimmed.Length == 0)
                    result.Append(raw);
                else
                    AppendPreservingPadding(result, raw, await ExpandPartAsync(site, trimmed, cancellationToken).ConfigureAwait(false));
                position = end;
            }
            if (position < query.Length)
                result.Append(query, position, query.Length - position);
            return result.ToString();
        }
        return await ExpandPartAsync(site, query, cancellationToken).ConfigureAwait(false);
    }

    private static void AppendPreservingPadding(StringBuilder result, string raw, string replacement)
    {
        var leading = raw.Length - raw.TrimStart().Length;
        var trailing = raw.Length - raw.TrimEnd().Length;
        if (leading > 0) result.Append(raw, 0, leading);
        result.Append(replacement);
        if (trailing > 0) result.Append(raw, raw.Length - trailing, trailing);
    }

    private async Task<string> ExpandPartAsync(BooruSite site, string query, CancellationToken cancellationToken)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (site.Engine is BooruEngine.Pixiv or BooruEngine.Hitomi or BooruEngine.Nhentai || terms.Count is 0 or > 6 ||
            query.IndexOfAny(['(', '{', '~', '|']) >= 0 && terms.Any(term => term[0] is '(' or '{' or '~' or '|'))
            return query;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            for (var index = 0; index + 1 < terms.Count; index++)
                for (var length = Math.Min(3, terms.Count - index); length > 1; length--)
                {
                    var words = terms.GetRange(index, length);
                    var joined = string.Join('_', words);
                    if (!words.All(IsPlainTerm) || TagNames.Find(joined) is null ||
                        await FindSameAsync(joined).ConfigureAwait(false) is not { } tag)
                        continue;
                    terms.RemoveRange(index, length);
                    terms.Insert(index, tag.Name);
                    break;
                }
            if (site.Engine == BooruEngine.Nozomi || UsesPopularTags(site) && site.Engine == BooruEngine.Dapi)
                for (var index = 0; index < terms.Count; index++)
                {
                    var excluded = terms[index].Length > 1 && terms[index][0] == '-';
                    var name = excluded ? terms[index][1..] : terms[index];
                    if (name.Length < 3 || !IsPlainTerm(name) || await FindSameAsync(name).ConfigureAwait(false) is not { Spellings: { } others } tag ||
                        TagNames.Key(tag.Name) != TagNames.Key(name))
                        continue;
                    var names = others.Split(' ').Prepend(tag.Name).Take(4).ToArray();
                    terms[index] = site.Engine == BooruEngine.Nozomi ? (excluded ? "-" : "") + string.Join('|', names)
                        : excluded ? string.Join(' ', names.Select(other => "-" + other))
                        : BooruSite.KnownFor(site.BaseUri) == BooruSite.Gelbooru ? "{" + string.Join(" ~ ", names) + "}"
                        : "( " + string.Join(" ~ ", names) + " )";
                }
            return string.Join(' ', terms);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is HttpRequestException or
            InvalidDataException or BooruAuthenticationException or OperationCanceledException)
        {
            // Without the tag list the typed search still works.
            return query;
        }

        // The site's own tag for the text, under any spelling, or the tag it uses instead.
        async Task<TagSuggestion?> FindSameAsync(string text)
        {
            var key = TagNames.Key(text);
            var tags = await SuggestAsync(site, text, deadline.Token).ConfigureAwait(false);
            return tags.FirstOrDefault(tag => TagNames.Key(tag.Name) == key) ??
                tags.FirstOrDefault(tag => tag.Alias is { } alias && TagNames.Key(alias.Replace(' ', '_')) == key);
        }
    }

    private static bool IsPlainTerm(string term) => term[0] is not ('-' or '~' or '(' or '{') && term.IndexOfAny(['*', '?', '"', ':']) < 0;

    // Site autocompletes only match the beginning of a tag. Ask again for popular tags that contain the text,
    // or for shorter text when it seems misspelled. These extra requests must never lose the first answer.
    private async Task<IReadOnlyList<TagSuggestion>> ExpandAsync(BooruSite site, string prefix,
        IReadOnlyList<TagSuggestion> found, CancellationToken token)
    {
        if (prefix.Length < 3)
            return found;
        var matched = TagMatcher.Rank(found, prefix, 1, allowFuzzy: false).Count > 0;
        var stems = new List<string>();
        var otherNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (UsesPopularTags(site) && !prefix.Contains(':') && (!matched || site.Engine == BooruEngine.Dapi))
        {
            foreach (var tag in TagMatcher.FindPopular(prefix, 4, allowFuzzy: !matched))
            {
                stems.Add(tag.Name);
                if (tag.Alias is null) continue;
                otherNames.TryAdd(tag.Name, tag.Alias);
                // The site may use the name that was typed without its separator: "bigass" is "big_ass".
                if (TagNames.Key(tag.Alias) == TagNames.Key(prefix)) stems.Add(tag.Alias);
            }
            if (TagNames.Key(prefix) is var joined && joined != prefix)
                stems.AddRange([joined, prefix.Replace('-', '_'), prefix.Replace('_', '-')]);
            stems.RemoveAll(name => found.Any(tag => tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        }
        if (!matched && stems.Count == 0)
        {
            var start = prefix.IndexOf(':') + 1;
            var word = prefix.IndexOf('_', start);
            var length = word > start + 2 ? word : start + Math.Max(3, (prefix.Length - start) * 3 / 5);
            stems.Add(prefix[..Math.Min(length, prefix.Length)]);
            stems.Add(prefix[..Math.Min(start + 3, prefix.Length)]);
        }
        var extra = await Task.WhenAll(stems.Where(stem => stem != prefix).Distinct().Select(TryFetchAsync)).ConfigureAwait(false);
        return extra.Length == 0 ? found : Merge(found.Concat(extra.SelectMany(tags => tags)
            .Select(tag => tag.Alias is null && otherNames.TryGetValue(tag.Name, out var alias) ? tag with { Alias = alias } : tag)));

        async Task<IReadOnlyList<TagSuggestion>> TryFetchAsync(string stem)
        {
            try { return await FetchAsync(site, stem, token).ConfigureAwait(false); }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException or BooruAuthenticationException or OperationCanceledException)
            { return []; }
        }
    }

    private static readonly string[] HitomiFilters =
        [.. "japanese english chinese korean portuguese spanish french german italian russian polish dutch thai vietnamese indonesian turkish czech hungarian arabic ukrainian swedish finnish tagalog greek romanian norwegian danish catalan persian bulgarian hebrew latin mongolian esperanto albanian serbian slovak estonian icelandic burmese cebuano javanese hindi"
            .Split(' ').Select(name => "language:" + name), "type:doujinshi", "type:manga", "type:artistcg", "type:gamecg", "type:imageset", "type:anime"];

    private static bool UsesPopularTags(BooruSite site) => BooruSite.KnownFor(site.BaseUri) is { Engine: BooruEngine.Dapi or BooruEngine.Moebooru } known &&
        known != BooruSite.Sakugabooru;

    private static TagSuggestion[] Merge(IEnumerable<TagSuggestion> tags) => tags
        .GroupBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
        .Select(group => group.OrderByDescending(tag => tag.Count).First())
        .OrderByDescending(tag => tag.Count).ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    private async Task<IReadOnlyList<TagSuggestion>> FetchAsync(BooruSite site, string prefix, CancellationToken token)
    {
        if (site.Engine == BooruEngine.Nhentai)
        {
            var separator = prefix.IndexOf(':');
            var types = separator > 0 ? new[] { prefix[..separator] } : ["tag", "character", "parody", "artist"];
            var term = prefix[(separator + 1)..].Replace('_', ' ');
            if (term.Length == 0 || !types.All(RemoteBooruClient.IsNhentaiTagType))
                return [];
            var results = await Task.WhenAll(types.Select(type => SendAndParseAsync(site, CreateNhentaiRequest(type, term), token)))
                .ConfigureAwait(false);
            return Merge(results.SelectMany(tags => tags));
        }
        if (site.Engine == BooruEngine.Hitomi)
        {
            // The site answers nothing for "language:" or "type:" alone.
            var filters = prefix.Length < 3 ? [] : HitomiFilters.Where(name => name.StartsWith(prefix, StringComparison.Ordinal) ||
                name[(name.IndexOf(':') + 1)..].StartsWith(prefix, StringComparison.Ordinal)).Select(name => new TagSuggestion(name, null));
            return prefix.EndsWith(':') || prefix.StartsWith("language:", StringComparison.Ordinal) || prefix.StartsWith("type:", StringComparison.Ordinal)
                ? filters.ToArray()
                : [.. filters, .. Merge(await SendAndParseAsync(site, CreateRequest(site, prefix, Letter(prefix)), token).ConfigureAwait(false))];
        }
        if (site.Engine == BooruEngine.E621)
            await RemoteBooruClient.WaitE621TurnAsync(token).ConfigureAwait(false);
        if (site.Engine == BooruEngine.Pixiv)
        {
            const string ArtistPrefix = RemoteBooruClient.PixivArtistPrefix;
            var artists = FindPixivArtistsAsync(prefix.StartsWith(ArtistPrefix, StringComparison.Ordinal) ? prefix[ArtistPrefix.Length..] : prefix, token);
            if (prefix.Contains(':'))
                return await artists.ConfigureAwait(false);
            var tags = Merge(await SendAndParseAsync(site, CreateRequest(site, prefix, Letter(prefix)), token).ConfigureAwait(false));
            // Pixiv returns tag visits, not post counts. Keep the ranking without showing visits as posts.
            return WithFamousTags(prefix, tags.Select(tag => tag with { Count = null }).ToArray())
                .Concat(await artists.ConfigureAwait(false)).ToArray();
        }
        return Merge(await SendAndParseAsync(site, CreateRequest(site, prefix, Letter(prefix)), token).ConfigureAwait(false));
    }

    // Pixiv only searches artists for signed-in browsers. Danbooru's public artist list has their Pixiv accounts.
    private async Task<IReadOnlyList<TagSuggestion>> FindPixivArtistsAsync(string name, CancellationToken token)
    {
        if (name.Length < 3)
            return [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var request = Prepare(PixivArtists.NameStartsWith(name), BooruSite.Danbooru.BaseUri);
            using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return [];
            return PixivArtists.Parse(Encoding.UTF8.GetBytes(await ReadAsync(response.Content, 512 * 1024, deadline.Token).ConfigureAwait(false)))
                .Where(artist => artist.Accounts.Length > 0).Take(4)
                .Select(artist => new TagSuggestion(RemoteBooruClient.PixivArtistPrefix + artist.Name, null)).ToArray();
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
        {
            return [];
        }
    }

    // Pixiv answers "big_ass" with "Big Boss". Its tags are Japanese, so offer the known English names with their translation.
    private static TagSuggestion[] WithFamousTags(string prefix, TagSuggestion[] candidates)
    {
        var matched = TagMatcher.Rank(candidates, prefix, 1, false).Count > 0;
        // Characters whose English name Pixiv does not find: "r_mika" is "rainbow_mika".
        var characters = matched || prefix.Length < 4 ? [] : TagMatcher.Rank(TagNames.Characters, prefix, 5, false);
        var famous = TagMatcher.FindPopular(prefix, 8, allowFuzzy: !matched && characters.Count == 0)
            .Select(tag => (Tag: tag, Names: TagNames.Find(tag.Name)?.Japanese ?? [])).Where(item => item.Names.Length > 0).ToArray();
        var keys = famous.Select(item => TagNames.Key(item.Tag.Name)).ToHashSet(StringComparer.Ordinal);
        return famous.Select(item => item.Tag with { Count = null, Spellings = item.Names.MinBy(name => name.Length) })
            .Concat(characters.Where(tag => !keys.Contains(TagNames.Key(tag.Name))))
            .Concat(candidates.Where(tag => !famous.Any(item => item.Names.Contains(tag.Name)) &&
                !keys.Contains(TagNames.Key(tag.Alias?.Replace(' ', '_') ?? tag.Name)))).ToArray();
    }

    private async Task<IReadOnlyList<TagSuggestion>> SendAndParseAsync(BooruSite site, HttpRequestMessage message, CancellationToken token)
    {
        using var request = message;
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (site.Engine == BooruEngine.Hitomi && response.StatusCode == HttpStatusCode.NotFound)
            return [];
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new BooruAuthenticationException();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Não foi possível consultar as sugestões deste site.", null, response.StatusCode);
        var payload = await ReadAsync(response.Content, site.Engine == BooruEngine.Nozomi ? 8 * 1024 * 1024 : 512 * 1024,
            token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Parse(payload, site.Engine);
    }

    private static HttpRequestMessage CreateNhentaiRequest(string type, string term)
    {
        var request = Prepare(new Uri(BooruSite.Nhentai.BaseUri, "api/v2/tags/autocomplete"), BooruSite.Nhentai.BaseUri);
        request.Method = HttpMethod.Post;
        request.Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = type, ["query"] = term },
            TagRequestJson.Default.DictionaryStringString), Encoding.UTF8, "application/json");
        return request;
    }

    private static Uri HitomiTagUri(string prefix)
    {
        var separator = prefix.IndexOf(':');
        var area = separator > 0 ? prefix[..separator] : "global";
        if (area == "parody")
            area = "series";
        var path = string.Join('/', prefix[(separator + 1)..].Select(letter => letter switch
        {
            '/' => "slash", '.' => "dot", _ => Uri.EscapeDataString(letter.ToString())
        }));
        return new Uri($"https://tagindex.hitomi.la/{Uri.EscapeDataString(area)}/{path}.json");
    }

    private static HttpRequestMessage CreateRequest(BooruSite site, string prefix, char letter)
    {
        if (site.Engine == BooruEngine.Pixiv)
            return Prepare(new Uri(BooruSite.Pixiv.BaseUri, "rpc/cps.php?keyword=" + Uri.EscapeDataString(
                RemoteBooruClient.PixivTagKeyword(prefix.Split('_', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } words
                    ? words : [prefix])) + "&lang=en"),
                BooruSite.Pixiv.BaseUri);
        if (site.Engine == BooruEngine.Hitomi)
            return Prepare(HitomiTagUri(prefix), BooruSite.Hitomi.BaseUri);
        if (site.Engine == BooruEngine.Moebooru)
            return Prepare(new Uri(site.BaseUri, "tag.json?order=count&limit=100&name=" + Uri.EscapeDataString(prefix)), site.BaseUri);
        var known = BooruSite.KnownFor(site.BaseUri);
        // These search fields are public even where the post API needs an account.
        if (known == BooruSite.Gelbooru)
            return Prepare(new Uri(known.BaseUri, "index.php?page=autocomplete2&type=tag_query&limit=20&term=" + Uri.EscapeDataString(prefix)), known.BaseUri);
        if (known == BooruSite.Rule34)
            return Prepare(new Uri(BooruSite.Rule34Api, "autocomplete.php?q=" + Uri.EscapeDataString(prefix)), known.BaseUri);
        if (known == BooruSite.E621 || known == BooruSite.E926)
        {
            // The autocomplete endpoint resolves aliases but needs three letters.
            var request621 = Prepare(new Uri(known.BaseUri, prefix.Length >= 3
                ? "tags/autocomplete.json?expiry=7&search%5Bname_matches%5D=" + Uri.EscapeDataString(prefix)
                : "tags.json?limit=20&search%5Border%5D=count&search%5Bname_matches%5D=" + Uri.EscapeDataString(prefix + "*")), known.BaseUri);
            request621.Headers.UserAgent.Clear();
            request621.Headers.UserAgent.ParseAdd(RemoteBooruClient.E621UserAgent);
            return request621;
        }
        bool hasUser = !string.IsNullOrWhiteSpace(site.UserId);
        bool hasKey = !string.IsNullOrWhiteSpace(site.ApiKey);
        if (site.Engine != BooruEngine.Nozomi && hasUser != hasKey)
            throw new BooruAuthenticationException();
        string endpoint;
        var parameters = new List<KeyValuePair<string, string>>();
        if (site.Engine == BooruEngine.Nozomi)
        {
            return Prepare(new Uri($"https://j.gold-usergeneratedcontent.net/search-{letter}.json"), BooruSite.Nozomi.BaseUri);
        }
        if (site.Engine == BooruEngine.Dapi && known is not null)
        {
            // The search fields of these sites use this endpoint. Their DAPI ignores count ordering.
            endpoint = "autocomplete.php";
            parameters.Add(new("q", prefix));
        }
        else if (site.Engine == BooruEngine.Dapi)
        {
            endpoint = "index.php";
            var pattern = prefix.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            parameters.AddRange([new("page", "dapi"), new("s", "tag"), new("q", "index"), new("json", "1"),
                new("name_pattern", pattern), new("orderby", "count"), new("order", "DESC"), new("limit", "100")]);
            if (hasUser)
                parameters.AddRange([new("user_id", site.UserId!), new("api_key", site.ApiKey!)]);
        }
        else if (site.Engine == BooruEngine.Danbooru && known is not null)
        {
            // This endpoint also corrects typos and finds words in the middle of a tag.
            endpoint = "autocomplete.json";
            parameters.AddRange([new("search[query]", prefix), new("search[type]", "tag_query"), new("limit", "20")]);
        }
        else if (site.Engine == BooruEngine.Danbooru)
        {
            endpoint = "tags.json";
            var pattern = prefix.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("*", "\\*", StringComparison.Ordinal) + "*";
            parameters.AddRange([new("search[name_matches]", pattern), new("search[order]", "count"),
                new("search[hide_empty]", "true"), new("limit", MaximumResults.ToString(CultureInfo.InvariantCulture))]);
        }
        else
        {
            throw new ArgumentException("Mecanismo de sugestÃµes incompatÃ­vel.", nameof(site));
        }
        var query = string.Join("&", parameters.Select(item => Uri.EscapeDataString(item.Key) + "=" + Uri.EscapeDataString(item.Value)));
        var request = Prepare(new Uri(site.BaseUri, endpoint + "?" + query), site.BaseUri);
        if (site.Engine == BooruEngine.Danbooru && hasUser)
        {
            if (site.UserId!.Contains(':'))
            {
                request.Dispose();
                throw new BooruAuthenticationException();
            }
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(site.UserId + ":" + site.ApiKey)));
        }
        return request;
    }

    private static HttpRequestMessage Prepare(Uri uri, Uri referer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Referrer = referer;
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        request.Headers.Accept.ParseAdd("application/json, application/xml;q=0.9");
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        try { return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); }
        catch (HttpRequestException) { throw new HttpRequestException("NÃ£o foi possÃ­vel conectar ao serviÃ§o de sugestÃµes."); }
    }

    private static async Task<string> ReadAsync(HttpContent content, int limit, CancellationToken token)
    {
        if (content.Headers.ContentLength > limit)
            throw new InvalidDataException("A resposta de sugestÃµes excedeu o limite.");
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException("A resposta de sugestÃµes excedeu o limite.");
            output.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
    }

    private static IReadOnlyList<TagSuggestion> Parse(string text, BooruEngine engine)
    {
        var tags = new List<TagSuggestion>();
        try
        {
            if (text.StartsWith('<'))
            {
                using var input = new StringReader(text);
                using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                var document = XDocument.Load(reader);
                if (document.Root?.Name.LocalName != "tags")
                    throw new InvalidDataException("O site devolveu um formato de sugestÃµes incompatÃ­vel.");
                foreach (var tag in document.Root.Elements("tag"))
                    Add(tags, (string?)tag.Attribute("name"), (string?)tag.Attribute("count"));
                return tags;
            }
            using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            if (engine == BooruEngine.Nozomi && root.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in root.EnumerateObject())
                    Add(tags, property.Name, property.Value.ToString());
                return tags;
            }
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!root.TryGetProperty(engine == BooruEngine.Pixiv ? "candidates" : "tag", out root) || root.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("O site devolveu um formato de sugestÃµes incompatÃ­vel.");
            }
            if (root.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("O site devolveu um formato de sugestÃµes incompatÃ­vel.");
            foreach (var tag in root.EnumerateArray())
            {
                if (engine == BooruEngine.Hitomi)
                {
                    if (tag.ValueKind == JsonValueKind.Array && tag.GetArrayLength() >= 3 && tag[0].GetString() is { } title)
                        Add(tags, tag[2].GetString() + ":" + title.Replace(' ', '_'), tag[1].ToString());
                    continue;
                }
                if (tag.ValueKind != JsonValueKind.Object)
                    continue;
                if (engine == BooruEngine.Pixiv)
                {
                    Add(tags, Value(tag, "tag_name"), Value(tag, "access_count"), Value(tag, "tag_translation"));
                    continue;
                }
                string? name = Value(tag, "name") ?? Value(tag, "value");
                string? count = Value(tag, "post_count") ?? Value(tag, "count");
                if (count is null && Value(tag, "label") is { } label && label.EndsWith(')') && label.LastIndexOf('(') is var start && start >= 0)
                    count = label[(start + 1)..^1];
                if (engine == BooruEngine.Nhentai)
                    name = Value(tag, "type") + ":" + name?.Replace(' ', '_');
                Add(tags, name, count, Value(tag, "antecedent") ?? Value(tag, "antecedent_name"));
            }
            return tags;
        }
        catch (JsonException) { throw new InvalidDataException("O site devolveu sugestÃµes invÃ¡lidas."); }
        catch (XmlException) { throw new InvalidDataException("O site devolveu sugestÃµes invÃ¡lidas."); }
    }

    private static string? Value(JsonElement element, string key) => element.TryGetProperty(key, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;

    private static void Add(List<TagSuggestion> tags, string? name, string? count, string? alias = null)
    {
        name = WebUtility.HtmlDecode(name);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsWhiteSpace))
            return;
        long? total = long.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 ? parsed : null;
        tags.Add(new TagSuggestion(name, total) { Alias = string.IsNullOrWhiteSpace(alias) ? null : alias.Trim() });
    }

    private sealed record CacheEntry(IReadOnlyList<TagSuggestion> Tags, DateTimeOffset Created)
    {
        // Narrow large letter indexes before matching on the UI thread. Preserve popularity order.
        private readonly ILookup<string, TagSuggestion>? _byPrefix = Tags.Count > 1000
            ? Tags.Where(tag => tag.Name.Length >= 3)
                .ToLookup(tag => TagNames.Key(tag.Name)[..3], StringComparer.Ordinal)
            : null;

        public IEnumerable<TagSuggestion> ForPrefix(string prefix) =>
            _byPrefix is not null && TagNames.Key(prefix) is { Length: >= 3 } key ? _byPrefix[key[..3]] : Tags;
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class TagRequestJson : System.Text.Json.Serialization.JsonSerializerContext;
