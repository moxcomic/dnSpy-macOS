using System.Diagnostics;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// THE regression guard for the deadlock this slice exists to remove — BOTH halves of it, read and write.
///
/// A DEAD adapter was already safe: DapClient.ReadPump's `finally { FailAllPending(); }` faults every pending
/// request. The dangerous case is an adapter that is ALIVE and wedged, and it wedges in two independent ways —
/// hence two facts, and two DIFFERENT fake adapters, because neither one can catch the other's bug:
///
///   • ALIVE AND SILENT (`exec cat` — reads stdin forever, never answers). Every CoreCLR read awaited its DAP
///     response with an UNBOUNDED `.Result`. Fixed by CoreClrDebugSession.TryRequest's bounded Wait.
///   • ALIVE AND DEAF (`exec sleep 3600` — never reads stdin at all). The pipe buffer fills and the WRITE blocks
///     forever, before any response is ever awaited. Fixed by DapClient's dap-write-pump.
///
/// Both run inside RpcApi.Guarded's process-wide SemaphoreSlim(1,1), so EITHER one froze the WHOLE engine
/// (assembly tree, decompile, search, analyze) and not just debugging.
///
/// Deterministic — no netcoredbg, no fixture, no live target, so neither needs a LiveTarget guard.
///
/// WHAT THE FIRST FACT EXECUTES, EXACTLY (do not overstate it): of the four converted read sites it drives three —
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

            // …and a FLOOR, which is NOT noise — DO NOT DELETE IT. The ceiling alone does not prove that the TIMEOUT
            // is what made these calls return. Add an early-out later (say `if (State != DebugState.Paused) return
            // Array.Empty<…>();` at the top of Threads) and every assertion above still passes — instantly, without
            // executing a single wedged read — leaving a green test guarding nothing. The floor is what fails then.
            // Four wedged reads DO happen here (threads, stackTrace, stackTrace again via Locals, variables), each
            // parked for the full 200 ms bound; MEASURED at 205–206 ms apiece, so ~820 ms in total and 600 ms is a
            // safe floor. Anything under it means the reads stopped being wedged reads.
            Assert.True(sw.ElapsedMilliseconds >= 600,
                $"the reads took only {sw.ElapsedMilliseconds} ms — four 200 ms bounds cannot ALL have been waited out, "
                + "so these calls are no longer exercising the wedged-read path this test exists to guard");
        }
        finally
        {
            s.Dispose();
            try { File.Delete(script); } catch { }
        }
    }

    /// The WRITE half — and the one `exec cat` structurally CANNOT catch.
    ///
    /// `cat` DRAINS stdin, so its pipe never fills and every write returns immediately; it only ever wedges the READ
    /// side. `sleep` never reads stdin AT ALL — which is precisely what a hung or SIGSTOPped netcoredbg looks like —
    /// so the OS pipe buffer (64 KB) fills and the next write(2) blocks FOREVER. That write used to happen on the
    /// CALLER's thread, holding `lock (stdin)`, INSIDE RpcApi.Guarded's process-wide semaphore and BEFORE TryRequest
    /// ever reached its bounded Wait — so the read bound could not save it, and one deaf adapter froze every engine
    /// RPC. DapClient now hands the frame to the dap-write-pump thread, so a caller only ever waits on the RESPONSE,
    /// which IS bounded.
    ///
    /// Filling the pipe takes volume, and SetBreakpoint is the natural way to get it: DAP setFunctionBreakpoints
    /// REPLACES the whole set, so every call re-sends every breakpoint registered so far and the frames grow
    /// quadratically — 200 calls are ~600 KB, about ten times the buffer. Before the fix this test does not fail, it
    /// HANGS: the loop below wedges partway through (~65 calls in, the moment the buffer fills), and Dispose then
    /// wedges too, behind the same `lock (stdin)`.
    [Fact]
    public void Writes_never_block_the_caller_on_an_adapter_that_does_not_read_its_stdin()
    {
        string script = Path.Combine(Path.GetTempPath(), $"deaf-dap-{Guid.NewGuid():N}.sh");
        File.WriteAllText(script, "#!/bin/sh\nexec sleep 3600\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var s = new CoreClrDebugSession(script, handshakeTimeoutMs: 300, requestTimeoutMs: 200);
        try
        {
            // Fails fast on the bounded handshake, as in the first fact — but the subprocess and both DAP pumps are up,
            // and this adapter is now silently swallowing everything we send it into a pipe it will never drain.
            Assert.Throws<Exception>(() => s.Launch("/no/such/program.dll"));

            // Overflow the pipe several times over. THE SEND ITSELF IS THE ASSERTION: this loop returning at all is
            // what proves the write left the caller's thread. (Pre-fix it never gets past ~65.)
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 200; i++) s.SetBreakpoint($"Type{i}", 0, -1, $"Method{i}");
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 3_000,
                $"200 sends against a deaf adapter took {sw.ElapsedMilliseconds} ms — the write is back on the caller's thread");

            // And with the pipe long since full, a READ still comes back on its bound rather than blocking on the
            // unsendable request. Empty, quickly — the same degrade-and-release-the-gate contract as the first fact.
            sw.Restart();
            Assert.Empty(s.Threads());
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 3_000,
                $"the read took {sw.ElapsedMilliseconds} ms against a deaf adapter — a bound is not holding");
            // Floor, for the same reason as the first fact's (see there): without it an early-out in Threads would keep
            // this green while executing nothing. The one wedged read above is bounded at 200 ms, so 150 ms is a safe
            // floor — it cannot have gone through the timeout in less.
            Assert.True(sw.ElapsedMilliseconds >= 150,
                $"the read returned in {sw.ElapsedMilliseconds} ms — too fast to have waited out the 200 ms bound, "
                + "so it is no longer exercising the path this test guards");
        }
        finally
        {
            // Bounded by construction now (queue the disconnect → CompleteAdding → Join(500) → Kill regardless), so
            // this cannot hang even though the write pump is parked in write(2) forever. The Kill is what frees it.
            s.Dispose();
            try { File.Delete(script); } catch { }
        }
    }
}
