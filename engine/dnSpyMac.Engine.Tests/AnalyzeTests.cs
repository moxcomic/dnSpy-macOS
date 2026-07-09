using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class AnalyzeTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));

    private static async Task<StdioClient> Loaded()
    {
        var c = StdioClient.Launch();
        await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        return c;
    }

    private static async Task<string> NodeIdOf(StdioClient c, string query, string kind, string label)
    {
        var res = await c.Rpc.InvokeAsync<SearchResponse>("search", new object?[] { query, null, 50 });
        return res.Results.First(r => r.Kind == kind && r.Label == label).NodeId;
    }

    [Fact]
    public async Task UsedBy_method_finds_caller()
    {
        await using var c = await Loaded();
        var move = await NodeIdOf(c, "Move", "method", "Move()");
        var res = await c.Rpc.InvokeAsync<AnalyzeResponse>("analyze", new object[] { move, "usedBy" });
        Assert.Contains(res.Results, r => r.Kind == "method" && r.Label == "Tick()");
    }

    [Fact]
    public async Task Uses_method_finds_field()
    {
        await using var c = await Loaded();
        var move = await NodeIdOf(c, "Move", "method", "Move()");
        var res = await c.Rpc.InvokeAsync<AnalyzeResponse>("analyze", new object[] { move, "uses" });
        Assert.Contains(res.Results, r => r.Kind == "field" && r.Label == "_moveSpeed");
    }

    [Fact]
    public async Task UsedBy_field_finds_writer_method()
    {
        await using var c = await Loaded();
        var field = await NodeIdOf(c, "_moveSpeed", "field", "_moveSpeed");
        var res = await c.Rpc.InvokeAsync<AnalyzeResponse>("analyze", new object[] { field, "usedBy" });
        Assert.Contains(res.Results, r => r.Kind == "method" && r.Label == "Move()");
    }

    [Fact]
    public async Task Uses_of_field_is_empty()
    {
        await using var c = await Loaded();
        var field = await NodeIdOf(c, "_moveSpeed", "field", "_moveSpeed");
        var res = await c.Rpc.InvokeAsync<AnalyzeResponse>("analyze", new object[] { field, "uses" });
        Assert.Empty(res.Results);
    }

    [Fact]
    public async Task Results_are_navigable_and_deduped()
    {
        await using var c = await Loaded();
        var field = await NodeIdOf(c, "_moveSpeed", "field", "_moveSpeed");
        var res = await c.Rpc.InvokeAsync<AnalyzeResponse>("analyze", new object[] { field, "usedBy" });
        Assert.All(res.Results, r => Assert.True(r.NodeId.StartsWith("member:") || r.NodeId.StartsWith("type:")));
        Assert.Equal(res.Results.Select(r => r.NodeId).Distinct().Count(), res.Results.Length);
    }
}
