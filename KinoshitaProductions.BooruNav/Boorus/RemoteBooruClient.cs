using System;
using System.Collections.Concurrent;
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
using KinoshitaProductions.BooruNav.Media;
using System.Xml;
using System.Xml.Linq;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed class BooruAuthenticationException : Exception
{
    public BooruAuthenticationException() : base(
        "O site recusou o acesso à API. Verifique o usuário, a chave de API e as permissões da conta.") { }
}

public sealed partial class RemoteBooruClient(HttpClient client)
{
    private const int MaximumPayloadBytes = 8 * 1024 * 1024;
    private const int GelbooruMaximumOffset = 1000;
    private const string RecentOnly = " age:<1month";
    private readonly ConcurrentDictionary<string, bool> _slowOrders = new(StringComparer.Ordinal);
    // The lowest post id on the last page before each depth limit, by search, page size and page.
    private readonly ConcurrentDictionary<(string Query, int PageSize, int Page), uint> _deepPageIds = new();

    public Task<NozomiPage> SearchAsync(BooruSite site, string query, int page, int pageSize,
        CancellationToken cancellationToken = default) =>
        SearchAsync(site, query, page, pageSize, ContentRating.All, cancellationToken);

    public async Task<NozomiPage> SearchAsync(BooruSite site, string query, int page, int pageSize,
        ContentRating rating, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(site);
        if (!ContentRatings.Choices(site).Contains(rating))
            throw new ArgumentOutOfRangeException(nameof(rating), "Esta classificação não é suportada pelo site.");
        return await SearchAsync(site, query, page, pageSize, ContentRatings.ToFilter(rating), cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<NozomiPage> SearchAsync(BooruSite site, string query, int page, int pageSize,
        ContentRatingFilter selection, CancellationToken cancellationToken = default)
        => SearchCoreAsync(site, query, page, pageSize, selection, null, cancellationToken);

    public async Task<NozomiPost?> GetPostAsync(BooruSite site, uint id, CancellationToken cancellationToken = default)
    {
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id));
        var result = await SearchCoreAsync(site, "", 0, 1, ContentRatings.Available(site), id, cancellationToken)
            .ConfigureAwait(false);
        return result.Posts.FirstOrDefault(post => post.Id == id);
    }

