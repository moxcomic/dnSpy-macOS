using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using dnlib.DotNet;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class BreakpointServiceTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));

    // Set on a resolvable line → pending until a type-load → bound; clear removes it.
    [Fact]
    public void Set_binds_on_type_load_then_clears()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var move = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Move");
        var typeNodeId = NodeId.Type(i, move.DeclaringType.MDToken.Raw);
        int moveLine = decompile.Decompile(typeNodeId, "csharp").Members
            .First(m => m.Id == NodeId.Member(i, move.MDToken.Raw)).Line;

        var fake = new FakeDebugSession();
        var svc = new BreakpointService(decompile);
        svc.OnAttach(fake);

        var bp = svc.Set(typeNodeId, moveLine + 1);   // a body line
        Assert.True(bp.ResolvedLine > 0);              // ResolvedLine is the snapped executable line
        Assert.False(bp.Bound);                        // fake reports the type not loaded yet

        Assert.False(svc.Bound(bp.Id));
        fake.SimulateTypeLoad();
        Assert.True(svc.Bound(bp.Id));
        Assert.True(svc.Clear(bp.Id));
        Assert.False(svc.Clear(bp.Id));
    }

    // A line with no executable point returns an unbound, unresolved breakpoint.
    // NOTE (matches SourceMapTests' documented deviation from the brief): LineToLocation snaps to the
    // non-hidden point with the smallest StartLine >= line, so line 1 resolves to Move's offset-0 point
    // rather than null. We probe a line past the decompiled type's last line — a position with no
    // sequence point at/after it — which is the genuinely unmappable case the brief intends.
    [Fact]
    public void Set_unmappable_line_returns_unresolved()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var move = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Move");
        var typeNodeId = NodeId.Type(i, move.DeclaringType.MDToken.Raw);
        var dr = decompile.Decompile(typeNodeId, "csharp");
        int pastEnd = dr.Text.Split('\n').Length + 1;   // beyond the closing brace: no point at/after it

        var svc = new BreakpointService(decompile);
        svc.OnAttach(new FakeDebugSession());
        var bp = svc.Set(typeNodeId, pastEnd);
        Assert.Equal(-1, bp.ResolvedLine);
        Assert.False(bp.Bound);
    }

    [Fact]
    public void LineToLocation_returns_the_method_name()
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
        Assert.Equal("Move", loc.Value.methodName);
    }

    [Fact]
    public void BreakpointChanged_maps_il_offset_to_line_and_fires_OnChanged()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var move = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Move");
        var typeNodeId = NodeId.Type(i, move.DeclaringType.MDToken.Raw);
        int moveLine = decompile.Decompile(typeNodeId, "csharp").Members
            .First(m => m.Id == NodeId.Member(i, move.MDToken.Raw)).Line;

        var fake = new FakeDebugSession();
        var svc = new BreakpointService(decompile);
        Breakpoint? changed = null;
        svc.OnChanged = bp => changed = bp;
        svc.OnAttach(fake);
        fake.SimulateTypeLoad();                       // so SetBreakpoint returns a handle
        var bp = svc.Set(typeNodeId, moveLine + 1);    // bound; fake.LastHandle now set

        fake.SimulateBreakpointChanged(fake.LastHandle!, verified: true, ilOffset: 0);

        Assert.NotNull(changed);
        Assert.Equal(bp.Id, changed!.Id);
        Assert.True(changed.Bound);
        Assert.True(changed.ResolvedLine > 0);         // mapped from ilOffset:0 → Move's entry line
    }

    [Fact]
    public void BreakpointChanged_keeps_prior_line_when_offset_does_not_map()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var move = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Move");
        var typeNodeId = NodeId.Type(i, move.DeclaringType.MDToken.Raw);
        int moveLine = decompile.Decompile(typeNodeId, "csharp").Members
            .First(m => m.Id == NodeId.Member(i, move.MDToken.Raw)).Line;

        var fake = new FakeDebugSession();
        var svc = new BreakpointService(decompile);
        Breakpoint? changed = null;
        svc.OnChanged = bp => changed = bp;
        svc.OnAttach(fake);
        fake.SimulateTypeLoad();
        var bp = svc.Set(typeNodeId, moveLine + 1);
        int priorLine = bp.ResolvedLine;
        Assert.True(priorLine > 0);

        fake.SimulateBreakpointChanged(fake.LastHandle!, verified: true, ilOffset: 999999);

        Assert.NotNull(changed);
        Assert.True(changed!.Bound);
        Assert.Equal(priorLine, changed.ResolvedLine);
    }
}
