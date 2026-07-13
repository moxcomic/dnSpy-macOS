using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DnSpyMac.Engine;

/// Owns the on-demand MCP HTTP host: Kestrel bound to loopback, a bearer-token gate, and the ModelContextProtocol
/// SDK's Streamable-HTTP transport exposing McpTools over the SHARED RpcApi. Start is idempotent. A fresh
/// WebApplication (and fresh token) per start; Stop fully disposes it. Never throws out of Start on a bind failure
/// in a way that crashes the engine — the caller turns it into McpStartResult(Ok:false).
public sealed class McpServer
{
    private WebApplication? _app;
    public string? Url { get; private set; }
    public string? Token { get; private set; }
    public bool IsRunning => _app is not null;

    public async Task StartAsync(RpcApi api, int port)
    {
        if (_app is not null) return;   // idempotent — a second start returns the running instance

        string token = ToBase64Url(RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();                                   // no request logging (would leak the token/paths)
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));   // loopback ONLY; 0 = OS-assigned
        builder.Services.AddSingleton(api);                                 // McpTools' ctor gets the SHARED RpcApi
        builder.Services.AddMcpServer().WithHttpTransport().WithTools<McpTools>();

        var app = builder.Build();
        // Bearer-token gate in front of everything. The client sends Authorization: Bearer <token> on every request.
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers.Authorization.ToString() != $"Bearer {token}")
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            await next();
        });
        app.MapMcp("/mcp");

        await app.StartAsync();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        int bound = new Uri(addresses.First()).Port;
        Url = $"http://127.0.0.1:{bound}/mcp";
        Token = token;
        _app = app;
    }

    public async Task StopAsync()
    {
        var app = _app;
        _app = null; Url = null; Token = null;
        if (app is not null)
        {
            try { await app.StopAsync(); } catch { }
            await app.DisposeAsync();
        }
    }

    private static string ToBase64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
