using KinoshitaProductions.BooruNav.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

const string Instructions = "Pesquisa e baixa posts com os sites, filtros de classificação e tags bloqueadas do app BooruLuma, " +
    "salvando no computador do usuário. Tags usam sublinhado (hatsune_miku); use suggest_tags em caso de dúvida. " +
    "Se um download voltar com StoppedByTime, repita a chamada: os arquivos já salvos são pulados.";
var info = new Implementation { Name = "booruluma", Version = "1.1.0" };

if (args is ["--http", var port])
{
    await HttpHost.Create(int.Parse(port), Environment.GetEnvironmentVariable("BOORULUMA_MCP_TOKEN"), info, Instructions).RunAsync();
    return;
}

// stdout belongs to the protocol; never write anything else to it.
var tools = new BooruTools();
var options = new McpServerOptions
{
    ServerInfo = info,
    ServerInstructions = Instructions,
    ToolCollection = [.. ToolList.Create(tools), ToolList.SetDownloadFolder(tools)]
};
await using var server = McpServer.Create(new StdioServerTransport("booruluma"), options);
await server.RunAsync();
