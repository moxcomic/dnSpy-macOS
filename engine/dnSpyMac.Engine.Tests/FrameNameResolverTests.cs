using dnlib.DotNet;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class FrameNameResolverTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !(Directory.Exists(Path.Combine(d.FullName, "engine")) && Directory.Exists(Path.Combine(d.FullName, "fixtures"))))
            d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
    private static string Dll => Path.Combine(RepoRoot(), "fixtures/CoreDebuggee/bin/Debug/net10.0/CoreDebuggee.dll");

    private static Workspace LoadFixture()
    {
        var ws = new Workspace();
        ws.Add(ModuleDefMD.Load(Dll));
        return ws;
    }

    [Fact]
    public void Resolves_a_qualified_method_to_a_member_node()
    {
        if (!File.Exists(Dll)) return;   // skipped: run scripts/build-fixtures.sh
        var ws = LoadFixture();
        var node = FrameNameResolver.Resolve(ws, "CoreDebuggee", "Program.Work()");
        Assert.NotNull(node);
        Assert.StartsWith("member:", node);
        var (kind, idx, rest) = NodeId.Parse(node!);
        var m = ws.Modules[idx].ResolveToken(uint.Parse(rest)) as IMethod;
        Assert.Equal("Work", m!.Name.String);   // UTF8String.String → the CLR string
    }

    [Fact]
    public void Bare_method_name_without_a_type_returns_null()
    {
        if (!File.Exists(Dll)) return;
        var ws = LoadFixture();
        // Guards the FakeDebugSession frames ("Move"/"Tick", assembly "SampleLib") — bare names must NOT
        // resolve, so DebugService.Enrich's Token==0 branch keeps their nodeId null (DebugStoreTests).
        Assert.Null(FrameNameResolver.Resolve(ws, "CoreDebuggee", "Move"));
    }

    [Fact]
    public void Unknown_type_or_assembly_returns_null()
    {
        if (!File.Exists(Dll)) return;
        var ws = LoadFixture();
        // Genuinely-unknown TYPE (no TypeDef matches) and unknown ASSEMBLY both resolve to null.
        // Note: a KNOWN type with an unknown *method* intentionally falls back to a type node (see the
        // FrameNameResolver docstring: "a matched type with no matched method falls back to the type
        // node"), so this test uses an unknown type — matching its name/intent "unknown type … → null".
        Assert.Null(FrameNameResolver.Resolve(ws, "CoreDebuggee", "NoSuchType.Work()"));
        Assert.Null(FrameNameResolver.Resolve(ws, "NoSuchAssembly", "Program.Work()"));
    }

    [Fact]
    public void Known_type_unknown_method_falls_back_to_the_type_node()
    {
        if (!File.Exists(Dll)) return;   // skipped: run scripts/build-fixtures.sh
        var ws = LoadFixture();
        // Program is a real fixture type but has no "DoesNotExist" method → the seam's best-effort
        // fallback returns the TYPE node (navigation still lands on Program), not null.
        var node = FrameNameResolver.Resolve(ws, "CoreDebuggee", "Program.DoesNotExist()");
        Assert.NotNull(node);
        Assert.StartsWith("type:", node);
    }
}
