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
/// SDK's Streamable-HTTP transport exposing McpTools over the SHARED RpcApi. Start is idempotent AND concurrency-safe
/// (serialized by _lifecycleLock). A fresh WebApplication (and fresh token) per start; Stop fully disposes it. On a
/// bind failure the half-built host is disposed and _state stays null — so Start never leaks a WebApplication / DI
/// container / half-open socket, and the caller can turn the failure into McpStartResult(Ok:false). The running
/// {app, url, token} live in ONE volatile record reference so a status read can never tear (see Current).
public sealed class McpServer
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);   // serialize Start/Stop so idempotency is race-free
    private sealed record HostState(WebApplication App, string Url, string Token);
    private volatile HostState? _state;
    public bool IsRunning => _state is not null;
    public string? Url => _state?.Url;
    public string? Token => _state?.Token;
    /// Atomic snapshot for status/start reads — ONE volatile read, so a caller never sees a torn {running, null-url}.
    public (string Url, string Token)? Current { get { var s = _state; return s is null ? null : (s.Url, s.Token); } }

    public async Task StartAsync(RpcApi api, int port)
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_state is not null) return;   // idempotent — a second start keeps the already-running instance

            string token = ToBase64Url(RandomNumberGenerator.GetBytes(32));
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();                                   // no request logging (would leak the token/paths)
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));   // loopback ONLY; 0 = OS-assigned
            builder.Services.AddSingleton(api);                                 // McpTools' ctor gets the SHARED RpcApi
            builder.Services.AddMcpServer().WithHttpTransport().WithTools<McpTools>();

            var app = builder.Build();
            try
            {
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
                // Derive Url from the REAL bound address (host included), never a literal — so Url can't lie: a
                // non-loopback bind would surface here and fail the smoke test's loopback assertion.
                var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
                var url = addresses.First().TrimEnd('/') + "/mcp";
                _state = new HostState(app, url, token);   // single atomic publish of {app, url, token}
            }
            catch
            {
                await app.DisposeAsync();   // bind failure (e.g. a busy fixed port): don't leak app / DI container / socket
                throw;                      // _state stays null; the caller still sees the failure
            }
        }
        finally { _lifecycleLock.Release(); }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            var s = _state;
            _state = null;   // publish "not running" as one atomic flip BEFORE teardown; status readers never tear
            if (s is not null) { try { await s.App.StopAsync(); } catch { } await s.App.DisposeAsync(); }
        }
        finally { _lifecycleLock.Release(); }
    }

    private static string ToBase64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
