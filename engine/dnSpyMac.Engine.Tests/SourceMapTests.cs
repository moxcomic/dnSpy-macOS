using DnSpyMac.Engine;
using dnlib.DotNet;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class SourceMapTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));

    // Round-trip a body line of a known method through the decompiler sequence points.
    [Fact]
    public void LineToLocation_and_back_round_trips_for_Move()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var svc = new DecompileService(ws);

        var move = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Move");
        var typeNodeId = NodeId.Type(i, move.DeclaringType.MDToken.Raw);

        // The decompiled Move() spans several lines; scan its lines for the first that maps.
        var dr = svc.Decompile(typeNodeId, "csharp");
        int moveLine = dr.Members.First(m => m.Id == NodeId.Member(i, move.MDToken.Raw)).Line;

        (string typeFullName, string methodName, uint methodToken, int ilOffset)? loc = null;
        for (int line = moveLine; line < moveLine + 12 && loc is null; line++)
            loc = svc.LineToLocation(typeNodeId, line);

        Assert.NotNull(loc);
        Assert.Equal(move.MDToken.Raw, loc!.Value.methodToken);
        Assert.True(loc.Value.ilOffset >= 0);

        int back = svc.LocationToLine(i, loc.Value.methodToken, loc.Value.ilOffset);
        Assert.True(back >= moveLine);
    }

    // A line with no executable statement maps to nothing.
    // NOTE (deviation from the brief): LineToLocation resolves to the non-hidden point with the
    // smallest StartLine >= line, so line 1 (the namespace decl) actually resolves to the first
    // method's first point rather than null (empirically it returns Move()'s offset-0 point). Per
    // SourceMap's own contract ("null if none — past the last statement") and the brief's stated
    // contingency, we probe a line past the decompiled type's last line instead — a clearly
    // non-executable position with no sequence point at or after it.
    [Fact]
    public void LineToLocation_returns_null_for_unmappable_line()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var svc = new DecompileService(ws);
        var move = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Move");
        var typeNodeId = NodeId.Type(i, move.DeclaringType.MDToken.Raw);
        var dr = svc.Decompile(typeNodeId, "csharp");

        int pastEnd = dr.Text.Split('\n').Length + 1; // beyond the closing brace: no point at/after it
        Assert.Null(svc.LineToLocation(typeNodeId, pastEnd));
    }
}
