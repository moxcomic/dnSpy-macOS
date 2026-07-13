using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// The control plane: mcp/start returns a usable {url, token, tools}, mcp/status reflects it, start is idempotent
/// (same url), and mcp/stop closes it. Deterministic — no HTTP client here (a later task does the wire round-trip).
public class McpControlRpcTests
{
    [Fact]
    public async Task Start_status_stop_lifecycle_is_idempotent()
    {
        var api = new RpcApi(new Workspace());
        try
        {
            var started = await api.McpStart(0);
            Assert.True(started.Ok, started.Error);
            Assert.StartsWith("http://127.0.0.1:", started.Url);
            Assert.False(string.IsNullOrEmpty(started.Token));
            Assert.Equal(McpTools.Catalog.Length, started.Tools.Length);
            Assert.Contains(started.Tools, t => t.Name == "decompile");

            var again = await api.McpStart(0);                 // idempotent → same url + token
            Assert.Equal(started.Url, again.Url);
            Assert.Equal(started.Token, again.Token);

            var status = await api.McpStatus();
            Assert.True(status.Ok);
            Assert.Equal(started.Url, status.Url);

            Assert.True(await api.McpStop());                  // was running
            var afterStop = await api.McpStatus();
            Assert.False(afterStop.Ok);
            Assert.Null(afterStop.Url);
            Assert.False(await api.McpStop());                 // already stopped
        }
        finally { await api.ShutdownMcp(); }
    }

    [Fact]
    public async Task Start_on_a_busy_port_fails_cleanly_and_stays_reusable()
    {
        var occupier = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        occupier.Start();
        int busy = ((System.Net.IPEndPoint)occupier.LocalEndpoint).Port;
        var api = new RpcApi(new Workspace());
        try
        {
            var bad = await api.McpStart(busy);
            Assert.False(bad.Ok);
            Assert.False(string.IsNullOrEmpty(bad.Error));
            Assert.Null(bad.Url);
            var ok = await api.McpStart(0);   // gate released + host reusable after the failed bind
            Assert.True(ok.Ok, ok.Error);
            Assert.StartsWith("http://127.0.0.1:", ok.Url);
        }
        finally { await api.ShutdownMcp(); occupier.Stop(); }
    }

    [Fact]
    public async Task ShutdownMcp_is_a_safe_noop_when_never_started()
    {
        var api = new RpcApi(new Workspace());
        await api.ShutdownMcp();                 // must not throw
        var s = await api.McpStatus();
        Assert.False(s.Ok);
        Assert.Null(s.Url);
    }
}
