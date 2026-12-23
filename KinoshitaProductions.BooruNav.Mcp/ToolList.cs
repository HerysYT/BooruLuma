using ModelContextProtocol.Server;

namespace KinoshitaProductions.BooruNav.Mcp;

internal static class ToolList
{
    public static McpServerTool[] Create(BooruTools tools) =>
    [
        McpServerTool.Create(tools.ListSites, Named("list_sites", readOnly: true)),
        McpServerTool.Create(tools.SuggestTags, Named("suggest_tags", readOnly: true)),
        McpServerTool.Create(tools.SearchPosts, Named("search_posts", readOnly: true)),
        McpServerTool.Create(tools.DownloadPosts, Named("download_posts")),
        McpServerTool.Create(tools.DownloadSearch, Named("download_search")),
        McpServerTool.Create(tools.GetDownloads, Named("get_downloads", readOnly: true))
    ];

    /// <summary>Local clients only: a remote caller must not choose where files are written.</summary>
    public static McpServerTool SetDownloadFolder(BooruTools tools) =>
        McpServerTool.Create(tools.SetDownloadFolder, Named("set_download_folder"));

    private static McpServerToolCreateOptions Named(string name, bool readOnly = false) =>
        new() { Name = name, ReadOnly = readOnly, Destructive = false };
}
