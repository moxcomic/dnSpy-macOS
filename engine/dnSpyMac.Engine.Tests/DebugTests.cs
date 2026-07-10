using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using dnlib.DotNet;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class DebugTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));

    // In-process: DebugService enriches a raw frame to a navigable nodeId against the loaded workspace.
    [Fact]
    public void CallStack_enriches_frame_nodeId_for_loaded_assembly()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var move = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Move");

        var fake = new FakeDebugSession { Frames = new[] { new RawFrame(0, "Move", "SampleLib", move.MDToken.Raw, 0) } };
        var svc = new DebugService(ws, () => fake);
        svc.Attach("x", 0);   // non-"fake" host → the injected factory (our seeded fake) is used, not the default
        svc.Pause();
        var frame = svc.CallStack(1).Frames.Single();
        Assert.Equal(NodeId.Member(i, move.MDToken.Raw), frame.NodeId);
    }

    // End-to-end through the engine process (fake session): state events + call stack over the wire.
    [Fact]
    public async Task Fake_attach_pause_callstack_over_rpc()
    {
        await using var c = StdioClient.LaunchFakeDebug(out var states);
        var attach = await c.Rpc.InvokeAsync<AttachResult>("debug/attach", new object[] { "fake", 0 });
        Assert.True(attach.Ok);
        await c.Rpc.InvokeAsync<bool>("debug/pause", Array.Empty<object>());
        for (var k = 0; k < 100 && !states.Contains("paused"); k++) await Task.Delay(20);
        Assert.Contains("running", states);
        Assert.Contains("paused", states);
        var cs = await c.Rpc.InvokeAsync<CallStackResult>("debug/callStack", new object[] { 1L });
        Assert.Contains(cs.Frames, f => f.Method == "Move");
        Assert.Contains(cs.Frames, f => f.Method == "Tick");
    }

    // A frame whose token doesn't resolve in the matched module gets no nodeId (not navigable).
    [Fact]
    public void CallStack_no_nodeId_when_token_does_not_resolve()
    {
        var ws = new Workspace();
        ws.Add(ModuleDefMD.Load(Fixture));
        var fake = new FakeDebugSession { Frames = new[] { new RawFrame(0, "Ghost", "SampleLib", 0xFFFFFF, 0) } };
        var svc = new DebugService(ws, () => fake);
        svc.Attach("x", 0);
        Assert.Null(svc.CallStack(1).Frames.Single().NodeId);
    }

    // In-process, no VM: set a breakpoint, then a fake type-load + hit reports the mapped source line
    // on the top frame (exercises BreakpointService binding + FrameInfo.Line enrichment end to end).
    [Fact]
    public void Breakpoint_hit_reports_frame_line()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var move = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Move");
        var typeNodeId = NodeId.Type(i, move.DeclaringType.MDToken.Raw);
        int moveLine = decompile.Decompile(typeNodeId, "csharp").Members
            .First(m => m.Id == NodeId.Member(i, move.MDToken.Raw)).Line;

        var loc = decompile.LineToLocation(typeNodeId, moveLine + 1);
        Assert.NotNull(loc);
        int expectedLine = decompile.LocationToLine(i, loc!.Value.methodToken, loc.Value.ilOffset);

        var fake = new FakeDebugSession();
        var svc = new DebugService(ws, () => fake, decompile);
        svc.Attach("x", 0);                 // injected fake session
        var bp = svc.SetBreakpoint(typeNodeId, moveLine + 1);
        Assert.True(bp.ResolvedLine > 0);
        Assert.Equal(0, fake.BoundBreakpointCount);   // pending: declaring type not loaded yet

        fake.SimulateTypeLoad();            // OnAttach subscribed TypeLoaded → BindPending binds it
        Assert.Equal(1, fake.BoundBreakpointCount);   // pins the DebugService.Attach → OnAttach wiring
        fake.SimulateHit(new RawFrame(0, "Move", "SampleLib", loc.Value.methodToken, loc.Value.ilOffset));
        var top = svc.CallStack(1).Frames[0];
        Assert.Equal(expectedLine, top.Line);
    }

    // Production default (no DecompileService injected): breakpoint ops are inert, not crashing.
    [Fact]
    public void Breakpoint_ops_are_inert_without_decompile()
    {
        var svc = new DebugService(new Workspace());   // no decompile → _breakpoints is null
        var bp = svc.SetBreakpoint("type:0:2", 5);
        Assert.Equal(-1, bp.ResolvedLine);
        Assert.False(bp.Bound);
        Assert.False(svc.ClearBreakpoint(1));
    }
}
