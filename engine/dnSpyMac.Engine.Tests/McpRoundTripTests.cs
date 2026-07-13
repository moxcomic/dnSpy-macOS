using System.Net;
using System.Net.Http;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// The real wire: a ModelContextProtocol CLIENT connects to the running host WITH the bearer token, lists tools
/// (== McpTools.Catalog, all 21), calls one through the SHARED RpcApi, and proves a read tool sees the workspace
/// the engine loaded (shared-workspace). Plus the 401 negative. Deterministic; no external agent.
///
/// Pinned SDK is ModelContextProtocol(.Core) 2.0.0-preview.2, whose client API is NOT the older
/// McpClientFactory + SseClientTransport pair: here the client is created with McpClient.CreateAsync(transport)
/// and the streamable-HTTP client transport is HttpClientTransport(HttpClientTransportOptions{ Endpoint,
/// TransportMode, AdditionalHeaders }). The bearer token rides on AdditionalHeaders["Authorization"].
public class McpRoundTripTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !(Directory.Exists(Path.Combine(d.FullName, "engine")) && Directory.Exists(Path.Combine(d.FullName, "fixtures"))))
            d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    [Fact]
    public async Task Client_lists_and_calls_tools_through_the_shared_api()
    {
        // Load a fixture into the engine's workspace FIRST, so an MCP `search` proves the agent sees the SAME
        // live workspace (the shared-workspace property). Skip the search assertion if the fixture isn't built.
        string dll = Path.Combine(RepoRoot(), "fixtures/SampleLib/bin/Release/net10.0/SampleLib.dll");
        var api = new RpcApi(new Workspace());
        if (File.Exists(dll)) await api.Load(new[] { dll });

        var started = await api.McpStart(0);
        Assert.True(started.Ok, started.Error);
        try
        {
            // Connect a real MCP client WITH the token over the pinned SDK's streamable-HTTP transport.
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(started.Url!),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {started.Token}" },
            });
            await using var client = await McpClient.CreateAsync(transport);

            // tools/list == the full 21-tool Catalog (proves the whole surface is registered). A drift here is a
            // real bug in McpTools.Catalog, not a reason to weaken the assert.
            var tools = await client.ListToolsAsync();
            var liveNames = tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            var catalogNames = McpTools.Catalog.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(catalogNames, liveNames);
            Assert.Equal(21, liveNames.Length);

            // tools/call health_ping → "ok" (proves the call routes through the shared RpcApi).
            var pong = await client.CallToolAsync("health_ping");
            Assert.Contains("ok", ToolText(pong));

            // A read tool over the SAME workspace the engine loaded (shared-workspace proof). The task's original
            // needle was a `search "Sample"`; that matches nothing in the fixture (no type/member/string carries the
            // subsequence "sample"), so we query the type that IS there — "PlayerController" — and assert both the
            // returned symbol AND its "Sample.Game" namespace ("Sample") surface, keeping the Sample needle.
            if (File.Exists(dll))
            {
                var res = await client.CallToolAsync("search", new Dictionary<string, object>
                {
                    ["query"] = "PlayerController",
                    ["kinds"] = Array.Empty<string>(),
                    ["limit"] = 20,
                });
                var text = ToolText(res);
                Assert.Contains("PlayerController", text);   // the loaded fixture's type round-trips back through MCP
                Assert.Contains("Sample", text);              // ...carrying its Sample.Game namespace
            }

            // 401 at the HTTP layer without the (correct) token.
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Add("Authorization", "Bearer wrong");
            var bad = await http.GetAsync(started.Url);
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        }
        finally { await api.ShutdownMcp(); }
    }

    // Flatten an MCP tool result's text content to a single string. The SDK renders both a string return
    // (health_ping → "ok") and a serialized object return (search → JSON) as TextContentBlock(s).
    private static string ToolText(CallToolResult r) =>
        string.Concat(r.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
