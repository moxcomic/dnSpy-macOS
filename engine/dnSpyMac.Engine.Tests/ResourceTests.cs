using System;
using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class ResourceTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));

    private static async Task<(StdioClient c, string asm)> Loaded()
    {
        var c = StdioClient.Launch();
        var load = await c.Rpc.InvokeAsync<LoadResult>("workspace/load", new object[] { new[] { Fixture } });
        return (c, load.Assemblies[0].Id);
    }

    private static async Task<string> ResNode(StdioClient c, string asm, string name)
    {
        var folder = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asm }))
            .Nodes.Single(n => n.Kind == "resfolder");
        var res = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { folder.Id }))
            .Nodes.Single(n => n.Label == name);
        return res.Id;
    }

    [Fact]
    public async Task Tree_surfaces_resources_folder()
    {
        var (c, asm) = await Loaded();
        await using var _ = c;
        var nodes = (await c.Rpc.InvokeAsync<ChildrenResult>("tree/children", new object[] { asm })).Nodes;
        Assert.Contains(nodes, n => n.Kind == "resfolder" && n.Label == "Resources");
        var id = await ResNode(c, asm, "greeting.txt");
        Assert.StartsWith("res:", id);
    }

    [Fact]
    public async Task Resource_text_is_decoded()
    {
        var (c, asm) = await Loaded();
        await using var _ = c;
        var id = await ResNode(c, asm, "greeting.txt");
        var r = await c.Rpc.InvokeAsync<ResourceResult>("resource", new object[] { id });
        Assert.Equal("text", r.ContentType);
        Assert.Equal("hello-resource", r.Text);
    }

    [Fact]
    public async Task Resource_binary_has_no_text()
    {
        var (c, asm) = await Loaded();
        await using var _ = c;
        var id = await ResNode(c, asm, "blob.bin");
        var r = await c.Rpc.InvokeAsync<ResourceResult>("resource", new object[] { id });
        Assert.Equal("binary", r.ContentType);
        Assert.Null(r.Text);
    }

    [Fact]
    public async Task Bytes_slice_and_total()
    {
        var (c, asm) = await Loaded();
        await using var _ = c;
        var id = await ResNode(c, asm, "greeting.txt");
        var b = await c.Rpc.InvokeAsync<BytesResult>("bytes", new object[] { id, 0L, 5 });
        Assert.Equal(14, b.TotalSize);
        Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b.Base64)));
    }

    [Fact]
    public async Task Bytes_asm_reads_pe_header()
    {
        var (c, asm) = await Loaded();
        await using var _ = c;
        var b = await c.Rpc.InvokeAsync<BytesResult>("bytes", new object[] { asm, 0L, 2 });
        Assert.True(b.TotalSize > 0);
        Assert.Equal(new byte[] { 0x4D, 0x5A }, Convert.FromBase64String(b.Base64));   // "MZ" PE header
    }

    [Fact]
    public async Task Bytes_clamps_out_of_range()
    {
        var (c, asm) = await Loaded();
        await using var _ = c;
        var id = await ResNode(c, asm, "greeting.txt");
        var past = await c.Rpc.InvokeAsync<BytesResult>("bytes", new object[] { id, 100L, 10 });
        Assert.Equal(14, past.TotalSize);
        Assert.Equal("", past.Base64);
        var neg = await c.Rpc.InvokeAsync<BytesResult>("bytes", new object[] { id, -5L, 5 });
        Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(neg.Base64)));
    }

    [Fact]
    public async Task Resource_null_for_out_of_range_nodeId()
    {
        var (c, _asm) = await Loaded();
        await using var _ = c;
        var bad = await c.Rpc.InvokeAsync<ResourceResult?>("resource", new object[] { "res:0:9999" });
        Assert.Null(bad);
    }
}
