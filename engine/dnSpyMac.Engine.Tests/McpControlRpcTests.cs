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
}
