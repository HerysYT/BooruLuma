using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    // e621 and e926 share their service. Space all API starts by one second,
    // below the documented two requests per second hard limit.
    private static readonly SemaphoreSlim E621RequestGate = new(1, 1);
    private static long _lastE621Request;
    internal const string E621UserAgent = "BooruLuma/1.0 (https://github.com/HerysYT/BooruLuma)";

    private async Task<NozomiPage> SearchE621Async(BooruSite site, string query, int page, int pageSize,
        uint? postId, ContentRatingFilter ratings, CancellationToken token)
    {
        var official = BooruSite.KnownFor(site.BaseUri);
        if (official?.Engine != BooruEngine.E621)
            throw new ArgumentException("Configure o e621 ou e926 com o endereço HTTPS oficial.", nameof(site));
        ratings &= ContentRatings.Available(site);
        if (official.BaseUri.Host == "e926.net") ratings &= ContentRatingFilter.Safe;
        if (ratings == ContentRatingFilter.None)
            return new NozomiPage([], page + 1, false, 0);
        bool hasUser = !string.IsNullOrWhiteSpace(site.UserId);
        if (hasUser != !string.IsNullOrWhiteSpace(site.ApiKey) || site.UserId?.Contains(':') == true)
            throw new BooruAuthenticationException();

        var endpoint = postId is { } id
            ? FormattableString.Invariant($"posts/{id}.json?mode=extended")
            : FormattableString.Invariant($"posts.json?mode=extended&limit={pageSize}&page={page + 1}&tags={Uri.EscapeDataString(ContentRatings.Apply(site, query, ratings))}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        token = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(official.BaseUri, endpoint));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd(E621UserAgent);
        request.Headers.Referrer = official.BaseUri;
        if (hasUser)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(site.UserId + ":" + site.ApiKey)));

        using var response = await SendE621Async(request, token).ConfigureAwait(false);
        if (postId.HasValue && response.StatusCode == HttpStatusCode.NotFound)
            return new NozomiPage([], page + 1, false, 0);
        if (response.Headers.Contains("cf-mitigated"))
            throw new InvalidDataException("O site solicitou uma verificação de acesso. Tente novamente mais tarde.");
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new BooruAuthenticationException();
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new InvalidDataException("O e621 redirecionou a API. Confira o endereço oficial cadastrado.");
        if (!response.IsSuccessStatusCode)
        {
            var retryAfter = response.Headers.RetryAfter;
            throw new DownloadHttpException("O e621 não pôde responder. Tente novamente mais tarde.",
                response.StatusCode, retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow);
        }
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("O e621 não devolveu os dados da API. Tente novamente mais tarde.");

        using var document = JsonDocument.Parse(await ReadPayloadAsync(response.Content, token).ConfigureAwait(false));
        var root = document.RootElement;
        var result = root;
        // Current endpoints return the post or array directly. Older deployments wrap them.
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(postId.HasValue ? "post" : "posts", out var wrapped))
            result = wrapped;
        if (postId.HasValue
            ? result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("id", out _)
            : result.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("O e621 devolveu uma resposta de posts inválida.");
        JsonElement[] entries = postId.HasValue ? [result] : result.EnumerateArray().ToArray();
        if (entries.Length > pageSize)
            throw new InvalidDataException("O e621 ignorou o tamanho da página solicitado.");
        var posts = new List<NozomiPost>();
        var seen = new HashSet<uint>();
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (ParseE621Post(site, item) is { } post && (!postId.HasValue || post.Id == postId.Value) &&
                seen.Add(post.Id) && (ratings & ContentRatings.ToFilter(post.Rating)) != ContentRatingFilter.None)
                posts.Add(post);
        }
        return new NozomiPage(posts, page + 1, !postId.HasValue && entries.Length == pageSize, null);
    }

    private async Task<HttpResponseMessage> SendE621Async(HttpRequestMessage request, CancellationToken token)
    {
        await WaitE621TurnAsync(token).ConfigureAwait(false);
        return await SendAsync(request, token).ConfigureAwait(false);
    }

    internal static async Task WaitE621TurnAsync(CancellationToken token)
    {
        await E621RequestGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_lastE621Request != 0)
            {
                var remaining = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(_lastE621Request);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token).ConfigureAwait(false);
            }
            _lastE621Request = Stopwatch.GetTimestamp();
        }
        finally { E621RequestGate.Release(); }
    }

    private static NozomiPost? ParseE621Post(BooruSite site, JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            (item.TryGetProperty("flags", out var flags) && flags.ValueKind == JsonValueKind.Object &&
                flags.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True))
            return null;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Set(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields[name] = value;
        }
        Set("id", JsonString(item, "id"));
        Set("rating", JsonString(item, "rating"));
        var modern = item.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Object;
        var file = modern && files.TryGetProperty("original", out var original) ? original :
            item.TryGetProperty("file", out var legacy) ? legacy : default;
        var fileUrl = E621MediaUrl(JsonString(file, "url"));
        // Hidden and deleted posts can still have metadata. Never synthesize their URLs.
        if (fileUrl is null) return null;
        Set("file_url", fileUrl);
        Set("width", JsonString(file, "width"));
        Set("height", JsonString(file, "height"));
        var metadata = modern && files.TryGetProperty("meta", out var fileMeta) ? fileMeta : file;
        Set("md5", JsonString(metadata, "md5"));
        Set("file_size", JsonString(metadata, "size"));
        Set("duration", JsonString(metadata, "duration") ?? JsonString(item, "duration"));
        if (item.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array)
            Set("source", string.Join("\n", sources.EnumerateArray()
                .Where(source => source.ValueKind == JsonValueKind.String).Select(source => source.GetString())));
        Set("file_ext", modern && files.TryGetProperty("meta", out var meta)
            ? JsonString(meta, "ext") : JsonString(file, "ext"));
        var mediaRoot = modern ? files : item;
        foreach (var kind in new[] { "preview", "sample" })
        {
            if (!mediaRoot.TryGetProperty(kind, out var media)) continue;
            Set(kind + "_url", E621MediaUrl(modern
                ? JsonString(media, "jpg") ?? JsonString(media, "webp") : JsonString(media, "url")));
        }
        AddVideoPreviewFields(item, fields);
        if (fields.TryGetValue("video_preview_url", out var light) && E621MediaUrl(light) is null)
            fields.Remove("video_preview_url");
        if (item.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
        {
            var all = new List<string>();
            foreach (var category in tags.EnumerateObject())
            {
                if (category.Value.ValueKind != JsonValueKind.Array) continue;
                var names = category.Value.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.String)
                    .Select(tag => tag.GetString()!).Where(tag => tag.Length > 0 && !tag.Any(char.IsWhiteSpace)).ToArray();
                all.AddRange(names);
                Set("tag_string_" + category.Name, string.Join(" ", names));
            }
            Set("tags", string.Join(" ", all));
        }
        else if (tags.ValueKind == JsonValueKind.Array)
            // The short form of the API lists every tag without its category.
            Set("tags", string.Join(" ", tags.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.String).Select(tag => tag.GetString())));
        return ParsePost(site, site.BaseUri, fields);
    }

    private static string? E621MediaUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
        (uri.Host == "e621.net" || uri.Host.EndsWith(".e621.net", StringComparison.Ordinal))
            ? uri.AbsoluteUri : null;
}
