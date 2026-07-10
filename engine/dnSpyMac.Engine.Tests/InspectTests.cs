using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class InspectTests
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

    private static InspectRow? Row(InspectResult r, string label)
        => r.Sections.SelectMany(s => s.Rows).FirstOrDefault(x => x.Label == label);

    [Fact]
    public async Task Inspect_assembly_has_name_and_version()
    {
        await using var c = await Loaded();
        var asm = (await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } })).Assemblies[0].Id;
        var r = await c.Rpc.InvokeAsync<InspectResult>("inspect", new object[] { asm });
        Assert.Equal("SampleLib", Row(r, "Name")!.Value);
        Assert.NotNull(Row(r, "Version"));
    }

    [Fact]
    public async Task Inspect_type_has_fullname_token_base()
    {
        await using var c = await Loaded();
        var id = await NodeIdOf(c, "PlayerController", "type", "PlayerController");
        var r = await c.Rpc.InvokeAsync<InspectResult>("inspect", new object[] { id });
        Assert.Equal("Sample.Game.PlayerController", Row(r, "Full Name")!.Value);
        Assert.Contains("0x", Row(r, "Token")!.Value);
        Assert.Equal("System.Object", Row(r, "Base Type")!.Value);
    }

    [Fact]
    public async Task Inspect_method_has_signature_and_navigable_declaring_type()
    {
        await using var c = await Loaded();
        var id = await NodeIdOf(c, "Move", "method", "Move()");
        var r = await c.Rpc.InvokeAsync<InspectResult>("inspect", new object[] { id });
        Assert.NotNull(Row(r, "Signature"));
        var dt = Row(r, "Declaring Type")!;
        Assert.Equal("Sample.Game.PlayerController", dt.Value);
        Assert.StartsWith("type:", dt.RefTarget!);
    }

    [Fact]
    public async Task Inspect_unknown_nodeId_is_empty_not_thrown()
    {
        await using var c = await Loaded();
        var r = await c.Rpc.InvokeAsync<InspectResult>("inspect", new object[] { "type:0:999999" });
        Assert.Empty(r.Sections);
    }
}
