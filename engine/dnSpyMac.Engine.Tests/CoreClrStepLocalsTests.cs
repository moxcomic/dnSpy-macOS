using dnlib.DotNet;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// M3b-3 end-to-end: at a CoreCLR breakpoint in Program.Work, read LOCALS (the param `a`), then STEP OVER
/// and assert the state CYCLED (a "running" between the two "paused") and that the locals are RE-READ at the new
/// stop. Self-skips without netcoredbg / fixture.
///
/// WHAT THE CYCLE ASSERTION DOES AND DOES NOT PROVE — read this before "simplifying" CoreClrDebugSession.Step:
///   • IT DOES prove the OBSERVABLE BEHAVIOUR the app depends on: the state genuinely cycles paused→running→paused.
///     That is exactly what `.onChange(of: debug.state)` needs in order to refresh the Variables tree and the
///     paused-line highlight — the hook fires only on a CHANGE, and SetState dedupes a same-state transition, so a
///     step that went Paused→Paused would leave the app stale.
///   • IT DOES NOT pin Step's explicit `SetState(DebugState.Running, null)`. netcoredbg emits its own `continued`
///     BEFORE the step response and before `stopped`, and DapClient's read-pump is a SINGLE strict-FIFO thread: the
///     pump publishes "running" off that event, and the Spin(paused) below cannot return until that same thread has
///     processed the LATER `stopped`. So "running" is already in the captured list from the vendor's event alone —
///     DELETING Step's explicit publish would leave this test, and the whole suite, GREEN.
/// The explicit publish is nonetheless kept DELIBERATELY (see the note on Step): it guarantees the transition by
/// construction, independent of vendor behaviour, and covers any step variant where `continued` is not emitted.
/// Pinning it would require a fake DAP adapter that withholds `continued`, which we do not have.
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
        // Quiet skip without the prerequisites; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("netcoredbg", netcoredbg), ("CoreDebuggee.dll", dll))) return;

        var ws = new Workspace();
        var module = ModuleDefMD.Load(dll);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var svc = new DebugService(ws, decompile: decompile);

        var work = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Work");
        var typeNodeId = NodeId.Type(i, work.DeclaringType.MDToken.Raw);
        int workLine = decompile.Decompile(typeNodeId, "csharp").Members
            .First(m => m.Id == NodeId.Member(i, work.MDToken.Raw)).Line;

        var states = new List<string>();      // EVERY debug/state, in order — `states` is the lock for BOTH fields
        long? pausedTid = null;               // the DAP thread id is a large opaque long — do NOT narrow it
        // BOTH fields are written on the DAP read-pump thread (Notify fires synchronously out of SetState) and read
        // here on the test thread, so BOTH must be touched under the same lock. `pausedTid` especially: a `long?` is
        // a 16-byte struct — two stores, not one atomic word — so an unsynchronized read on arm64 can observe
        // HasValue:true alongside a torn/stale value of 0, and svc.Locals(0, 0) would then answer empty and fail the
        // test spuriously. These two helpers are the ONLY way the test thread touches it.
        long? Paused() { lock (states) return pausedTid; }
        void ClearPaused() { lock (states) pausedTid = null; }
        svc.Notify = (method, payload) =>
        {
            if (method == "debug/state" && payload is DebugStateEvent se)
                lock (states)
                {
                    states.Add(se.State);
                    if (se.State == "paused") pausedTid = se.ThreadId;
                }
            return Task.CompletedTask;
        };
        try
        {
            svc.SetBreakpoint(typeNodeId, workLine + 1);
            var attach = svc.Launch(dll, "coreclr");
            Assert.True(attach.Ok, attach.Error);
            Assert.True(Spin(() => Paused() != null), "target never paused (stop-at-entry)");

            ClearPaused();                             // consume the entry stop; the next Paused is the BP hit
            svc.Resume();
            Assert.True(Spin(() => Paused() != null), "breakpoint never hit within ~15s");
            long tid = Paused()!.Value;

            // (a) LOCALS at the breakpoint: the param `a` is in scope at Work's entry.
            var locals = svc.Locals(tid, 0).Locals;
            Assert.Contains(locals, l => l.Name == "a");

            // (b) STEP OVER: the state must CYCLE (a "running" between the paused states) — the app's Variables
            //     refresh + paused-line highlight ride `.onChange(of: debug.state)`, which only fires on a CHANGE,
            //     and SetState dedupes same-state. Snapshot the log and consume the BP stop in ONE lock, so no
            //     event can slip between the two.
            int before;
            lock (states) { before = states.Count; pausedTid = null; }
            svc.Step(tid, StepKind.Over);
            Assert.True(Spin(() => Paused() != null), "step never landed (no new paused)");
            string[] after;
            lock (states) after = states.Skip(before).ToArray();
            // The cycle happened. NOTE: this does NOT pin Step's explicit SetState(Running) — netcoredbg's own
            // `continued` satisfies it too, so deleting that line keeps this green. See the class doc.
            Assert.Contains("running", after);
            Assert.Contains("paused", after);

            // The step landed inside Work, and the locals were RE-READ at the NEW stop — i.e. the frame-id map was
            // rebuilt for the post-step suspension. NOT "`x` newly appeared": MEASURED, `x` is ALREADY visible back
            // at the breakpoint (the scope reports namedVariables:2 = {a, x}). The assertion still earns its place —
            // a mutation test showed it distinguishes Work's locals from Main's.
            long tid2 = Paused()!.Value;
            Assert.Contains(svc.CallStack(tid2).Frames, f => f.Method.Contains("Work"));
            Assert.Contains(svc.Locals(tid2, 0).Locals, l => l.Name == "x");
        }
        finally { svc.Detach(); }
    }
}
