using System.Diagnostics;
using DnSpyMac.Engine.Protocol;
using Newtonsoft.Json.Serialization;
using StreamJsonRpc;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// End-to-end smoke test: drives the load→tree→decompile path through the engine
/// binary that ships INSIDE the packaged dist/dnSpy.app bundle. Unlike the other
/// suites (which run the engine via `dotnet <dll>`), this launches the published
/// self-contained NATIVE apphost directly — the exact executable the app spawns.
public class EmbeddedEngineTests
{
    // AppContext.BaseDirectory = engine/dnSpyMac.Engine.Tests/bin/Debug/net10.0
    // → up 5 levels to the repo root (same idiom as LoadTreeTests' fixture path).
    private static string Root => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public async Task Packaged_engine_decompiles_fixture()
    {
        var embeddedEngine = Path.Combine(Root,
            "dist", "dnSpy.app", "Contents", "Resources", "engine", "dnSpyMac.Engine");
        var fixture = Path.Combine(Root,
            "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll");

        Assert.True(File.Exists(embeddedEngine), "run scripts/e2e-smoke.sh first");
        Assert.True(File.Exists(fixture), "run scripts/e2e-smoke.sh first");

        var (proc, rpc) = Launch(embeddedEngine);
        try
        {
            var load = await rpc.InvokeAsync<LoadResult>(
                "workspace/load", new object[] { new[] { fixture } });
            var asmId = load.Assemblies[0].Id;

            var ns = (await rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asmId }))
                .Nodes.Single(n => n.Label == "Sample.Game");
            var type = (await rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { ns.Id }))
                .Nodes.Single(n => n.Label == "PlayerController");

            var result = await rpc.InvokeAsync<DecompileResult>(
                "decompile", new object[] { type.Id, "csharp" });

            Assert.Contains("class PlayerController", result.Text);
            Assert.Contains("public void Move(", result.Text);

            Assert.NotEmpty(result.Colors);
            Assert.Contains(result.Colors, r => r.Kind == "keyword");
            Assert.Contains(result.Refs, r => r.Target != null);

            var il = await rpc.InvokeAsync<DecompileResult>(
                "decompile", new object[] { type.Id, "il" });
            Assert.Equal("il", il.Language);
            Assert.Contains(il.Colors, r => r.Kind == "il-opcode");

            var search = await rpc.InvokeAsync<SearchResponse>(
                "search", new object?[] { "player-controller-active", null, 50 });
            Assert.Contains(search.Results, r => r.Kind == "string");
            var names = await rpc.InvokeAsync<SearchResponse>(
                "search", new object?[] { "Move", new[] { "method" }, 50 });
            Assert.Contains(names.Results, r => r.Kind == "method" && r.Label == "Move()");

            // Analyzer: through the packaged engine, Move()'s callers include Tick(), and Move() uses _moveSpeed.
            var moveNode = names.Results.First(r => r.Kind == "method" && r.Label == "Move()").NodeId;
            var usedBy = await rpc.InvokeAsync<AnalyzeResponse>("analyze", new object[] { moveNode, "usedBy" });
            Assert.Contains(usedBy.Results, r => r.Kind == "method" && r.Label == "Tick()");
            var uses = await rpc.InvokeAsync<AnalyzeResponse>("analyze", new object[] { moveNode, "uses" });
            Assert.Contains(uses.Results, r => r.Kind == "field" && r.Label == "_moveSpeed");

            // Inspector: the packaged engine reports type metadata and a decoded text resource.
            var pcInspect = await rpc.InvokeAsync<InspectResult>("inspect", new object[] { type.Id });
            Assert.Contains(pcInspect.Sections.SelectMany(s => s.Rows),
                r => r.Label == "Full Name" && r.Value == "Sample.Game.PlayerController");

            var resFolder = (await rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asmId }))
                .Nodes.Single(n => n.Kind == "resfolder");
            var greeting = (await rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { resFolder.Id }))
                .Nodes.Single(n => n.Label == "greeting.txt");
            var res = await rpc.InvokeAsync<ResourceResult>("resource", new object[] { greeting.Id });
            Assert.Equal("hello-resource", res.Text);
        }
        finally
        {
            rpc.Dispose();
            if (!proc.HasExited) proc.Kill(true);
        }
    }

    // Launches the PACKAGED native engine binary directly (NOT via `dotnet`) and
    // speaks JSON-RPC over stdio, mirroring StdioClient.Launch(): a camelCase
    // JsonMessageFormatter inside a HeaderDelimitedMessageHandler over the child's
    // stdin/stdout, then a JsonRpc that starts listening.
    private static (Process proc, JsonRpc rpc) Launch(string embeddedEngine)
    {
        var psi = new ProcessStartInfo(embeddedEngine)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        var proc = Process.Start(psi)!;
        var formatter = new JsonMessageFormatter();
        formatter.JsonSerializer.ContractResolver = new CamelCasePropertyNamesContractResolver();
        var handler = new HeaderDelimitedMessageHandler(
            proc.StandardInput.BaseStream,   // sending → engine stdin
            proc.StandardOutput.BaseStream,  // receiving ← engine stdout
            formatter);
        var rpc = new JsonRpc(handler);
        rpc.StartListening();
        return (proc, rpc);
    }
}
