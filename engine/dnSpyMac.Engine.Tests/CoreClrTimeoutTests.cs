using System.Diagnostics;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// THE regression guard for the deadlock this slice exists to remove.
///
/// A DEAD adapter was already safe: DapClient.ReadPump's `finally { FailAllPending(); }` faults every pending
/// request. The dangerous case is an adapter that is ALIVE and SILENT — every CoreCLR read awaited its DAP
/// response with an UNBOUNDED `.Result`, and those reads run inside RpcApi.Guarded's process-wide
/// SemaphoreSlim(1,1), so ONE wedged netcoredbg froze the WHOLE engine (assembly tree, decompile, search,
/// analyze), not just debugging. `#!/bin/sh\nexec cat` IS that adapter: it reads stdin forever and never answers.
///
/// Deterministic — no netcoredbg, no fixture, no live target, so it needs no LiveTarget guard.
///
/// WHAT THIS EXECUTES, EXACTLY (do not overstate it): of the four converted sites it drives three —
/// `threads` (Threads), `stackTrace` (CallStack), and `variables` (ExpandValue → ReadVariables). It CANNOT reach
/// the fourth, `scopes`: Locals only issues `scopes` once it holds a frame id, and a frame id can only come from
/// a SUCCESSFUL stackTrace — which a wedged adapter never gives. So Locals is proven to return empty quickly (its
/// user-visible contract, and the assertion below), but its `scopes` call is bounded by construction — the same
/// TryRequest helper — rather than by this test.
public class CoreClrTimeoutTests
{
    [Fact]
    public void Reads_degrade_to_empty_on_an_unresponsive_adapter_instead_of_hanging()
    {
        string script = Path.Combine(Path.GetTempPath(), $"wedged-dap-{Guid.NewGuid():N}.sh");
        File.WriteAllText(script, "#!/bin/sh\nexec cat\n");
        using (var chmod = Process.Start("/bin/chmod", $"+x {script}")) chmod!.WaitForExit();

        // Short bounds via the test seam. Production is (15_000, 5_000); the code path under test is identical.
        var s = new CoreClrDebugSession(script, handshakeTimeoutMs: 300, requestTimeoutMs: 200);
        try
        {
            // The handshake was already bounded (M3b-1), so Launch fails fast — but the subprocess and the DAP
            // read-pump ARE up and wedged, which is the state the reads below must survive.
            Assert.Throws<Exception>(() => s.Launch("/no/such/program.dll"));

            var sw = Stopwatch.StartNew();
            Assert.Empty(s.Threads());          // was: unbounded .Result on "threads"
            Assert.Empty(s.CallStack(1));       // was: unbounded .Result on "stackTrace"
            Assert.Empty(s.Locals(1, 0));       // reaches stackTrace, bails on frameId -1 → empty (see class doc)
            Assert.Empty(s.ExpandValue("1"));   // was: unbounded .Result on "variables"
            sw.Stop();

            // Each wedged read is bounded by requestTimeoutMs (200 ms); Locals costs one. A generous ceiling on
            // purpose — the claim is BOUNDED, not fast. Before the fix, the first line above never returned.
            Assert.True(sw.ElapsedMilliseconds < 3_000,
                $"the reads took {sw.ElapsedMilliseconds} ms — a bound is not holding");
        }
        finally
        {
            s.Dispose();
            try { File.Delete(script); } catch { }
        }
    }
}
