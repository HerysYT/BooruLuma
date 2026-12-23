using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace KinoshitaProductions.BooruNav.Mcp;

/// <summary>Serves the tools on loopback for a tunnel. Every request needs the bearer token.</summary>
internal static class HttpHost
{
    private const int MinimumTokenLength = 32;
    // Tunnels drop requests that stay silent for about 100 seconds.
    private static readonly TimeSpan DownloadLimit = TimeSpan.FromSeconds(50);

    public static WebApplication Create(int port, string? token, Implementation info, string instructions)
    {
        if (token is null || token.Length < MinimumTokenLength)
            throw new InvalidOperationException($"BOORULUMA_MCP_TOKEN precisa ter ao menos {MinimumTokenLength} caracteres.");
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + token));

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenLocalhost(port);
            kestrel.Limits.MaxRequestBodySize = 256 * 1024;
        });
        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = info;
            options.ServerInstructions = instructions;
        }).WithHttpTransport(options => options.Stateless = true).WithTools(ToolList.Create(new BooruTools(DownloadLimit)));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var received = SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()));
            if (CryptographicOperations.FixedTimeEquals(received, expected)) await next(context);
            else context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        });
        app.MapMcp("/mcp");
        return app;
    }
}