    private async Task<NozomiPage> SearchCoreAsync(BooruSite site, string query, int page, int pageSize,
        ContentRatingFilter selection, uint? postId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(site);
        if (page < 0 || page == int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (pageSize is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        cancellationToken.ThrowIfCancellationRequested();
        if (site.Engine == BooruEngine.Hitomi)
            return await SearchHitomiAsync(site, query, page, pageSize, postId, cancellationToken).ConfigureAwait(false);
        if (site.Engine == BooruEngine.Nhentai)
            return await SearchNhentaiAsync(site, query, page, pageSize, postId, cancellationToken).ConfigureAwait(false);
        if (selection == ContentRatingFilter.None)
            return new NozomiPage([], page + 1, false, 0);
        if (site.Engine == BooruEngine.Pixiv)
            return await SearchPixivAsync(site, query, page, pageSize, postId, selection, cancellationToken).ConfigureAwait(false);
        if (site.Engine == BooruEngine.E621)
            return await SearchE621Async(site, query, page, pageSize, postId, selection, cancellationToken).ConfigureAwait(false);
        if (site.Engine == BooruEngine.Moebooru)
            return await SearchMoebooruAsync(site, query, page, pageSize, postId, selection, cancellationToken).ConfigureAwait(false);
        if (site.Engine is not (BooruEngine.Dapi or BooruEngine.Danbooru) ||
            !BooruSite.TryParseBaseUri(site.BaseUri.AbsoluteUri, out var baseUri))
            throw new ArgumentException("Configure uma URL HTTPS e um mecanismo de API compatível.", nameof(site));
        selection &= ContentRatings.Available(site);
        if (selection == ContentRatingFilter.None)
            return new NozomiPage([], page + 1, false, 0);
        bool allRatings = selection == ContentRatings.Available(site);
        bool hasUser = !string.IsNullOrWhiteSpace(site.UserId);
        bool hasKey = !string.IsNullOrWhiteSpace(site.ApiKey);
        bool isRule34 = site.Engine == BooruEngine.Dapi && BooruSite.KnownFor(baseUri) == BooruSite.Rule34;
        if (hasUser != hasKey || (isRule34 && !hasKey))
            throw new BooruAuthenticationException();
        if (isRule34)
            baseUri = BooruSite.Rule34.BaseUri;
        var filteredQuery = postId is { } id && site.Engine == BooruEngine.Danbooru
            ? "id:" + id.ToString(CultureInfo.InvariantCulture)
            : ContentRatings.Apply(site, query, selection);
        string searchedQuery = filteredQuery;
        if (_slowOrders.ContainsKey(searchedQuery))
            filteredQuery += RecentOnly;
        // Gelbooru stops answering about 1,000 posts into a search. From there on, ask for the ids below the last one shown.
        int hopPages = postId is null && site.Engine == BooruEngine.Dapi && BooruSite.KnownFor(baseUri) == BooruSite.Gelbooru &&
            !filteredQuery.Split(' ').Any(term => term.TrimStart('-').StartsWith("sort:", StringComparison.OrdinalIgnoreCase) ||
                term.TrimStart('-').StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            ? GelbooruMaximumOffset / pageSize + 1 : int.MaxValue;
        int sitePage = page % hopPages;
        int skippedPages = page - sitePage;
        if (skippedPages > 0)
        {
            var edge = (searchedQuery, pageSize, skippedPages - 1);
            // The gallery can reopen in the middle of a search, before the previous pages were read.
            if (!_deepPageIds.ContainsKey(edge))
                await SearchCoreAsync(site, query, skippedPages - 1, pageSize, selection, null, cancellationToken).ConfigureAwait(false);
            if (!_deepPageIds.TryGetValue(edge, out var lastId))
                return new NozomiPage([], page + 1, false, null);
            filteredQuery = FormattableString.Invariant($"{filteredQuery} id:<{lastId}").TrimStart();
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("limit", pageSize.ToString(CultureInfo.InvariantCulture)),
            new("tags", filteredQuery)
        };
        string endpoint;
        if (site.Engine == BooruEngine.Dapi)
        {
            endpoint = "index.php";
            parameters.AddRange([new("page", "dapi"), new("s", "post"), new("q", "index"),
                new("json", "1"), new("pid", sitePage.ToString(CultureInfo.InvariantCulture))]);
            if (postId.HasValue)
                parameters.Add(new("id", postId.Value.ToString(CultureInfo.InvariantCulture)));
            if (hasUser)
                parameters.AddRange([new("user_id", site.UserId!), new("api_key", site.ApiKey!)]);
        }
        else
        {
            endpoint = "posts.json";
            parameters.Add(new("page", (page + 1).ToString(CultureInfo.InvariantCulture)));
        }
        string encodedQuery = string.Join("&", parameters.Select(parameter =>
            Uri.EscapeDataString(parameter.Key) + "=" + Uri.EscapeDataString(parameter.Value)));
        var apiBase = isRule34 ? BooruSite.Rule34Api : baseUri;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiBase, endpoint + "?" + encodedQuery));
        request.Headers.Accept.ParseAdd("application/json, application/xml;q=0.9, text/xml;q=0.8");
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        request.Headers.Referrer = baseUri;
        if (site.Engine == BooruEngine.Danbooru && hasUser)
        {
            if (site.UserId!.Contains(':'))
                throw new BooruAuthenticationException();
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(site.UserId + ":" + site.ApiKey)));
        }

