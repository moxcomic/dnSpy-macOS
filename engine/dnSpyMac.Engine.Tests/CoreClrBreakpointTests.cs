using dnlib.DotNet;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// M3b-2 end-to-end: set a function breakpoint on Program.Work, launch CoreDebuggee under netcoredbg,
/// confirm the async debug/breakpoint verified update, then resume and confirm the breakpoint HITS
/// (Paused with Program.Work on the call stack). Self-skips without netcoredbg / the built fixture.
public class CoreClrBreakpointTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !(Directory.Exists(Path.Combine(d.FullName, "engine")) && Directory.Exists(Path.Combine(d.FullName, "fixtures"))))
            d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
    private static bool Spin(Func<bool> cond, int iters = 300)
    {
        for (int i = 0; i < iters; i++) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }

    [Fact]
    public void Coreclr_function_breakpoint_binds_and_hits()
    {
        string root = RepoRoot();
        string netcoredbg = Path.Combine(root, "engine/vendor/netcoredbg/netcoredbg");
        string dll = Path.Combine(root, "fixtures/CoreDebuggee/bin/Debug/net10.0/CoreDebuggee.dll");
        // Quiet skip without the prerequisites; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("netcoredbg", netcoredbg), ("CoreDebuggee.dll", dll))) return;

        var ws = new Workspace();
        var module = ModuleDefMD.Load(dll);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var svc = new DebugService(ws, decompile: decompile);

        // Find Program.Work's declaring-type nodeId + a body line (via the decompiled source map).
        var work = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Work");
        var typeNodeId = NodeId.Type(i, work.DeclaringType.MDToken.Raw);
        int workLine = decompile.Decompile(typeNodeId, "csharp").Members
            .First(m => m.Id == NodeId.Member(i, work.MDToken.Raw)).Line;

        bool bound = false; long? pausedTid = null;   // the DAP thread id is a large opaque long — do NOT narrow it
        svc.Notify = (method, payload) =>
        {
            if (method == "debug/breakpoint" && payload is BreakpointEvent be && be.Bound) bound = true;
            if (method == "debug/state" && payload is DebugStateEvent se && se.State == "paused") pausedTid = se.ThreadId;
            return Task.CompletedTask;
        };
        try
        {
            var bp = svc.SetBreakpoint(typeNodeId, workLine + 1);
            Assert.True(bp.ResolvedLine > 0);
            var attach = svc.Launch(dll, "coreclr");
            Assert.True(attach.Ok, attach.Error);

            Assert.True(Spin(() => bound), "debug/breakpoint never reported the function breakpoint bound");
            Assert.True(Spin(() => pausedTid != null), "target never paused (stop-at-entry)");

            pausedTid = null;                              // clear the entry-stop; the next Paused is the BP hit
            svc.Resume();
            Assert.True(Spin(() => pausedTid != null), "breakpoint never hit within ~15s");
            var frames = svc.CallStack(pausedTid!.Value).Frames;
            Assert.Contains(frames, f => f.Method.Contains("Work"));
        }
        finally { svc.Detach(); }
    }
}
