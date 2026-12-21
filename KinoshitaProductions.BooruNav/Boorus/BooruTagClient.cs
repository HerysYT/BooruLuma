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

public sealed record TagSuggestion(string Name, long? Count);

public sealed class BooruTagClient(HttpClient client)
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
        if (!ValidPrefix(prefix) || site.Engine is BooruEngine.Hitomi or BooruEngine.Nhentai or BooruEngine.E621 or BooruEngine.Moebooru)
            return true;
        CacheEntry? entry;
        bool complete;
        lock (_sync)
        {
            entry = ExactCache(site, prefix);
            complete = entry is not null;
            if (!complete && site.Engine != BooruEngine.Nozomi)
                entry = _cache.Where(item => item.Key.Site == site &&
                        prefix.StartsWith(item.Key.Prefix, StringComparison.Ordinal) && Fresh(item.Value))
                    .OrderByDescending(item => item.Key.Prefix.Length).Select(item => item.Value).FirstOrDefault();
        }
        if (entry is not null)
            suggestions = Match(entry.ForPrefix(prefix), prefix);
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
        return Match(await pending.WaitAsync(cancellationToken).ConfigureAwait(false), prefix);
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

            using var request = CreateRequest(site, prefix, letter);
            using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new BooruAuthenticationException();
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("NÃ£o foi possÃ­vel consultar as sugestÃµes deste site.", null, response.StatusCode);
            var payload = await ReadAsync(response.Content, site.Engine == BooruEngine.Nozomi ? 8 * 1024 * 1024 : 512 * 1024,
                deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            // Sort/deduplicate once per response, not once per keystroke over Nozomi's entire letter index.
            candidates = Parse(payload, site.Engine)
                .GroupBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(tag => tag.Count).First())
                .OrderByDescending(tag => tag.Count).ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            deadline.Token.ThrowIfCancellationRequested();
            // Pixiv returns tag visits, not post counts. Keep the ranking without showing visits as posts.
            if (site.Engine == BooruEngine.Pixiv)
                candidates = candidates.Select(tag => tag with { Count = null }).ToArray();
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
                {
                    if (_cache.Count >= 128 && !_cache.ContainsKey(key))
                        _cache.Remove(_cache.MinBy(item => item.Value.Created).Key);
                    _cache[key] = entry;
                }
            }
            return candidates;
        }
        finally
        {
            _requests.Release();
        }
    }

    private static IReadOnlyList<TagSuggestion> Match(IEnumerable<TagSuggestion> tags, string prefix)
    {
        var exact = tags.FirstOrDefault(tag => tag.Name.Equals(prefix, StringComparison.OrdinalIgnoreCase));
        var matches = tags.Where(tag => !ReferenceEquals(tag, exact) &&
            tag.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return (exact is null ? matches : matches.Prepend(exact)).Take(MaximumResults).ToArray();
    }

    private static HttpRequestMessage CreateRequest(BooruSite site, string prefix, char letter)
    {
        if (site.Engine == BooruEngine.Pixiv)
            return Prepare(new Uri(BooruSite.Pixiv.BaseUri, "rpc/cps.php?keyword=" + Uri.EscapeDataString(prefix) + "&lang=en"),
                BooruSite.Pixiv.BaseUri);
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
        if (site.Engine == BooruEngine.Dapi && site.BaseUri.Host is "safebooru.org" or "www.safebooru.org")
        {
            // Safebooru's own search field uses this endpoint. Its DAPI ignores count ordering.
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
        var isRule34 = BooruSite.KnownFor(site.BaseUri) == BooruSite.Rule34;
        if (isRule34 && !hasKey)
            throw new BooruAuthenticationException();
        var request = Prepare(new Uri(isRule34 ? BooruSite.Rule34Api : site.BaseUri, endpoint + "?" + query),
            isRule34 ? BooruSite.Rule34.BaseUri : site.BaseUri);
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
                if (tag.ValueKind != JsonValueKind.Object)
                    continue;
                if (engine == BooruEngine.Pixiv)
                {
                    Add(tags, Value(tag, "tag_name"), Value(tag, "access_count"));
                    continue;
                }
                string? name = Value(tag, "name") ?? Value(tag, "value");
                string? count = Value(tag, "post_count") ?? Value(tag, "count");
                if (count is null && Value(tag, "label") is { } label && label.EndsWith(')') && label.LastIndexOf('(') is var start && start >= 0)
                    count = label[(start + 1)..^1];
                Add(tags, name, count);
            }
            return tags;
        }
        catch (JsonException) { throw new InvalidDataException("O site devolveu sugestÃµes invÃ¡lidas."); }
        catch (XmlException) { throw new InvalidDataException("O site devolveu sugestÃµes invÃ¡lidas."); }
    }

    private static string? Value(JsonElement element, string key) => element.TryGetProperty(key, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;

    private static void Add(List<TagSuggestion> tags, string? name, string? count)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsWhiteSpace))
            return;
        long? total = long.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 ? parsed : null;
        tags.Add(new TagSuggestion(name, total));
    }

    private sealed record CacheEntry(IReadOnlyList<TagSuggestion> Tags, DateTimeOffset Created)
    {
        // Narrow large letter indexes before matching on the UI thread. Preserve popularity order.
        private readonly ILookup<string, TagSuggestion>? _byPrefix = Tags.Count > 1000
            ? Tags.Where(tag => tag.Name.Length >= 3)
                .ToLookup(tag => tag.Name[..3], StringComparer.OrdinalIgnoreCase)
            : null;

        public IEnumerable<TagSuggestion> ForPrefix(string prefix) =>
            _byPrefix is not null && prefix.Length >= 3 ? _byPrefix[prefix[..3]] : Tags;
    }
}
