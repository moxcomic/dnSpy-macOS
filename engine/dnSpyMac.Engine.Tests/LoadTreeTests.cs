using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class LoadTreeTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));

    [Fact]
    public async Task Load_returns_assembly_ref()
    {
        await using var c = StdioClient.Launch();
        var res = await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        Assert.Single(res.Assemblies);
        Assert.Equal("SampleLib", res.Assemblies[0].Name);
    }

    [Fact]
    public async Task Tree_walks_to_type_and_members()
    {
        await using var c = StdioClient.Launch();
        var load = await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        var asmId = load.Assemblies[0].Id;

        var namespaces = await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asmId });
        var ns = Assert.Single(namespaces.Nodes, n => n.Label == "Sample.Game");

        var types = await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { ns.Id });
        var type = Assert.Single(types.Nodes, n => n.Label == "PlayerController");

        var members = await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { type.Id });
        Assert.Contains(members.Nodes, n => n.Kind == "method" && n.Label == "Move()");
    }
}
