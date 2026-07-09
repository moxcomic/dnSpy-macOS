using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class SearchTests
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

    [Fact]
    public async Task Finds_type_method_field()
    {
        await using var c = await Loaded();
        var res = await c.Rpc.InvokeAsync<SearchResponse>("search", new object?[] { "Move", null, 50 });
        Assert.Contains(res.Results, r => r.Kind == "method" && r.Label == "Move()");

        var t = await c.Rpc.InvokeAsync<SearchResponse>("search", new object?[] { "PlayerController", null, 50 });
        Assert.Contains(t.Results, r => r.Kind == "type" && r.Label == "PlayerController");

        var f = await c.Rpc.InvokeAsync<SearchResponse>("search", new object?[] { "_moveSpeed", null, 50 });
        Assert.Contains(f.Results, r => r.Kind == "field" && r.Label == "_moveSpeed");
    }

    [Fact]
    public async Task Filters_by_kind_and_ranks_exact_first()
    {
        await using var c = await Loaded();
        var onlyTypes = await c.Rpc.InvokeAsync<SearchResponse>("search", new object?[] { "PlayerController", new[] { "type" }, 50 });
        Assert.All(onlyTypes.Results, r => Assert.Equal("type", r.Kind));
        Assert.Equal("PlayerController", onlyTypes.Results[0].Label); // exact match ranked first
    }

    [Fact]
    public async Task Finds_string_literal_pointing_at_its_method()
    {
        await using var c = await Loaded();
        var res = await c.Rpc.InvokeAsync<SearchResponse>("search", new object?[] { "player-controller-active", null, 50 });
        var hit = Assert.Single(res.Results, r => r.Kind == "string");
        Assert.StartsWith("member:", hit.NodeId); // the containing Describe() method
    }

    [Fact]
    public async Task Concurrent_search_and_decompile_do_not_race()
    {
        await using var c = await Loaded();
        var asm = (await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } })).Assemblies[0].Id;
        var ns = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asm })).Nodes[0];
        var type = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { ns.Id })).Nodes[0];
        var tasks = new List<Task>();
        for (var k = 0; k < 12; k++)
        {
            tasks.Add(c.Rpc.InvokeAsync<SearchResponse>("search", new object?[] { "e", null, 50 }));
            tasks.Add(c.Rpc.InvokeAsync<DecompileResult>("decompile", new object[] { type.Id, "csharp" }));
        }
        await Task.WhenAll(tasks); // no exception / corruption under the gate
    }

    [Fact]
    public async Task Filters_accessors_and_compiler_generated()
    {
        await using var c = await Loaded();
        var res = await c.Rpc.InvokeAsync<SearchResponse>("search", new object?[] { "Speed", null, 50 });
        Assert.Contains(res.Results, r => r.Kind == "property" && r.Label == "Speed");
        Assert.DoesNotContain(res.Results, r => r.Kind == "method" && r.Label == "get_Speed()");
    }
}
