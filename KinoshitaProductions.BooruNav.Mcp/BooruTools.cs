using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using ModelContextProtocol;

namespace KinoshitaProductions.BooruNav.Mcp;

/// <summary>Runs the app's own search and download code against the app's saved settings.</summary>
internal sealed class BooruTools(TimeSpan? downloadLimit = null)
{
    private const int MaximumFiles = 100;
    private const int MaximumScanned = 2000;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string Data = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav");
    private static readonly string FolderSettings = Path.Combine(Data, "download-folder.txt");

    private readonly NozomiClient _nozomi = new();
    private readonly RemoteBooruClient _remote = new(App.CreateHttpClient(DecompressionMethods.All,
        allowRedirects: false, useCookies: false));
    private readonly BooruTagClient _tags = new(App.CreateHttpClient(DecompressionMethods.All, allowRedirects: false));
    private readonly MediaDownloader _downloader = new(App.CreateHttpClient(DecompressionMethods.None,
        mediaBooruClient: new RemoteBooruClient(App.CreateHttpClient(DecompressionMethods.All, allowRedirects: false, useCookies: false))));
    private readonly BooruCatalogStore _catalog = new(Path.Combine(Data, "boorus.json"));
    private readonly TagBlockStore _blocks = new(Path.Combine(Data, "blocked-tags.json"));
    private readonly DownloadHistoryStore _history = new(Path.Combine(Data, "download-history.json"));
    private readonly SemaphoreSlim _downloads = new(1, 1);

    [Description("Lista os sites cadastrados no BooruLuma e a classificação visível em cada um.")]
    public Task<string> ListSites(CancellationToken token) => Run(async () =>
    {
        var (sites, selected) = await SitesAsync(token);
        return sites.Select(site => new
        {
            site.Name, Url = site.Id, Selected = site.Id == selected,
            Ratings = ContentRatings.GetSelection(site).ToString()
        });
    });

    [Description("Sugere tags existentes no site, tolerando erro de digitação, com a quantidade de posts.")]
    public Task<string> SuggestTags([Description("Começo ou aproximação da tag")] string text,
        [Description("Nome do site; vazio usa o selecionado no app")] string? site = null,
        CancellationToken token = default) => Run(async () =>
        (await _tags.SuggestAsync(await SiteAsync(site, token), text, token))
            .Select(tag => new { tag.Name, tag.Count, tag.Alias }));

    [Description("Pesquisa posts por tags e devolve metadados, sem baixar. Se nada for achado, corrige a tag mais parecida.")]
    public Task<string> SearchPosts([Description("Tags separadas por espaço")] string tags,
        [Description("Nome do site; vazio usa o selecionado no app")] string? site = null,
        [Description("Valor de nextCursor da resposta anterior; 0 é o começo")] int cursor = 0,
        CancellationToken token = default) => Run(async () =>
    {
        var source = await SiteAsync(site, token);
        var blocks = await _blocks.LoadAsync(token);
        var retry = new DownloadRetry();
        var page = await retry.ExecuteAsync(next => FetchAsync(source, tags, cursor, next), token);
        string? corrected = null;
        if (page.Posts.Count == 0 && !page.HasMore && cursor == 0 &&
            (corrected = await _tags.CorrectQueryAsync(source, tags, token)) is not null)
            page = await retry.ExecuteAsync(next => FetchAsync(source, corrected, 0, next), token);
        var visible = page.Posts.Where(post => !blocks.IsBlocked(post)).ToArray();
        return new
        {
            Site = source.Name, CorrectedTags = corrected, page.TotalCount,
            HiddenByBlockedTags = page.Posts.Count - visible.Length,
            NextCursor = page.HasMore ? page.NextOffset : (int?)null,
            Posts = visible.Select(post => new
            {
                post.Id, Page = post.PostUrl, post.Title, Rating = post.Rating.ToString(), Files = post.MediaItems.Count,
                post.IsVideo, post.Width, post.Height, Tags = post.Tags.Take(25)
            })
        };
    });

    [Description("Baixa os originais dos posts indicados para a pasta de downloads do app. Pula os que já existem.")]
    public Task<string> DownloadPosts([Description("IDs devolvidos por search_posts, no máximo 100")] uint[] ids,
        [Description("Site dos IDs; vazio usa o selecionado no app")] string? site = null,
        CancellationToken token = default) => Run(async () =>
    {
        if (ids.Length is 0 or > MaximumFiles)
            throw new McpException($"Informe de 1 a {MaximumFiles} IDs.");
        var source = await SiteAsync(site, token);
        var missing = new List<uint>();
        var result = await DownloadAsync(source, (_, retry, next) => ById(source, ids, missing, retry, next), token);
        return new { result.Folder, result.Saved, result.Skipped, result.Failed, result.StoppedByTime, NotFound = missing, result.Files };
    });

