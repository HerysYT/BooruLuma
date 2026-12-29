using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    private static readonly Uri HitomiIndexHost = new("https://ltn.gold-usergeneratedcontent.net/");
    private static readonly Uri HitomiVideoHost = new("https://streaming.gold-usergeneratedcontent.net/");
    private readonly SemaphoreSlim _hitomiRoutingGate = new(1);
    private HitomiRouting? _hitomiRouting;
    private DateTimeOffset _hitomiRoutingExpires;

    private async Task<NozomiPage> SearchHitomiAsync(BooruSite site, string query, int page, int pageSize,
        uint? albumId, CancellationToken token)
    {
        if (site.BaseUri != BooruSite.Hitomi.BaseUri)
            throw new ArgumentException("Configure a fonte Hitomi.la com seu endereço oficial.", nameof(site));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        token = deadline.Token;
        albumId ??= ParseHitomiAlbumQuery(query);
        if (albumId is { } id)
        {
            var post = page == 0 ? await ReadHitomiGalleryAsync(id, token).ConfigureAwait(false) : null;
            return new NozomiPage(post is null ? [] : [post], page + 1, false, post is null ? 0 : 1);
        }

        var (ids, hasMore, total) = await ReadHitomiIdsAsync(query, page, pageSize, token).ConfigureAwait(false);
        var posts = new NozomiPost?[ids.Length];
        Exception? failure = null;
        await Parallel.ForEachAsync(Enumerable.Range(0, ids.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = token },
            async (index, cancellation) =>
            {
                try { posts[index] = await ReadHitomiGalleryAsync(ids[index], cancellation).ConfigureAwait(false); }
                // One broken album must not hide the rest of the page.
                catch (Exception error) when (!cancellation.IsCancellationRequested &&
                    error is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
                {
                    failure = error;
                }
            }).ConfigureAwait(false);
        if (failure is not null && posts.All(post => post is null))
            ExceptionDispatchInfo.Throw(failure);
        return new NozomiPage(posts.OfType<NozomiPost>().ToArray(), page + 1, hasMore, total);
    }

    private static uint? ParseHitomiAlbumQuery(string query)
    {
        if (uint.TryParse(query.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
            return id;
        if (!Uri.TryCreate(query.Trim(), UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || url.Host is not ("hitomi.la" or "www.hitomi.la"))
            return null;
        var file = Path.GetFileNameWithoutExtension(url.AbsolutePath);
        var idText = file[(file.LastIndexOf('-') + 1)..];
        return url.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 ? id : null;
    }

    private async Task<NozomiPost?> ReadHitomiGalleryAsync(uint id, CancellationToken token)
    {
        using var request = HitomiRequest(FormattableString.Invariant($"galleries/{id}.js"));
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;
        response.EnsureSuccessStatusCode();
        string text = Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, token).ConfigureAwait(false))
            .TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        int equals = text.IndexOf('=');
        if (equals < 0 || text[..equals].Trim() != "var galleryinfo")
            throw new InvalidDataException("O Hitomi.la retornou metadados de álbum em formato desconhecido.");

        using var document = JsonDocument.Parse(text[(equals + 1)..].Trim().TrimEnd(';'));
        var gallery = document.RootElement;
        if (gallery.ValueKind != JsonValueKind.Object ||
            !gallery.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array ||
            files.GetArrayLength() == 0)
            return null;

        var routing = await LoadHitomiRoutingAsync(token).ConfigureAwait(false);
        var pages = new List<NozomiMedia>(files.GetArrayLength());
        foreach (var file in files.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var hash = JsonString(file, "hash")?.ToLowerInvariant();
            if (!ValidHitomiHash(hash))
                continue;

            var thumbnail = routing.Url(hash!, thumbnail: true);
            var image = routing.Url(hash!, thumbnail: false);
            pages.Add(new NozomiMedia(thumbnail, image, image, false, Dimension(file, "width"),
                Dimension(file, "height"), "webp") { HasOriginal = true });
        }
        if (pages.Count == 0)
            return null;
        // Animations list only their covers as files.
        if (JsonString(gallery, "videofilename") is { Length: > 0 } video)
            pages = [new NozomiMedia(pages[0].ThumbnailUrl, pages[0].PreviewUrl,
                new Uri(HitomiVideoHost, "videos/" + Uri.EscapeDataString(video)), true, 0, 0,
                Path.GetExtension(video).TrimStart('.').ToLowerInvariant()) { HasOriginal = true }];

        var tags = ReadHitomiTags(gallery);
        return new NozomiPost(id, pages, tags.Keys.ToArray())
        {
            SiteId = BooruSite.Hitomi.Id,
            SourcePage = new Uri(BooruSite.Hitomi.BaseUri, FormattableString.Invariant($"reader/{id}.html")),
            Title = JsonString(gallery, "title"),
            TagCategories = tags
        };
    }

    private static int Dimension(JsonElement file, string name) =>
        int.TryParse(JsonString(file, name), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : 0;

    private static Dictionary<string, TagCategory> ReadHitomiTags(JsonElement gallery)
    {
        var tags = new Dictionary<string, TagCategory>(StringComparer.Ordinal);
        foreach (var (group, itemName, prefix, category) in new[] {
            ("tags", "tag", "tag", TagCategory.General),
            ("artists", "artist", "artist", TagCategory.Artist),
            ("parodys", "parody", "parody", TagCategory.Copyright),
            ("characters", "character", "character", TagCategory.Character),
            ("groups", "group", "group", TagCategory.Artist) })
        {
            if (!gallery.TryGetProperty(group, out var entries) || entries.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var entry in entries.EnumerateArray())
            {
                var name = JsonString(entry, itemName)?.Trim();
                if (string.IsNullOrEmpty(name))
                    continue;
                var field = group != "tags" ? prefix : JsonString(entry, "female") is "1" or "True" ? "female" :
                    JsonString(entry, "male") is "1" or "True" ? "male" : prefix;
                if (name.StartsWith(field + ":", StringComparison.OrdinalIgnoreCase))
                    name = name[(field.Length + 1)..];
                tags.TryAdd(field + ":" + name.ToLowerInvariant().Replace(' ', '_'), category);
            }
        }
        foreach (var field in new[] { "language", "type" })
            if (JsonString(gallery, field)?.Trim() is { Length: > 0 } value)
                tags.TryAdd(field + ":" + value.ToLowerInvariant().Replace(' ', '_'), TagCategory.Metadata);
        return tags;
    }

    private static HttpRequestMessage HitomiRequest(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(HitomiIndexHost, path));
        request.Headers.Referrer = BooruSite.Hitomi.BaseUri;
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        return request;
    }

    internal static bool IsHitomiMedia(Uri uri) => uri.IsAbsoluteUri && uri.Host is
        "atn.gold-usergeneratedcontent.net" or "btn.gold-usergeneratedcontent.net" or
        "w1.gold-usergeneratedcontent.net" or "w2.gold-usergeneratedcontent.net" or "streaming.gold-usergeneratedcontent.net";

    internal async Task<Uri> RefreshHitomiMediaUriAsync(Uri uri, CancellationToken token)
    {
        var hash = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
        if (!ValidHitomiHash(hash) || !uri.AbsolutePath.EndsWith(".webp", StringComparison.Ordinal))
            return uri;
        var routing = await LoadHitomiRoutingAsync(token).ConfigureAwait(false);
        return routing.Url(hash, thumbnail: uri.Host.StartsWith("atn.", StringComparison.Ordinal) ||
            uri.Host.StartsWith("btn.", StringComparison.Ordinal));
    }

    private async Task<HitomiRouting> LoadHitomiRoutingAsync(CancellationToken token)
    {
        await _hitomiRoutingGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_hitomiRouting is not null && _hitomiRoutingExpires > DateTimeOffset.UtcNow)
                return _hitomiRouting;
            using var request = HitomiRequest("gg.js");
            using var response = await SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string script = Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, token).ConfigureAwait(false));
            _hitomiRouting = HitomiRouting.Parse(script);
            _hitomiRoutingExpires = DateTimeOffset.UtcNow.AddMinutes(5);
            return _hitomiRouting;
        }
        finally { _hitomiRoutingGate.Release(); }
    }

    private static bool ValidHitomiHash(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

    private sealed record HitomiRouting(string Prefix, bool[] SecondaryHost)
    {
        private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

        public static HitomiRouting Parse(string script)
        {
            // Read only the numeric routing table and path prefix from the public client script.
            var prefix = Regex.Match(script, @"\bb\s*:\s*['""](\d{1,20})/['""]", Options);
            var fallback = Regex.Match(script, @"\bvar\s+o\s*=\s*([01])\s*;", Options);
            if (!prefix.Success || !fallback.Success)
                throw new InvalidDataException("O Hitomi.la alterou o formato do servidor de imagens.");

            var secondary = new bool[4096];
            Array.Fill(secondary, fallback.Groups[1].Value == "1");
            foreach (Match group in Regex.Matches(script, @"((?:\bcase\s+\d{1,4}\s*:\s*)+)\bo\s*=\s*([01])\s*;\s*break\b", Options))
            {
                bool alternate = group.Groups[2].Value == "1";
                foreach (Match entry in Regex.Matches(group.Groups[1].Value, @"\bcase\s+(\d{1,4})", Options))
                {
                    int index = int.Parse(entry.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (index >= secondary.Length)
                        throw new InvalidDataException("O Hitomi.la retornou uma rota de imagem inválida.");
                    secondary[index] = alternate;
                }
            }
            return new HitomiRouting(prefix.Groups[1].Value, secondary);
        }

        public Uri Url(string hash, bool thumbnail)
        {
            // The last hex digit is followed by the previous two digits in the CDN shard key.
            string path = hash[^1..] + hash[^3..^1];
            int shard = int.Parse(path, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            bool alternate = SecondaryHost[shard];
            if (thumbnail)
                return new Uri($"https://{(alternate ? "btn" : "atn")}.gold-usergeneratedcontent.net/webpbigtn/{path[0]}/{path[1..]}/{hash}.webp");
            return new Uri(FormattableString.Invariant(
                $"https://w{(alternate ? 2 : 1)}.gold-usergeneratedcontent.net/{Prefix}/{shard}/{hash}.webp"));
        }
    }
}
