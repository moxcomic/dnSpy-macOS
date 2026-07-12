using System.Text.Json;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// M3a spike: prove the CoreCLR/netcoredbg/DAP path end to end — launch CoreDebuggee under netcoredbg,
/// set a breakpoint, hit it, read the stack. Self-skips without the fetched netcoredbg / built fixture.
/// The DAP request/argument/event shapes below were reconciled against the live netcoredbg 3.2.0-1
/// adapter (see docs/debug-coreclr-dap.md); the one non-obvious rule the adapter enforces is that
/// stackTrace's threadId MUST be the opaque id carried by the `stopped` event (threadId=1 is rejected).
public class CoreClrDapSpikeTests
{
    // Walk up from the test bin dir to the repo root (the dir containing the `engine` + `fixtures` dirs).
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
    public void Spike_launches_hits_breakpoint_reads_stack()
    {
        string root = RepoRoot();
        string netcoredbg = Path.Combine(root, "engine/vendor/netcoredbg/netcoredbg");
        string dll = Path.Combine(root, "fixtures/CoreDebuggee/bin/Debug/net10.0/CoreDebuggee.dll");
        string programCs = Path.Combine(root, "fixtures/CoreDebuggee/Program.cs");
        // Quiet skip without the prerequisites; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("netcoredbg", netcoredbg), ("CoreDebuggee.dll", dll))) return;

        var dap = new DapClient(netcoredbg);
        bool initialized = false, stopped = false;
        long threadId = 0;
        // Pump-thread handler: flags + threadId capture ONLY. Never block here (no Request().Wait()) —
        // this runs on the DAP read pump, so a synchronous request would deadlock the response it awaits.
        dap.OnEvent += (ev, body) =>
        {
            if (ev == "initialized") initialized = true;
            else if (ev == "stopped")
            {
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("threadId", out var t)) threadId = t.GetInt64();
                stopped = true;
            }
        };
        try
        {
            dap.Start();
            dap.Request("initialize", new { clientID = "dnspy", adapterID = "coreclr", linesStartAt1 = true, columnsStartAt1 = true, pathFormat = "path" }).Wait(10_000);
            dap.Request("launch", new { program = dll, stopAtEntry = false }).Wait(10_000);
            Assert.True(Spin(() => initialized, 100), "no 'initialized' event from netcoredbg");
            dap.Request("setBreakpoints", new { source = new { path = programCs }, breakpoints = new[] { new { line = 5 } } }).Wait(10_000);   // Program.cs:5 == `x = x + 1;`
            dap.Request("configurationDone").Wait(10_000);

            Assert.True(Spin(() => stopped, 300), "breakpoint never hit (no 'stopped' event within ~15s)");
            var st = dap.Request("stackTrace", new { threadId }).Result;   // threadId from the 'stopped' event, not 1
            Assert.Equal(JsonValueKind.Object, st.ValueKind);
            var frames = st.GetProperty("stackFrames");
            bool inProgram = false;
            foreach (var f in frames.EnumerateArray())
                if (f.TryGetProperty("source", out var src) && src.TryGetProperty("path", out var p)
                    && (p.GetString() ?? "").EndsWith("Program.cs", StringComparison.OrdinalIgnoreCase))
                    inProgram = true;
            Assert.True(inProgram, "stopped, but no stack frame in Program.cs");
        }
        finally { dap.Dispose(); }
    }
}
