using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class DecompileTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));

    [Fact]
    public async Task Decompiles_type_to_csharp()
    {
        await using var c = StdioClient.Launch();
        var load = await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        var asmId = load.Assemblies[0].Id;
        var ns = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asmId }))
            .Nodes.Single(n => n.Label == "Sample.Game");
        var type = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { ns.Id }))
            .Nodes.Single(n => n.Label == "PlayerController");

        var res = await c.Rpc.InvokeAsync<DecompileResult>("decompile", new object[] { type.Id, "csharp" });
        Assert.Contains("class PlayerController", res.Text);
        Assert.Contains("public void Move(", res.Text);
    }
}
