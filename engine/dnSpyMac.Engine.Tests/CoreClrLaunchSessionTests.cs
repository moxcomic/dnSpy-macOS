using dnlib.DotNet;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// M3b-1 end-to-end: launch CoreDebuggee under netcoredbg via DebugService (CoreCLR backend), stop at
/// entry, and read a NAVIGABLE call stack (an enriched frame with a non-null NodeId — the frame seam).
/// Self-skips without the fetched netcoredbg / built fixture. DAP shapes reconciled live (docs/debug-coreclr-dap.md).
public class CoreClrLaunchSessionTests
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
    public void Launch_coreclr_stops_at_entry_with_a_navigable_call_stack()
    {
        string root = RepoRoot();
        string netcoredbg = Path.Combine(root, "engine/vendor/netcoredbg/netcoredbg");
        string dll = Path.Combine(root, "fixtures/CoreDebuggee/bin/Debug/net10.0/CoreDebuggee.dll");
        // Quiet skip without the prerequisites; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("netcoredbg", netcoredbg), ("CoreDebuggee.dll", dll))) return;

        var ws = new Workspace();
        ws.Add(ModuleDefMD.Load(dll));
        var svc = new DebugService(ws);

        object gate = new();       // the lock for the WHOLE notify payload — every field the callback writes
        long? pausedTid = null;    // the DAP thread id is a large opaque long — do NOT narrow it
        // `pausedTid` is written on the DAP read-pump thread (Notify fires synchronously out of SetState) and read
        // here on the test thread, so BOTH sides take `gate`. It MUST be locked: a `long?` is a 16-byte struct — two
        // stores, not one atomic word — so an unsynchronized read on arm64 can observe HasValue:true alongside a
        // torn/stale value of 0, and svc.CallStack(0) would then answer no frames and fail this test spuriously.
        // This helper is the ONLY way the test thread touches the field; the lock wraps the whole callback body so a
        // field added to it later is covered by construction. Same shape as CoreClrBreakpointTests /
        // CoreClrStepLocalsTests — all three live tests read their cross-thread state exactly this way.
        long? Paused() { lock (gate) return pausedTid; }
        svc.Notify = (method, payload) =>
        {
            lock (gate)
            {
                if (method == "debug/state" && payload is DebugStateEvent e && e.State == "paused") pausedTid = e.ThreadId;
            }
            return Task.CompletedTask;
        };
        try
        {
            var attach = svc.Launch(dll, "coreclr");
            Assert.True(attach.Ok, attach.Error);
            Assert.True(Spin(() => Paused() != null), "target never reached Paused (stop-at-entry) within ~15s");

            Assert.NotEmpty(svc.Threads().Threads);

            var stack = svc.CallStack(Paused()!.Value).Frames;
            Assert.NotEmpty(stack);
            // The seam: at least one frame resolves to a CoreDebuggee member (non-null member: nodeId).
            Assert.Contains(stack, fr => fr.NodeId != null && fr.NodeId.StartsWith("member:"));
        }
        finally { svc.Detach(); }
    }
}
