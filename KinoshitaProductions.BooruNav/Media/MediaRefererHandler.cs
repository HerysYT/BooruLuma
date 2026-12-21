using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;

namespace KinoshitaProductions.BooruNav.Media;

public sealed class MediaRefererHandler(HttpMessageHandler inner, RemoteBooruClient? remote = null) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri)
        {
            request.Headers.Referrer ??= For(uri);
            if (remote is not null && RemoteBooruClient.IsHitomiMedia(uri))
                request.RequestUri = await remote.RefreshHitomiMediaUriAsync(uri, cancellationToken).ConfigureAwait(false);
        }
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public static Uri For(Uri uri)
    {
        if (RemoteBooruClient.IsHitomiMedia(uri))
            return BooruSite.Hitomi.BaseUri;
        if (uri.Host.EndsWith(".pximg.net", StringComparison.OrdinalIgnoreCase))
            return BooruSite.Pixiv.BaseUri;
        if (uri.Host == "rule34.xxx" || uri.Host.EndsWith(".rule34.xxx", StringComparison.OrdinalIgnoreCase))
            return BooruSite.Rule34.BaseUri;
        if (uri.Host.EndsWith(".nhentai.net", StringComparison.OrdinalIgnoreCase))
            return BooruSite.Nhentai.BaseUri;
        if (uri.Host.EndsWith(".gold-usergeneratedcontent.net", StringComparison.OrdinalIgnoreCase))
            return new Uri("https://nozomi.la/");
        if (uri.Host.EndsWith(".gelbooru.com", StringComparison.OrdinalIgnoreCase))
            return new Uri("https://gelbooru.com/");
        if (uri.Host.EndsWith(".safebooru.org", StringComparison.OrdinalIgnoreCase))
            return new Uri("https://safebooru.org/");
        if (uri.Host.EndsWith(".donmai.us", StringComparison.OrdinalIgnoreCase))
            return new Uri("https://danbooru.donmai.us/");
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + '/');
    }
}