    [Description("Baixa os primeiros arquivos ainda não baixados de uma pesquisa para a pasta de downloads do app.")]
    public Task<string> DownloadSearch([Description("Tags separadas por espaço")] string tags,
        [Description("Quantidade máxima de arquivos, de 1 a 100")] int count = 10,
        [Description("Nome do site; vazio usa o selecionado no app")] string? site = null,
        CancellationToken token = default) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(tags)) throw new McpException("Informe ao menos uma tag.");
        if (count is < 1 or > MaximumFiles) throw new McpException($"A quantidade vai de 1 a {MaximumFiles}.");
        var source = await SiteAsync(site, token);
        return await DownloadAsync(source, (files, retry, next) => FromSearch(source, tags.Trim(), count, files, retry, next), token);
    });

    [Description("Mostra a pasta de downloads atual e o histórico recente do app.")]
    public Task<string> GetDownloads(CancellationToken token) => Run(async () => new
    {
        Folder = DownloadFolder.Read(FolderSettings),
        History = (await _history.ReadAsync()).Take(20).Select(entry => new
        {
            entry.CompletedAt, entry.Source, entry.FileName, Outcome = entry.Outcome.ToString(),
            entry.Saved, entry.Skipped, entry.Failed, entry.RecentFiles
        })
    });

    [Description("Troca a pasta de downloads do app e deste MCP. Cria a pasta se faltar; não move arquivos antigos.")]
    public Task<string> SetDownloadFolder([Description("Caminho completo, por exemplo E:\\Downloads\\BooruLuma")] string path) => Run(() =>
    {
        if (!Path.IsPathFullyQualified(path)) throw new McpException("Informe o caminho completo da pasta.");
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        DownloadFolder.Write(FolderSettings, folder);
        return Task.FromResult(new { Folder = folder });
    });

    internal async IAsyncEnumerable<BulkMediaItem> FromSearch(BooruSite site, string tags, int count,
        DownloadFolderFiles files, DownloadRetry retry, [EnumeratorCancellation] CancellationToken token)
    {
        var blocks = await _blocks.LoadAsync(token);
        var items = BulkMediaDownload.FromSearch((cursor, next) => FetchAsync(site, tags, cursor, next, download: true), token, retry,
            (post, next) => AlbumAsync(site, post, next));
        await foreach (var item in Pick(items, count, item =>
            !blocks.IsBlocked(item.Post) && !files.Contains(item.Post, item.Media, item.MediaNumber)))
            yield return item;
    }

    internal static async IAsyncEnumerable<BulkMediaItem> Pick(IAsyncEnumerable<BulkMediaItem> items, int count,
        Func<BulkMediaItem, bool> accept)
    {
        // shortcut: stops after MaximumScanned files, raise it if long searches run out of new files.
        var scanned = 0;
        await foreach (var item in items)
        {
            if (accept(item))
            {
                yield return item;
                if (--count == 0) yield break;
            }
            if (++scanned == MaximumScanned) yield break;
        }
    }

    private async IAsyncEnumerable<BulkMediaItem> ById(BooruSite site, uint[] ids, List<uint> missing,
        DownloadRetry retry, [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var id in ids.Distinct())
        {
            var post = id == 0 ? null : await retry.ExecuteAsync(next => PostAsync(site, id, next), token);
            if (post is null) missing.Add(id);
            else
                await foreach (var item in BulkMediaDownload.FromPosts([post], token, (album, next) => AlbumAsync(site, album, next)))
                    yield return item;
        }
    }

    private async Task<DownloadResult> DownloadAsync(BooruSite site,
        Func<DownloadFolderFiles, DownloadRetry, CancellationToken, IAsyncEnumerable<BulkMediaItem>> items, CancellationToken token)
    {
        await _downloads.WaitAsync(token);
        try
        {
            var root = DownloadFolder.Read(FolderSettings);
            Directory.CreateDirectory(root);
            var files = await DownloadFolderFiles.ReadLocalAsync(root, token);
            var blocks = await _blocks.LoadAsync(token);
            var saved = new List<string>();
            var retry = new DownloadRetry();
            var started = Stopwatch.GetTimestamp();
            var stopped = false;
            async IAsyncEnumerable<BulkMediaItem> UntilLimit(IAsyncEnumerable<BulkMediaItem> source)
            {
                await foreach (var item in source)
                {
                    if (stopped = Stopwatch.GetElapsedTime(started) > downloadLimit) yield break;
                    yield return item;
                }
            }
            var counts = await BulkMediaDownload.RunAsync(UntilLimit(items(files, retry, token)), async (item, next) =>
            {
                if (blocks.IsBlocked(item.Post) || files.Contains(item.Post, item.Media, item.MediaNumber))
                    return BulkDownloadOutcome.Skipped;
                var media = await OriginalAsync(site, item, next);
                var name = DownloadFileNames.Canonical(item.Post, media, item.MediaNumber);
                var folder = DownloadFileNames.AlbumFolder(item.Post) is { } album ? Path.Combine(root, album) : root;
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, name);
                try { await _downloader.DownloadAsync(media.MediaUrl, path, cancellationToken: next, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { return BulkDownloadOutcome.Skipped; }
                files.Add(name);
                lock (saved) saved.Add(path);
                return BulkDownloadOutcome.Saved;
            }, null, token, retry);
            if (counts != default)
                await _history.AppendAsync(new DownloadHistoryEntry(DateTimeOffset.UtcNow, site.Name,
                    saved.Count == 1 ? Path.GetFileName(saved[0]) : null, saved.Count != 1,
                    counts.Saved > 0 ? DownloadHistoryOutcome.Succeeded :
                    counts.Failed > 0 ? DownloadHistoryOutcome.Failed : DownloadHistoryOutcome.Skipped,
                    counts.Saved, counts.Skipped, counts.Failed) { RecentFiles = saved.Select(Path.GetFileName).ToArray()! });
            return new(root, counts.Saved, counts.Skipped, counts.Failed, stopped, saved);
        }
        finally { _downloads.Release(); }
    }

    private async Task<NozomiMedia> OriginalAsync(BooruSite site, BulkMediaItem item, CancellationToken token)
    {
        if (item.Media.HasOriginal == true) return item.Media;
        var fresh = item.Media.HasOriginal is null ? await PostAsync(site, item.Post.Id, token) : null;
        return fresh?.MediaItems.FirstOrDefault(media => media.HasOriginal == true && media.MediaUrl == item.Media.MediaUrl)
            ?? throw new InvalidDataException("O site não forneceu o arquivo original.");
    }

    private Task<NozomiPage> FetchAsync(BooruSite site, string tags, int cursor, CancellationToken token, bool download = false) =>
        site.Engine != BooruEngine.Nozomi
            ? _remote.SearchAsync(site, tags, cursor, download ? 60 : 30, ContentRatings.GetSelection(site), token)
            : download ? _nozomi.SearchForDownloadAsync(tags, cursor, 48, token) : _nozomi.SearchAsync(tags, cursor, 30, token);

    private Task<NozomiPost?> PostAsync(BooruSite site, uint id, CancellationToken token) =>
        site.Engine == BooruEngine.Nozomi ? _nozomi.GetPostAsync(id, token) : _remote.GetPostAsync(site, id, token);

    private async Task<NozomiPost> AlbumAsync(BooruSite site, NozomiPost post, CancellationToken token) =>
        await PostAsync(site, post.Id, token) is { NeedsAlbumDetails: false } album ? album
            : throw new InvalidDataException("A fonte não retornou as páginas do álbum.");

    private async Task<(IReadOnlyList<BooruSite> Sites, string? Selected)> SitesAsync(CancellationToken token)
    {
        var state = await _catalog.LoadAsync(token);
        return ([.. BooruSite.Defaults.Where(site => state.SavedSites.All(saved => saved.Id != site.Id)), .. state.SavedSites],
            state.SelectedId ?? BooruSite.Defaults[0].Id);
    }

    private async Task<BooruSite> SiteAsync(string? name, CancellationToken token)
    {
        var (sites, selected) = await SitesAsync(token);
        var site = string.IsNullOrWhiteSpace(name) ? sites.FirstOrDefault(site => site.Id == selected) ?? sites[0]
            : Find(sites, name) ?? throw new McpException(
                $"Site \"{name}\" não está cadastrado no app. Disponíveis: {string.Join(", ", sites.Select(site => site.Name))}.");
        return ContentRatings.GetSelection(site) != ContentRatingFilter.None ? site
            : throw new McpException($"Todas as classificações de {site.Name} estão desligadas no app.");
    }

    internal static BooruSite? Find(IReadOnlyList<BooruSite> sites, string name)
    {
        name = name.Trim();
        return sites.FirstOrDefault(site => site.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || site.Id == name) ??
            sites.FirstOrDefault(site => site.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> Run<T>(Func<Task<T>> action)
    {
        try { return JsonSerializer.Serialize(await action(), Json); }
        // The SDK hides other exception messages from the client.
        catch (Exception error) when (error is not (McpException or OperationCanceledException))
        {
            throw new McpException(error.Message, error);
        }
    }

    private sealed record DownloadResult(string Folder, int Saved, int Skipped, int Failed, bool StoppedByTime, IReadOnlyList<string> Files);
}
