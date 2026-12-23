using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    private readonly object _tagCacheLock = new();
    private readonly Dictionary<(string Site, string Name), TagCategory> _tagCategories = new();

    public async Task<IReadOnlyDictionary<string, TagCategory>> GetTagCategoriesAsync(
        BooruSite site, IReadOnlyList<string> tags, CancellationToken token = default, uint? postId = null)
    {
        token.ThrowIfCancellationRequested();
        var result = new Dictionary<string, TagCategory>(StringComparer.Ordinal);
        if (site.Engine != BooruEngine.Dapi || !BooruSite.TryParseBaseUri(site.Id, out var baseUri))
            return result;
        var apiBase = baseUri;
        if (BooruSite.KnownFor(baseUri) == BooruSite.Rule34)
        {
            if (string.IsNullOrWhiteSpace(site.UserId) || string.IsNullOrWhiteSpace(site.ApiKey))
                return result;
            apiBase = BooruSite.Rule34Api;
            baseUri = BooruSite.Rule34.BaseUri;
        }
        var names = tags.Where(tag => tag.Length is > 0 and <= 200 && !tag.Any(char.IsWhiteSpace))
            .Distinct(StringComparer.Ordinal).Take(500).ToArray();
        lock (_tagCacheLock)
        {
            foreach (string name in names)
                if (_tagCategories.TryGetValue((site.Id, name), out var category))
                    result[name] = category;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        // Safebooru and Xbooru ignore the DAPI names parameter. Their post page supplies all tag types in one request.
        if (site.BaseUri.Host is "safebooru.org" or "www.safebooru.org" or "xbooru.com")
        {
            if (postId is > 0 && names.Any(name => !result.ContainsKey(name)))
                await ReadSafebooruTagCategoriesAsync(site, baseUri, postId.Value, names, result, deadline.Token).ConfigureAwait(false);
            return result;
        }
        foreach (var batch in names.Where(name => !result.ContainsKey(name)).Chunk(100))
        {
            var parameters = new List<KeyValuePair<string, string>>
            {
                new("page", "dapi"), new("s", "tag"), new("q", "index"), new("json", "1"),
                new("limit", batch.Length.ToString(CultureInfo.InvariantCulture)), new("names", string.Join(" ", batch))
            };
            if (!string.IsNullOrEmpty(site.UserId) && !string.IsNullOrEmpty(site.ApiKey))
                parameters.AddRange([new("user_id", site.UserId), new("api_key", site.ApiKey)]);
            string query = string.Join("&", parameters.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiBase, "index.php?" + query));
            request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
            request.Headers.Referrer = baseUri;
            using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return result;
            string text = Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, deadline.Token).ConfigureAwait(false))
                .TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            var (rows, _) = text.StartsWith('<') ? ParseXml(text, "tag") : ParseJson(text, "tag");
            foreach (string name in batch)
                result[name] = TagCategory.Unknown;
            foreach (var row in rows)
            {
                if (row.GetValueOrDefault("name") is not { } name || !result.ContainsKey(name))
                    continue;
                result[name] = row.GetValueOrDefault("type") switch
                {
                    "0" => TagCategory.General,
                    "1" => TagCategory.Artist,
                    "3" => TagCategory.Copyright,
                    "4" => TagCategory.Character,
                    "5" => TagCategory.Metadata,
                    _ => TagCategory.Unknown
                };
            }
            lock (_tagCacheLock)
            {
                if (_tagCategories.Count + batch.Length > 4096)
                    _tagCategories.Clear();
                foreach (string name in batch)
                    _tagCategories[(site.Id, name)] = result[name];
            }
        }
        return result;
    }

    private async Task ReadSafebooruTagCategoriesAsync(BooruSite site, Uri baseUri, uint postId,
        IReadOnlyList<string> names, Dictionary<string, TagCategory> result, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(baseUri, "index.php?page=post&s=view&id=" + postId.ToString(CultureInfo.InvariantCulture)));
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        request.Headers.Referrer = baseUri;
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return;
        string html = Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, token).ConfigureAwait(false));
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
                                     RegexOptions.Singleline | RegexOptions.NonBacktracking;
        var matches = Regex.Matches(html,
            "<li\\b[^>]*\\bclass\\s*=\\s*[\"'][^\"']*\\btag-type-(?<category>artist|copyright|character|general|metadata|meta)\\b[^\"']*[\"'][^>]*>(?<body>.*?)</li>",
            options, TimeSpan.FromSeconds(1));
        foreach (Match match in matches)
        {
            foreach (Match link in Regex.Matches(match.Groups["body"].Value,
                         "\\bhref\\s*=\\s*[\"'](?<url>[^\"']+)[\"']", options, TimeSpan.FromSeconds(1)))
            {
                if (!Uri.TryCreate(baseUri, WebUtility.HtmlDecode(link.Groups["url"].Value), out var uri) ||
                    uri.Host != baseUri.Host)
                    continue;
                string? encoded = uri.Query.TrimStart('?').Split('&').FirstOrDefault(part => part.StartsWith("tags=", StringComparison.Ordinal));
                if (encoded is null)
                    continue;
                string name = Uri.UnescapeDataString(encoded[5..].Replace('+', ' '));
                if (!wanted.Contains(name))
                    continue;
                result[name] = match.Groups["category"].Value.ToLowerInvariant() switch
                {
                    "artist" => TagCategory.Artist,
                    "copyright" => TagCategory.Copyright,
                    "character" => TagCategory.Character,
                    "general" => TagCategory.General,
                    "meta" or "metadata" => TagCategory.Metadata,
                    _ => TagCategory.Unknown
                };
            }
        }
        lock (_tagCacheLock)
        {
            if (_tagCategories.Count + result.Count > 4096)
                _tagCategories.Clear();
            foreach (var pair in result)
                _tagCategories[(site.Id, pair.Key)] = pair.Value;
        }
    }
}