        using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new BooruAuthenticationException();
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new InvalidDataException("O site redirecionou a API. Atualize o cadastro com a URL HTTPS oficial de destino.");
        // Danbooru gives up on ordering its largest tags ("1girl order:score"), but orders their last month.
        if (response.StatusCode == HttpStatusCode.InternalServerError && site.Engine == BooruEngine.Danbooru &&
            searchedQuery.Contains("order:score", StringComparison.OrdinalIgnoreCase) &&
            !searchedQuery.Contains("age:", StringComparison.OrdinalIgnoreCase) && _slowOrders.TryAdd(searchedQuery, true))
            return await SearchCoreAsync(site, query, page, pageSize, selection, postId, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var retryAfter = response.Headers.RetryAfter;
            throw new DownloadHttpException($"A API respondeu com HTTP {(int)response.StatusCode}. Tente novamente mais tarde.",
                response.StatusCode, retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow);
        }
        byte[] bytes = await ReadPayloadAsync(response.Content, deadline.Token).ConfigureAwait(false);
        string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        // Safebooru and similar sites send an empty body, not an empty list, when no post matches.
        if (text.Length == 0 && site.Engine == BooruEngine.Dapi)
            return new NozomiPage([], page + 1, false, 0);
        if (text.Length == 0)
            throw new InvalidDataException("O site devolveu uma resposta vazia para a API.");
        // "Too deep! Pull it back some." is the end of what the site shows, not a failure.
        if (text.Length < 300 && text.Contains("too deep", StringComparison.OrdinalIgnoreCase))
            return new NozomiPage([], page + 1, false, null);

        (List<Dictionary<string, string>> Rows, int? Total) result;
        try
        {
            result = text[0] == '<' ? ParseXml(text) : ParseJson(text);
        }
        catch (JsonException)
        {
            ThrowApiFailure(text);
            throw new InvalidDataException("A API devolveu JSON inválido.");
        }
        catch (XmlException)
        {
            ThrowApiFailure(text);
            throw new InvalidDataException("A API devolveu XML inválido ou contém declarações não permitidas.");
        }
        if (result.Rows.Count > pageSize)
            throw new InvalidDataException("O site ignorou o tamanho de página solicitado. Confira o mecanismo configurado.");

