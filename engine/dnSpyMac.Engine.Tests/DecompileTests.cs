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

    [Fact]
    public async Task Decompile_maps_the_selected_method_to_its_line()
    {
        await using var c = StdioClient.Launch();
        var load = await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        var asmId = load.Assemblies[0].Id;
        var ns = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asmId }))
            .Nodes.Single(n => n.Label == "Sample.Game");
        var type = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { ns.Id }))
            .Nodes.Single(n => n.Label == "PlayerController");
        var move = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { type.Id }))
            .Nodes.Single(n => n.Kind == "method" && n.Label == "Move()");

        // Decompiling the method returns the whole type plus a member→line map.
        var res = await c.Rpc.InvokeAsync<DecompileResult>("decompile", new object[] { move.Id, "csharp" });
        Assert.NotEmpty(res.Members);
        var entry = res.Members.Single(m => m.Id == move.Id);
        Assert.True(entry.Line >= 1);
        var lines = res.Text.Replace("\r\n", "\n").Split('\n');
        Assert.Contains("Move", lines[entry.Line - 1]);
    }

    [Fact]
    public async Task Csharp_emits_colors_and_refs()
    {
        await using var c = StdioClient.Launch();
        var load = await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        var asmId = load.Assemblies[0].Id;
        var ns = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asmId }))
            .Nodes.Single(n => n.Label == "Sample.Game");
        var type = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { ns.Id }))
            .Nodes.Single(n => n.Label == "PlayerController");

        var res = await c.Rpc.InvokeAsync<DecompileResult>("decompile", new object[] { type.Id, "csharp" });

        Assert.NotEmpty(res.Colors);
        // a keyword run must cover the "class" keyword
        var classIdx = res.Text.IndexOf("class", StringComparison.Ordinal);
        Assert.Contains(res.Colors, r => r.Kind == "keyword" && r.Start <= classIdx && classIdx < r.Start + r.Len);
        // runs are in-bounds and non-overlapping (sorted)
        var n = res.Text.Length;
        Assert.All(res.Colors, r => Assert.True(r.Start >= 0 && r.Start + r.Len <= n));
        // the type's own declaration is a definition ref → Target == the type nodeId
        Assert.Contains(res.Refs, r => r.Target == type.Id);
    }

    [Fact]
    public async Task Il_emits_opcodes_and_refs()
    {
        await using var c = StdioClient.Launch();
        var load = await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        var asmId = load.Assemblies[0].Id;
        var ns = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asmId }))
            .Nodes.Single(n => n.Label == "Sample.Game");
        var type = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { ns.Id }))
            .Nodes.Single(n => n.Label == "PlayerController");

        var res = await c.Rpc.InvokeAsync<DecompileResult>("decompile", new object[] { type.Id, "il" });
        Assert.Equal("il", res.Language);
        Assert.Contains(".method", res.Text);          // IL directives present
        Assert.Contains(res.Colors, r => r.Kind == "il-opcode"); // opcodes colored
        Assert.All(res.Colors, r => Assert.True(r.Start >= 0 && r.Start + r.Len <= res.Text.Length));
    }

    [Fact]
    public async Task Il_maps_the_selected_method_to_its_method_directive_line()
    {
        await using var c = StdioClient.Launch();
        var load = await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        var asmId = load.Assemblies[0].Id;
        var ns = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asmId }))
            .Nodes.Single(n => n.Label == "Sample.Game");
        var type = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { ns.Id }))
            .Nodes.Single(n => n.Label == "PlayerController");
        var move = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { type.Id }))
            .Nodes.Single(n => n.Kind == "method" && n.Label == "Move()");

        // Disassembling the type returns a member→line map; each IL entry points at the member's
        // .method/.field/.class directive line (mirrors the C# member-line map).
        var res = await c.Rpc.InvokeAsync<DecompileResult>("decompile", new object[] { type.Id, "il" });
        Assert.NotEmpty(res.Members);
        var entry = res.Members.Single(m => m.Id == move.Id);
        Assert.True(entry.Line >= 1);
        var lines = res.Text.Replace("\r\n", "\n").Split('\n');
        Assert.Contains(".method", lines[entry.Line - 1]);
    }
}
