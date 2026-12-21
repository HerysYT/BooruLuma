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
using System.Xml;
using System.Xml.Linq;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed record BooruApiDetection(BooruEngine Engine, bool RequiresCredentials);

public sealed partial class RemoteBooruClient
{
    public async Task<BooruApiDetection?> DetectApiAsync(Uri address, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || !BooruSite.TryParseBaseUri(address.AbsoluteUri, out var baseUri))
            throw new ArgumentException("Use a valid HTTPS booru address.", nameof(address));
        token.ThrowIfCancellationRequested();
        var known = BooruSite.KnownFor(baseUri);
        if (known == BooruSite.Rule34)
            return new BooruApiDetection(BooruEngine.Dapi, true);
        if (known?.Engine is BooruEngine.Nozomi or BooruEngine.Hitomi or BooruEngine.Pixiv or BooruEngine.Nhentai or BooruEngine.E621 or BooruEngine.Moebooru)
            return new BooruApiDetection(known.Engine, false);

        var engines = baseUri.Host.EndsWith(".donmai.us", StringComparison.OrdinalIgnoreCase)
            ? new[] { BooruEngine.Danbooru, BooruEngine.Dapi }
            : new[] { BooruEngine.Dapi, BooruEngine.Danbooru };
        BooruApiDetection? protectedApi = null;
        HttpRequestException? connectionError = null;
        foreach (var engine in engines)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var result = await ProbeApiAsync(baseUri, engine, deadline.Token).ConfigureAwait(false);
                if (result is { RequiresCredentials: false })
                    return result;
                protectedApi ??= result;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                connectionError = new HttpRequestException("The booru API did not respond in time.");
            }
            catch (HttpRequestException error)
            {
                connectionError = error;
            }
            catch (InvalidDataException)
            {
                // A non-API route can return a large page; the other supported endpoint may still work.
            }
        }
        token.ThrowIfCancellationRequested();
        if (protectedApi is not null)
            return protectedApi;
        if (connectionError is not null)
            throw connectionError;
        return null;
    }

    private async Task<BooruApiDetection?> ProbeApiAsync(Uri baseUri, BooruEngine engine, CancellationToken token)
    {
        var endpoint = engine == BooruEngine.Dapi
            ? "index.php?page=dapi&s=post&q=index&json=1&limit=1&pid=0"
            : "posts.json?limit=1&page=1";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, endpoint));
        request.Headers.Accept.ParseAdd("application/json, application/xml;q=0.9, text/xml;q=0.8");
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        request.Headers.Referrer = baseUri;
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400 ||
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            return null;
        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("The booru API is temporarily unavailable.", null, response.StatusCode);
        string body = Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, token).ConfigureAwait(false))
            .TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (body.Length == 0)
            return response.StatusCode == HttpStatusCode.Unauthorized &&
                response.Headers.WwwAuthenticate.Count > 0 &&
                response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml")
                ? new BooruApiDetection(engine, true) : null;
        try
        {
            string? message;
            if (body[0] == '<')
            {
                using var input = new StringReader(body);
                using var reader = XmlReader.Create(input, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = MaximumPayloadBytes
                });
                var root = XDocument.Load(reader).Root;
                if (root is null || root.Name.LocalName is not ("posts" or "response" or "error"))
                    return null;
                message = root.Attribute("reason")?.Value ?? root.Attribute("message")?.Value ??
                    (root.Name.LocalName is "response" or "error" ? root.Value : null);
            }
            else
            {
                using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
                var root = document.RootElement;
                message = root.ValueKind == JsonValueKind.Object
                    ? JsonString(root, "message") ?? JsonString(root, "reason") ?? JsonString(root, "error") : null;
            }
            if (IndicatesApiAuthentication(message))
                return new BooruApiDetection(engine, true);
            if (!response.IsSuccessStatusCode)
                return null;

            var (rows, _) = body[0] == '<' ? ParseXml(body) : ParseJson(body);
            // A generic JSON page must not be mistaken for a booru just because it contains an ID.
            if (rows.Count > 1 || rows.Any(row =>
                !uint.TryParse(row.GetValueOrDefault("id") ?? row.GetValueOrDefault("post_id"),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id == 0 || !row.Keys.Any(field => field is "file_url" or "original_url" or "preview_url" or
                    "sample_url" or "tag_string" or "tags" or "rating" or "image")))
                return null;
            return new BooruApiDetection(engine, false);
        }
        catch (Exception error) when (error is JsonException or XmlException or InvalidDataException or BooruAuthenticationException)
        {
            return null;
        }
    }

    private static bool IndicatesApiAuthentication(string? message) => message is not null &&
        (message.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("api key", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("not authorized", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("must be logged in", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("login required", StringComparison.OrdinalIgnoreCase));
}
