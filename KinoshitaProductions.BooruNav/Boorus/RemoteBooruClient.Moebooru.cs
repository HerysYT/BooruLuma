using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    private async Task<NozomiPage> SearchMoebooruAsync(BooruSite site, string query, int page, int pageSize,
        uint? postId, ContentRatingFilter ratings, CancellationToken token)
    {
        var address = site.BaseUri;
        var host = address.Host.StartsWith("www.", StringComparison.Ordinal) ? address.Host[4..] : address.Host;
        if (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort ||
            host is not ("yande.re" or "konachan.net" or "konachan.com" or "sakugabooru.com") ||
            address.AbsolutePath != "/" || !string.IsNullOrEmpty(address.UserInfo) ||
            !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
            throw new ArgumentException("Configure o endereço HTTPS oficial do Yande.re ou Konachan.", nameof(site));
        // Sakugabooru only answers on its www address.
        var baseUri = new Uri("https://" + (host == "sakugabooru.com" ? "www." : "") + host + "/");
        if (!string.IsNullOrWhiteSpace(site.UserId) || !string.IsNullOrWhiteSpace(site.ApiKey))
            throw new ArgumentException("A consulta pública do Yande.re e Konachan usa as credenciais em branco.", nameof(site));

        ratings &= ContentRatings.Available(site);
        bool safeSite = baseUri.Host == "konachan.net";
        if (safeSite)
            ratings &= ContentRatingFilter.Safe;
        if (ratings == ContentRatingFilter.None)
            return new NozomiPage([], page + 1, false, 0);
        var filteredQuery = postId is { } id
            ? "id:" + id.ToString(CultureInfo.InvariantCulture)
            : ContentRatings.Apply(site, query, ratings);
        if (safeSite)
            filteredQuery = ContentRatings.Apply(site, filteredQuery, ContentRating.Safe);
        var parameters = new Dictionary<string, string>
        {
            ["limit"] = pageSize.ToString(CultureInfo.InvariantCulture),
            ["page"] = (page + 1).ToString(CultureInfo.InvariantCulture),
            ["tags"] = filteredQuery,
            ["api_version"] = "2",
            ["include_tags"] = "1"
        };
        string encoded = string.Join("&", parameters.Select(pair =>
            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "post.json?" + encoded));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        request.Headers.Referrer = baseUri;
        using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new BooruAuthenticationException();
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new InvalidDataException("A API redirecionou a consulta. Confira o endereço oficial do site.");
        if (!response.IsSuccessStatusCode)
        {
            var retryAfter = response.Headers.RetryAfter;
            throw new DownloadHttpException("A API do site não pôde responder. Tente novamente mais tarde.",
                response.StatusCode, retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow);
        }
        var text = Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, deadline.Token).ConfigureAwait(false))
            .TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        var types = new Dictionary<string, TagCategory>(StringComparer.Ordinal);
        if (text.StartsWith('{'))
            text = ReadMoebooruTagTypes(text, types);
        if (!text.StartsWith('['))
        {
            ThrowApiFailure(text);
            throw new InvalidDataException("O site não devolveu a lista JSON esperada da API.");
        }
        var (rows, _) = ParseJson(text);
        if (rows.Count > pageSize)
            throw new InvalidDataException("O site ignorou o tamanho da página solicitada.");
        var posts = new List<NozomiPost>(rows.Count);
        var seen = new HashSet<uint>();
        bool allRatings = ratings == ContentRatings.Available(site) && !safeSite;
        foreach (var row in rows)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (row.GetValueOrDefault("status") == "deleted")
                continue;
            var post = ParsePost(site, baseUri, row);
            if (post is null || (postId.HasValue && post.Id != postId.Value) ||
                (!allRatings && (ratings & ContentRatings.ToFilter(post.Rating)) == ContentRatingFilter.None) ||
                !seen.Add(post.Id))
                continue;
            posts.Add(post with { TagCategories = post.Tags.Where(types.ContainsKey).ToDictionary(tag => tag, tag => types[tag]), SourcePage = new Uri(baseUri,
                "post/show/" + post.Id.ToString(CultureInfo.InvariantCulture)) });
        }
        return new NozomiPage(posts, page + 1, !postId.HasValue && rows.Count == pageSize, null);
    }

    /// <summary>Version 2 wraps the posts and lists the type of every tag used by them. Returns the posts alone.</summary>
    private static string ReadMoebooruTagTypes(string text, Dictionary<string, TagCategory> types)
    {
        using var document = JsonDocument.Parse(text);
        if (!document.RootElement.TryGetProperty("posts", out var posts) || posts.ValueKind != JsonValueKind.Array)
            return text;
        if (document.RootElement.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
            foreach (var tag in tags.EnumerateObject())
                types[tag.Name] = tag.Value.ToString() switch
                {
                    "artist" or "circle" => TagCategory.Artist,
                    "copyright" => TagCategory.Copyright,
                    "character" => TagCategory.Character,
                    "general" => TagCategory.General,
                    _ => TagCategory.Metadata
                };
        return posts.GetRawText();
    }
}