        var posts = new List<NozomiPost>(result.Rows.Count);
        var ids = new HashSet<uint>();
        foreach (var row in result.Rows)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (ParsePost(site, baseUri, row) is { } post &&
                (allRatings || (selection & ContentRatings.ToFilter(post.Rating)) != ContentRatingFilter.None) && ids.Add(post.Id))
                posts.Add(post);
        }
        int? total = result.Total;
        if (total is null && response.Headers.TryGetValues("X-Total-Count", out var totals))
            total = ParseCount(totals.FirstOrDefault());
        if (skippedPages > 0 && total is { } remaining)
            total = (int)Math.Min(int.MaxValue, (long)skippedPages * pageSize + remaining);
        bool hasMore = result.Rows.Count > 0 && (total is { } count
            ? (long)(page + 1) * pageSize < count : result.Rows.Count == pageSize);
        if (sitePage == hopPages - 1)
        {
            var rowIds = result.Rows.Select(row => uint.TryParse(row.GetValueOrDefault("id"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var rowId) ? rowId : 0).Where(rowId => rowId > 0).ToArray();
            if (_deepPageIds.Count > 200)
                _deepPageIds.Clear();
            if (rowIds.Length > 0)
                _deepPageIds[(searchedQuery, pageSize, page)] = rowIds.Min();
        }
        return new NozomiPage(posts, page + 1, hasMore, total);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // Request URLs can contain DAPI credentials, so transport diagnostics stay out of user-facing errors.
            throw new HttpRequestException("Não foi possível conectar à API do site. Confira sua conexão e tente novamente.");
        }
    }

    private static async Task<byte[]> ReadPayloadAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength > MaximumPayloadBytes)
            throw new InvalidDataException("A resposta da API excedeu o limite de carregamento.");
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var copy = new MemoryStream();
        byte[] buffer = new byte[32768];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (copy.Length + read > MaximumPayloadBytes)
                throw new InvalidDataException("A resposta da API excedeu o limite de carregamento.");
            copy.Write(buffer, 0, read);
        }
        return copy.ToArray();
    }

    private static (List<Dictionary<string, string>>, int?) ParseJson(string text, string itemName = "post")
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        int? total = null;
        if (root.ValueKind == JsonValueKind.Object)
        {
            string? error = JsonString(root, "message") ?? JsonString(root, "reason") ?? JsonString(root, "error");
            ThrowApiFailure(error);
            if (JsonString(root, "success")?.Equals("false", StringComparison.OrdinalIgnoreCase) == true ||
                JsonString(root, "status")?.Equals("error", StringComparison.OrdinalIgnoreCase) == true ||
                !string.IsNullOrEmpty(JsonString(root, "error")))
                throw new InvalidDataException("O site informou um erro na consulta. Confira as tags e tente novamente.");
            total = ParseCount(JsonString(root, "count"));
            if (root.TryGetProperty("@attributes", out var attributes))
                total ??= ParseCount(JsonString(attributes, "count"));
            if (root.TryGetProperty(itemName, out var posts) || root.TryGetProperty(itemName + "s", out posts))
                root = posts;
            else if (total == 0)
                return ([], 0);
            else
                throw new InvalidDataException("A API não retornou uma lista de posts reconhecida.");
        }
        if (root.ValueKind == JsonValueKind.Null && total == 0)
            return ([], 0);
        if (root.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            throw new InvalidDataException("A API não retornou uma lista de posts reconhecida.");
        var rows = new List<Dictionary<string, string>>();
        var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
        foreach (var post in items)
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            rows.Add(row);
            if (post.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var property in post.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    row[property.Name.Replace('-', '_')] = property.Value.ToString();
            }
            foreach (string field in new[] { "file", "sample", "preview" })
            {
                if (!post.TryGetProperty(field, out var nested) || nested.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (string part in new[] { "url", "width", "height", "ext" })
                {
                    if (JsonString(nested, part) is { } value)
                        row.TryAdd(field + "_" + part, value);
                }
            }
            // e621 nests the parent/child link.
            if (post.TryGetProperty("relationships", out var relationships) && relationships.ValueKind == JsonValueKind.Object)
                foreach (string part in new[] { "parent_id", "has_children" })
                    if (JsonString(relationships, part) is { } value)
                        row.TryAdd("relationships_" + part, value);
            AddVideoPreviewFields(post, row);
            if (post.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                row["tags"] = string.Join(" ", tags.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.String).Select(tag => tag.GetString()));
        }
        return (rows, total);
    }

    private static (List<Dictionary<string, string>>, int?) ParseXml(string text, string itemName = "post")
    {
        using var input = new StringReader(text);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumPayloadBytes
        });
        var root = XDocument.Load(reader).Root ?? throw new InvalidDataException("A API devolveu XML vazio.");
        string? reason = root.Attribute("reason")?.Value ?? root.Attribute("message")?.Value;
        ThrowApiFailure(reason ?? (root.Name.LocalName is "response" or "error" ? root.Value : null));
        if (root.Attribute("success")?.Value.Equals("false", StringComparison.OrdinalIgnoreCase) == true || root.Name.LocalName == "error")
            throw new InvalidDataException("O site informou um erro na consulta. Confira as tags e tente novamente.");
        if (root.Name.LocalName != itemName + "s")
            throw new InvalidDataException("A API não retornou uma lista XML de posts reconhecida.");
        var rows = new List<Dictionary<string, string>>();
        foreach (var post in root.Elements().Where(element => element.Name.LocalName == itemName))
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var attribute in post.Attributes())
                row[attribute.Name.LocalName.Replace('-', '_')] = attribute.Value;
            foreach (var field in post.Elements().Where(field => !field.HasElements))
                row.TryAdd(field.Name.LocalName.Replace('-', '_'), field.Value);
            rows.Add(row);
        }
        return (rows, ParseCount(root.Attribute("count")?.Value));
    }

    private static NozomiPost? ParsePost(BooruSite site, Uri baseUri, Dictionary<string, string> fields)
    {
        string? Value(params string[] names) => names.Select(name => fields.GetValueOrDefault(name))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (!uint.TryParse(Value("id", "post_id"), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) || id == 0)
            return null;
        Uri? file = new[] { "original_url", "file_url", "fileUrl" }
            .Select(name => MediaUri(baseUri, Value(name))).FirstOrDefault(uri => uri is not null);
        Uri? sample = MediaUri(baseUri, Value("sample_url", "large_file_url", "sampleUrl"));
        Uri? thumbnail = MediaUri(baseUri, Value("preview_url", "preview_file_url", "thumbnail_url", "thumb_url", "previewUrl"));
        if (file is null && Value("directory") is { } directory && Value("image") is { } image &&
            directory.All(char.IsAsciiDigit) && Path.GetFileName(image) == image && !image.Contains('\\'))
        {
            file = MediaUri(baseUri, "images/" + directory + "/" + Uri.EscapeDataString(image));
            thumbnail ??= MediaUri(baseUri, "thumbnails/" + directory + "/thumbnail_" +
                Uri.EscapeDataString(Path.GetFileNameWithoutExtension(image)) + ".jpg");
        }
        bool hasOriginal = file is not null;
        file ??= sample ?? thumbnail;
        if (file is null)
            return null;
        string extension = Path.GetExtension(file.AbsolutePath).TrimStart('.').ToLowerInvariant();
        if (extension is not ("jpg" or "jpeg" or "png" or "gif" or "webp" or "avif" or "bmp" or
            "webm" or "mp4" or "m4v" or "mov" or "mkv" or "ogv" or "avi"))
            extension = (hasOriginal ? Value("file_ext", "file_extension", "ext") : null)?.ToLowerInvariant() ?? extension;
        bool video = extension is "webm" or "mp4" or "m4v" or "mov" or "mkv" or "ogv" or "avi";
        if (!video && extension is not ("jpg" or "jpeg" or "png" or "gif" or "webp" or "avif" or "bmp"))
            return null;
        thumbnail ??= sample ?? file;
        Uri preview = video ? thumbnail : sample ?? file;
        int width = ParseCount(Value("width", "image_width", "file_width")) ?? 0;
        int height = ParseCount(Value("height", "image_height", "file_height")) ?? 0;
        string[] tags = (Value("tags", "tag_string") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        var categories = new Dictionary<string, TagCategory>(StringComparer.Ordinal);
        foreach (var (suffix, category) in new[] { ("general", TagCategory.General), ("artist", TagCategory.Artist),
                     ("copyright", TagCategory.Copyright), ("character", TagCategory.Character), ("meta", TagCategory.Metadata) })
        {
            foreach (string tag in (Value("tag_string_" + suffix) ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                categories[tag] = category;
        }
        tags = tags.Concat(categories.Keys).Distinct(StringComparer.Ordinal).ToArray();
        var hash = hasOriginal ? ParseFileHash(Value("md5", "hash")) : null;
        bool reportedHash = site.BaseUri.IdnHost is "rule34.xxx" or "www.rule34.xxx" or "api.rule34.xxx";
        var media = new NozomiMedia(thumbnail, preview, file, video, width, height, extension)
        {
            HasOriginal = hasOriginal,
            FileHash = reportedHash ? null : hash,
            ReportedFileHash = reportedHash ? hash : null,
            FileSize = hasOriginal && long.TryParse(Value("file_size"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var size) && size > 0 ? size : null,
            DurationSeconds = video && double.TryParse(Value("duration"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var duration) && double.IsFinite(duration) && duration > 0 ? duration : null,
            VideoPreview = video ? ParseVideoPreview(baseUri, fields) : null
        };
        return new NozomiPost(id, [media], tags)
        {
            SiteId = site.Id,
            FamilyId = ParseFamily(id, Value("parent_id", "relationships_parent_id"),
                Value("has_children", "relationships_has_children")),
            OriginalSource = Value("source"),
            TagCategories = categories,
            Rating = ContentRatings.Parse(site, Value("rating")),
            SourcePage = new Uri(baseUri, site.Engine == BooruEngine.Dapi
                ? $"index.php?page=post&s=view&id={id}" : $"posts/{id}")
        };
    }

    internal static uint? ParseFamily(uint id, string? parent, string? hasChildren) =>
        uint.TryParse(parent, NumberStyles.None, CultureInfo.InvariantCulture, out var parentId) && parentId > 0
            ? parentId
            : hasChildren is not null && (hasChildren.Equals("true", StringComparison.OrdinalIgnoreCase) || hasChildren == "1")
                ? id : null;

    private static string? ParseFileHash(string? hash) =>
        hash is { Length: 32 } && hash.All(char.IsAsciiHexDigit) ? hash.ToLowerInvariant() : null;

    private static Uri? MediaUri(Uri baseUri, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(baseUri, WebUtility.HtmlDecode(value.Trim()), out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return null;
        if (uri.Scheme == Uri.UriSchemeHttp)
            uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;
        return uri;
    }

    private static VideoPreview? ParseVideoPreview(Uri baseUri, Dictionary<string, string> fields)
    {
        var address = MediaUri(baseUri, fields.GetValueOrDefault("video_preview_url") ?? fields.GetValueOrDefault("sample_url"));
        int width = ParseCount(fields.GetValueOrDefault("video_preview_width") ?? fields.GetValueOrDefault("sample_width")) ?? 0;
        int height = ParseCount(fields.GetValueOrDefault("video_preview_height") ?? fields.GetValueOrDefault("sample_height")) ?? 0;
        return address is not null && IsVideoAddress(address.AbsolutePath) && width > 0 && height > 0 &&
            !Media.VideoPlaybackSize.NeedsReduction(width, height) ? new VideoPreview(address, width, height) : null;
    }

    private static bool IsVideoAddress(string address) =>
        Path.GetExtension(address.Split('?')[0]).ToLowerInvariant() is ".mp4" or ".webm" or ".m4v" or ".mov";

    private static void AddVideoPreviewFields(JsonElement post, Dictionary<string, string> row)
    {
        long bestArea = 0;
        bool bestIsLight = false;
        // Up to 720p starts sooner; the original stays one tap away.
        static bool IsLight(int width, int height) => Math.Max(width, height) <= 1280 && Math.Min(width, height) <= 720;
        void Consider(JsonElement variant)
        {
            int width = ParseCount(JsonString(variant, "width")) ?? 0;
            int height = ParseCount(JsonString(variant, "height")) ?? 0;
            if (width <= 0 || height <= 0 || Media.VideoPlaybackSize.NeedsReduction(width, height)) return;
            var address = JsonString(variant, "url");
            if (variant.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array)
                address = urls.EnumerateArray().Where(url => url.ValueKind == JsonValueKind.String)
                    .Select(url => url.GetString()).FirstOrDefault(url => url is not null && IsVideoAddress(url));
            if (address is null || !IsVideoAddress(address)) return;
            bool light = IsLight(width, height);
            if (light == bestIsLight ? (long)width * height <= bestArea : bestIsLight) return;
            bestIsLight = light;
            bestArea = (long)width * height;
            row["video_preview_url"] = address;
            row["video_preview_width"] = width.ToString(CultureInfo.InvariantCulture);
            row["video_preview_height"] = height.ToString(CultureInfo.InvariantCulture);
        }

        if (post.TryGetProperty("sample", out var sample) && sample.ValueKind == JsonValueKind.Object)
        {
            Consider(sample);
            if (sample.TryGetProperty("alternates", out var alternatives) && alternatives.ValueKind == JsonValueKind.Object)
                foreach (var alternative in alternatives.EnumerateObject())
                    if (alternative.Value.ValueKind == JsonValueKind.Object) Consider(alternative.Value);
        }
        // Current e621 format: files.video.variants (other codecs) and files.video.samples (smaller sizes).
        if (post.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Object &&
            files.TryGetProperty("video", out var video) && video.ValueKind == JsonValueKind.Object)
            foreach (var group in new[] { "samples", "variants" })
                if (video.TryGetProperty(group, out var copies) && copies.ValueKind == JsonValueKind.Object)
                    foreach (var copy in copies.EnumerateObject())
                        if (copy.Value.ValueKind == JsonValueKind.Object) Consider(copy.Value);
        if (post.TryGetProperty("media_asset", out var asset) && asset.ValueKind == JsonValueKind.Object &&
            asset.TryGetProperty("variants", out var variants) && variants.ValueKind == JsonValueKind.Array)
            foreach (var variant in variants.EnumerateArray())
                if (variant.ValueKind == JsonValueKind.Object) Consider(variant);
    }

    private static string? JsonString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? value.ToString() : null;

    private static int? ParseCount(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count >= 0 ? count : null;

    private static void ThrowApiFailure(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return;
        string text = message.ToLowerInvariant();
        if (text.Contains("api_key") || text.Contains("api key") || text.Contains("unauthoriz") ||
            text.Contains("authenticat") || text.Contains("login required") || text.Contains("user_id") || text.Contains("access denied"))
            throw new BooruAuthenticationException();
    }
}
