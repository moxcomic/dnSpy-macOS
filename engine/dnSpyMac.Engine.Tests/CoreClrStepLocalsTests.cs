using dnlib.DotNet;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// M3b-3 end-to-end: at a CoreCLR breakpoint in Program.Work, read LOCALS (the param `a`), then STEP OVER
/// and assert the state CYCLED (a "running" between the two "paused" — the load-bearing interlude the app's
/// Variables refresh rides on) and that the local `x` is now visible. Self-skips without netcoredbg / fixture.
public class CoreClrStepLocalsTests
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
    public void Coreclr_locals_and_step_over_at_a_breakpoint()
    {
        string root = RepoRoot();
        string netcoredbg = Path.Combine(root, "engine/vendor/netcoredbg/netcoredbg");
        string dll = Path.Combine(root, "fixtures/CoreDebuggee/bin/Debug/net10.0/CoreDebuggee.dll");
        if (!File.Exists(netcoredbg) || !File.Exists(dll)) return;   // run scripts/get-netcoredbg.sh + build-fixtures.sh

        var ws = new Workspace();
        var module = ModuleDefMD.Load(dll);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var svc = new DebugService(ws, decompile: decompile);

        var work = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Work");
        var typeNodeId = NodeId.Type(i, work.DeclaringType.MDToken.Raw);
        int workLine = decompile.Decompile(typeNodeId, "csharp").Members
            .First(m => m.Id == NodeId.Member(i, work.MDToken.Raw)).Line;

        var states = new List<string>();      // EVERY debug/state, in order (lock on `states`)
        long? pausedTid = null;               // the DAP thread id is a large opaque long — do NOT narrow it
        svc.Notify = (method, payload) =>
        {
            if (method == "debug/state" && payload is DebugStateEvent se)
            {
                lock (states) states.Add(se.State);
                if (se.State == "paused") pausedTid = se.ThreadId;
            }
            return Task.CompletedTask;
        };
        try
        {
            svc.SetBreakpoint(typeNodeId, workLine + 1);
            var attach = svc.Launch(dll, "coreclr");
            Assert.True(attach.Ok, attach.Error);
            Assert.True(Spin(() => pausedTid != null), "target never paused (stop-at-entry)");

            pausedTid = null;                          // consume the entry stop; the next Paused is the BP hit
            svc.Resume();
            Assert.True(Spin(() => pausedTid != null), "breakpoint never hit within ~15s");
            long tid = pausedTid!.Value;

            // (a) LOCALS at the breakpoint: the param `a` is in scope at Work's entry.
            var locals = svc.Locals(tid, 0).Locals;
            Assert.Contains(locals, l => l.Name == "a");

            // (b) STEP OVER: the state must CYCLE (a "running" between the paused states) — the app's
            //     Variables refresh + paused-line highlight ride `.onChange(of: debug.state)`, which only
            //     fires on a CHANGE, and SetState dedupes same-state.
            int before;
            lock (states) before = states.Count;
            pausedTid = null;
            svc.Step(tid, StepKind.Over);
            Assert.True(Spin(() => pausedTid != null), "step never landed (no new paused)");
            string[] after;
            lock (states) after = states.Skip(before).ToArray();
            Assert.Contains("running", after);         // the load-bearing interlude
            Assert.Contains("paused", after);

            // The step landed inside Work, and the local `x` is now in scope.
            long tid2 = pausedTid!.Value;
            Assert.Contains(svc.CallStack(tid2).Frames, f => f.Method.Contains("Work"));
            Assert.Contains(svc.Locals(tid2, 0).Locals, l => l.Name == "x");
        }
        finally { svc.Detach(); }
    }
}
