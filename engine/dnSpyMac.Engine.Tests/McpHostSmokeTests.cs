using System.Net;
using System.Net.Http;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// The MCP host comes up on loopback with a token, and the token is enforced. Deterministic — no agent, no
/// fixture; just proves McpServer binds, gates on the bearer token, and tears down.
public class McpHostSmokeTests
{
    [Fact]
    public async Task Host_binds_loopback_enforces_token_and_stops()
    {
        var api = new RpcApi(new Workspace());
        var server = new McpServer();
        try
        {
            await server.StartAsync(api, port: 0);
            Assert.True(server.IsRunning);
            Assert.NotNull(server.Url);
            Assert.StartsWith("http://127.0.0.1:", server.Url);
            Assert.False(string.IsNullOrEmpty(server.Token));

            using var http = new HttpClient();
            var unauth = await http.GetAsync(server.Url);
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // Positive path: the SAME endpoint WITH the token must clear the gate — i.e. NOT 401. (A GET to /mcp
            // may return 400/405/406 since MCP wants POST/SSE — fine; the point is the token is accepted, so a
            // mutation that 401s every request can't leave this test green.)
            using var authed = new HttpClient();
            authed.DefaultRequestHeaders.Add("Authorization", $"Bearer {server.Token}");
            var ok = await authed.GetAsync(server.Url);
            Assert.NotEqual(HttpStatusCode.Unauthorized, ok.StatusCode);
        }
        finally { await server.StopAsync(); }
        Assert.False(server.IsRunning);
        Assert.Null(server.Url);
    }
}
