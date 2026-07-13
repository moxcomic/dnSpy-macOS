using System.Diagnostics;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// THE regression guard for the deadlock this slice exists to remove. A netcoredbg that has stopped serving us can
/// be sick in three INDEPENDENT ways, no one of which catches the others' bug — hence three facts and three
/// different fake adapters:
///
///   • ALIVE AND SILENT (`exec cat` — reads stdin forever, never answers). Every CoreCLR read awaited its DAP
///     response with an UNBOUNDED `.Result`. Fixed by CoreClrDebugSession's bounded WaitBounded.
///   • ALIVE AND DEAF (`exec sleep 3600` — never reads stdin at all). The pipe buffer fills and the WRITE blocks
///     forever, before any response is ever awaited. Fixed by DapClient's dap-write-pump.
///   • CRASHED, LEAVING A CHILD THAT STILL HOLDS OUR PIPES (`sleep 3600 & exec true`) — what a real netcoredbg
///     leaves behind, because it spawns the debuggee without CLOEXEC on its own stdio. The adapter is GONE, yet
///     there is no EOF and no EPIPE, so BOTH PUMPS ARE BLIND TO THE CRASH and every request waits out its full
///     bound. Fixed by DapClient.Start's `Exited` hook — the process itself is the only reliable death signal.
///     (A CHILDLESS corpse — a bare `exec true` — closes both pipe ends at once and so CANNOT catch this; it was
///     the previous shape of that fact, and it stayed green while production burned the full bound on every read.)
///
/// All three run inside RpcApi.Guarded's process-wide SemaphoreSlim(1,1), so ANY of them froze the WHOLE engine
/// (assembly tree, decompile, search, analyze) and not just debugging.
///
/// Deterministic — no netcoredbg, no fixture, no live target, so none needs a LiveTarget guard.
///
/// EVERY BLOCKING SECTION BELOW RUNS ON A WORKER, BOUNDED — THE `finally`s INCLUDED. That shape is deliberate and
/// must be kept: the bug each fact guards is a HANG, and a fact that hangs does not fail — it burns the CI job's
/// timeout and reports nothing, which is a guard that tells you least exactly when you need it most. On a worker,
/// the regression comes back RED with a diagnostic instead. `[Fact(Timeout=…)]` will NOT do this job: xunit 2.9.2
/// rejects it on a synchronous fact ("Tests marked with Timeout are only supported for async tests"). The worker
/// bounds are LOOSER than each fact's own stopwatch ceiling on purpose, so a merely-slow run fails on the ceiling's
/// specific message and only a true hang trips the worker bound.
///
/// THE CLEANUP IS A BLOCKING SECTION TOO, and bounding only the test bodies is NOT enough — MEASURED, and the reason
/// the `finally`s below look the way they do. Put the write back on the caller's thread and the deaf fact's send
/// assertion fires correctly… and then a bare `s.Dispose()` in its `finally` parks FOREVER, because Dispose's first
/// act is to queue a `disconnect` and that Send blocks behind the very `lock (stdin)` the wedged sender is holding.
/// The fact then reports NOTHING AT ALL — the whole failure mode we are trying to eliminate, moved four lines down.
/// (Sampled: one thread in `SystemNative_Write` → `__write_nocancel`, run killed at 60 s with no result.) So the
/// `finally`s bound Dispose on a worker too — and deliberately do NOT assert on it, because they also run on the
/// failure paths, where a throw here would MASK the body's real diagnostic with a symptom of it.
///
/// WHAT THE FIRST FACT EXECUTES, EXACTLY (do not overstate it): of the four converted read sites it drives three —
/// `threads` (Threads), `stackTrace` (CallStack), and `variables` (ExpandValue → ReadVariables). It CANNOT reach
/// the fourth, `scopes`: Locals only issues `scopes` once it holds a frame id, and a frame id can only come from
/// a SUCCESSFUL stackTrace — which a wedged adapter never gives. So Locals is proven to return empty quickly (its
/// user-visible contract, and the assertion below), but its `scopes` call is bounded by construction — the same
/// WaitBounded helper — rather than by this test.
public class CoreClrTimeoutTests
{
    // One convention for all three fakes (a shell script, marked executable) — File.SetUnixFileMode, never a shell-out
    // to /bin/chmod with an unquoted path and an unchecked exit code.
    private static string FakeAdapter(string body)
    {
        string script = Path.Combine(Path.GetTempPath(), $"fake-dap-{Guid.NewGuid():N}.sh");
        File.WriteAllText(script, body);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    [Fact]
    public void Reads_degrade_to_empty_on_an_unresponsive_adapter_instead_of_hanging()
    {
        string script = FakeAdapter("#!/bin/sh\nexec cat\n");

        // Short bounds via the test seam. Production is (15_000, 5_000); the code path under test is identical.
        var s = new CoreClrDebugSession(script, handshakeTimeoutMs: 300, requestTimeoutMs: 200);
        try
        {
            // The handshake was already bounded (M3b-1), so Launch fails fast — but the subprocess and the DAP
            // read-pump ARE up and wedged, which is the state the reads below must survive.
            Assert.Throws<Exception>(() => s.Launch("/no/such/program.dll"));

            // ON A WORKER, BOUNDED (see the class doc): reintroduce an unbounded `.Result` in WaitBounded and these
            // reads never return — this fact must then go RED, not hang. The stopwatch lives INSIDE the worker so it
            // times the reads themselves and not the threadpool's scheduling of them.
            var reads = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                Assert.Empty(s.Threads());          // was: unbounded .Result on "threads"
                Assert.Empty(s.CallStack(1));       // was: unbounded .Result on "stackTrace"
                Assert.Empty(s.Locals(1, 0));       // reaches stackTrace, bails on frameId -1 → empty (see class doc)
                Assert.Empty(s.ExpandValue("1"));   // was: unbounded .Result on "variables"
                sw.Stop();
                return sw.ElapsedMilliseconds;
            });
            Assert.True(reads.Wait(10_000),
                "the wedged reads never came back — a read bound is not holding (an unbounded .Result is back)");
            long ms = reads.Result;                 // Wait returned true ⇒ settled; a failed Assert above already threw

            // Each wedged read is bounded by requestTimeoutMs (200 ms); Locals costs one. A generous ceiling on
            // purpose — the claim is BOUNDED, not fast. Before the fix, the first line above never returned.
            Assert.True(ms < 3_000, $"the reads took {ms} ms — a bound is not holding");

            // …and a FLOOR, which is NOT noise — DO NOT DELETE IT. The ceiling alone does not prove that the TIMEOUT
            // is what made these calls return. Add an early-out later (say `if (State != DebugState.Paused) return
            // Array.Empty<…>();` at the top of Threads) and every assertion above still passes — instantly, without
            // executing a single wedged read — leaving a green test guarding nothing. The floor is what fails then.
            // Four wedged reads DO happen here (threads, stackTrace, stackTrace again via Locals, variables), each
            // parked for the full 200 ms bound; MEASURED at 205–206 ms apiece, so ~820 ms in total and 600 ms is a
            // safe floor. Anything under it means the reads stopped being wedged reads.
            Assert.True(ms >= 600,
                $"the reads took only {ms} ms — four 200 ms bounds cannot ALL have been waited out, "
                + "so these calls are no longer exercising the wedged-read path this test exists to guard");
        }
        finally
        {
            DisposeBounded(s);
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
    /// quadratically — 200 calls are ~600 KB, about ten times the buffer. Put the write back on the caller's thread
    /// and the loop below wedges partway through (~65 calls in, the moment the buffer fills) — on the worker, that
    /// comes back as a RED failure with the message below rather than as a hung CI job.
    [Fact]
    public void Writes_never_block_the_caller_on_an_adapter_that_does_not_read_its_stdin()
    {
        string script = FakeAdapter("#!/bin/sh\nexec sleep 3600\n");

        var s = new CoreClrDebugSession(script, handshakeTimeoutMs: 300, requestTimeoutMs: 200);
        try
        {
            // Fails fast on the bounded handshake, as in the first fact — but the subprocess and both DAP pumps are up,
            // and this adapter is now silently swallowing everything we send it into a pipe it will never drain.
            Assert.Throws<Exception>(() => s.Launch("/no/such/program.dll"));

            // Overflow the pipe several times over. THE SEND ITSELF IS THE ASSERTION: this loop returning at all is
            // what proves the write left the caller's thread. (With the write back on the caller it never gets past ~65,
            // and parks in write(2) forever — hence the worker.)
            var loop = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 200; i++) s.SetBreakpoint($"Type{i}", 0, -1, $"Method{i}");
                sw.Stop();
                return sw.ElapsedMilliseconds;
            });
            Assert.True(loop.Wait(10_000),
                "200 sends against a deaf adapter never returned — the write is back on the caller's thread");
            Assert.True(loop.Result < 3_000,
                $"200 sends against a deaf adapter took {loop.Result} ms — the write is back on the caller's thread");

            // And with the pipe long since full, a READ still comes back on its bound rather than blocking on the
            // unsendable request. Empty, quickly — the same degrade-and-release-the-gate contract as the first fact.
            var read = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                Assert.Empty(s.Threads());
                sw.Stop();
                return sw.ElapsedMilliseconds;
            });
            Assert.True(read.Wait(10_000),
                "the read never came back against a deaf adapter — a bound is not holding");
            long ms = read.Result;
            Assert.True(ms < 3_000, $"the read took {ms} ms against a deaf adapter — a bound is not holding");
            // Floor, for the same reason as the first fact's (see there): without it an early-out in Threads would keep
            // this green while executing nothing. The one wedged read above is bounded at 200 ms, so 150 ms is a safe
            // floor — it cannot have gone through the timeout in less.
            Assert.True(ms >= 150,
                $"the read returned in {ms} ms — too fast to have waited out the 200 ms bound, "
                + "so it is no longer exercising the path this test guards");

            // And DISPOSE must not hang either — against THIS adapter it is the likeliest thing to, so it is a claim
            // worth asserting rather than a cleanup worth ignoring. It is bounded BY CONSTRUCTION (queue the disconnect
            // → CompleteAdding → Join(500) → Kill regardless), and the Kill is what finally frees the write pump parked
            // in write(2). Asserted HERE, in the body, and not in the `finally`: a throw from a `finally` would mask the
            // body's real diagnostic (see the class doc).
            Assert.True(Task.Run(s.Dispose).Wait(10_000),
                "Dispose never returned against a deaf adapter — it must stay bounded (queue the disconnect → "
                + "CompleteAdding → bounded Join → Kill REGARDLESS; the Kill is what frees the parked write pump). "
                + "If the sends above failed too, the write is back on the caller's thread and Dispose is now parked "
                + "behind the same lock the wedged sender holds.");
        }
        finally
        {
            DisposeBounded(s);   // idempotent: on the happy path the body above already disposed
            try { File.Delete(script); } catch { }
        }
    }

    /// The CRASHED adapter — the case neither fake above can reach, and the everyday one: netcoredbg dies while the
    /// target is paused, so — being dead — it sends no `exited`/`terminated` event, SetState(Exited) never fires, and
    /// the app happily stays `.paused` with a live session. Every subsequent click (a stack frame → `debug/locals`,
    /// the threads list, a step) issues a DAP request into a corpse, and every one of them must fail INSTANTLY.
    ///
    /// THE FAKE MUST LEAVE A CHILD BEHIND, AND THAT IS THE WHOLE POINT OF IT — do not "simplify" it back to a bare
    /// `exec true`. A childless corpse closes BOTH pipe ends the instant it dies, so the write pump takes an EPIPE and
    /// tears down, and the bug HIDES: the fact goes green while production stays broken. A REAL crashed netcoredbg
    /// NEVER looks like that, because it spawns the debuggee WITHOUT CLOEXEC on its own stdio — the debuggee therefore
    /// holds DUPS OF BOTH OUR PIPES (MEASURED with lsof: its fd13/fd14 are the same pipe devices as netcoredbg's
    /// fd0/fd1) and keeps them open after netcoredbg is gone. So there is NO EOF (the read pump parks in read(2)
    /// forever) and NO EPIPE (the write pump never dies, never CompleteAdding()s, and Send goes on returning true).
    /// Both pumps are blind to the crash, and the ONLY thing that can still see it is the PROCESS itself — hence
    /// DapClient.Start's `Exited` hook, which this fact is the guard for. Remove that hook and the reads below burn
    /// the full bound apiece (VERIFIED: 8004 ms, all sixteen at the 500 ms bound) exactly as a real crash does
    /// (MEASURED against a real netcoredbg, kill -9 at the entry stop, 2 s bound: 8/8 reads at the full bound,
    /// 16024 ms → 1 ms once hooked).
    ///
    /// Requests left pending against that corpse sit there until the caller's bound expires, with RpcApi.Guarded's
    /// process-wide semaphore held for every one of them — so the assembly tree, decompile and search freeze for 5 s
    /// per click, over and over.
    ///
    /// The ceiling here is the whole assertion, and it is deliberately below ONE bound: sixteen reads together must
    /// cost less than a single requestTimeoutMs. There is no floor — unlike the two facts above, waiting is the BUG.
    [Fact]
    public void Reads_fail_fast_on_a_crashed_adapter_instead_of_waiting_out_the_bound()
    {
        // A corpse WITH A CHILD THAT HOLDS **BOTH** OUR PIPES — what a crashed netcoredbg actually leaves behind.
        // `exec true` alone is a CHILDLESS corpse: both pipe ends close, EPIPE fires, and the bug hides (see the doc).
        //
        // `<&0` IS LOAD-BEARING — DO NOT DROP IT, AND DO NOT "SIMPLIFY" THIS TO A PLAIN `sleep 3600 &`. POSIX has a
        // trap here: the stdin of an asynchronous list in a NON-INTERACTIVE shell is assigned to /dev/null before any
        // explicit redirection. So a bare `sleep 3600 &` inherits our stdout but NOT our stdin (VERIFIED with lsof:
        // the child's fd0 is /dev/null, fd1 is our pipe) — the read end of our stdin pipe then dies with the shell,
        // the write pump takes its EPIPE after all, and the fact goes GREEN AGAINST THE BROKEN CODE. That is the very
        // trap this fact exists to escape. The explicit `<&0` overrides the /dev/null assignment, so the child holds
        // BOTH pipes (VERIFIED with lsof: fd0 and fd1 are both pipes) — exactly like netcoredbg's debuggee, which
        // inherits both because netcoredbg sets no CLOEXEC on its stdio. Now there is no EOF and no EPIPE, and only
        // the `Exited` hook can see the death. The child records its pid next to the script so the `finally` can reap
        // it — it is a deliberate orphan.
        string script = FakeAdapter("#!/bin/sh\nsleep 3600 <&0 &\necho $! > \"$0.pid\"\nexec true\n");

        var s = new CoreClrDebugSession(script, handshakeTimeoutMs: 2_000, requestTimeoutMs: 500);
        try
        {
            // ThrowsAny, not Throws: the handshake dies either as a FAULT (AggregateException — the `Exited` hook
            // faulted the in-flight `initialize` the moment the corpse was reaped, the usual case) or as a TIMEOUT
            // (Exception) if the spawn lost that race. Which one it is does not matter here; that the session is now
            // pointed at a corpse — one whose pipes are still held OPEN by its child — is the whole setup.
            Assert.ThrowsAny<Exception>(() => s.Launch("/no/such/program.dll"));

            // One UNTIMED warm-up read. The `Exited` callback lands on a threadpool thread microseconds after the
            // corpse is reaped, and Launch above has just spent its whole 2 s handshake bound waiting for a response
            // that could never come — so the teardown has long since run by the time we get here. This read absorbs
            // any residual raciness rather than letting it land on the stopwatch below.
            s.Threads();

            var reads = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 8; i++)
                {
                    Assert.Empty(s.Threads());
                    Assert.Empty(s.CallStack(1));
                }
                sw.Stop();
                return sw.ElapsedMilliseconds;
            });
            // The worker bound is the anti-hang guard only (see the class doc); the ceiling below is the real claim.
            Assert.True(reads.Wait(30_000), "the reads never came back against a CRASHED adapter — nothing can ever "
                + "complete them: the adapter is dead and neither pump can see it (its child holds our pipes open)");
            long ms = reads.Result;

            // 16 requests against a corpse, and the bound is 500 ms EACH. If nothing closed the outbox and failed the
            // pending requests, this is 8 s (VERIFIED at 8004 ms with the `Exited` hook removed); it is a few ms when
            // the hook fires, Send reports the closed outbox and Request faults the caller on the spot. Anything at or
            // above a single bound means a request waited on a response that could never come.
            Assert.True(ms < 250,
                $"16 reads against a crashed adapter took {ms} ms — with a 500 ms bound that means requests are WAITING "
                + "on responses that can never come. A crashed netcoredbg's CHILD holds both our pipes open, so neither "
                + "pump ever sees EOF or EPIPE: DapClient.Start must hook the process's own `Exited` to learn it died.");
        }
        finally
        {
            DisposeBounded(s);
            KillOrphan(script);
            try { File.Delete(script); } catch { }
        }
    }

    // Reap the `sleep` the crashed-adapter fake deliberately orphans. That child is the entire point of the fake (it
    // is what holds our pipes open, exactly as a crashed netcoredbg's debuggee does), but it OUTLIVES the shell that
    // spawned it — re-parented to launchd — so Process.Kill(entireProcessTree) on the corpse cannot reach it, and a
    // test that leaves 3600-second sleeps behind on every run is not one to ship. The script writes its child's pid to
    // "<script>.pid"; kill exactly THAT pid, never `pkill -f 'sleep 3600'` — which would also shoot the deaf fact's
    // adapter and any unrelated sleep on the developer's machine.
    private static void KillOrphan(string script)
    {
        string pidFile = script + ".pid";
        try
        {
            // Written microseconds after the spawn, and the body above has burned seconds since — but poll rather than
            // assume, so a slow machine reaps the orphan instead of leaking it.
            for (int i = 0; i < 40 && !File.Exists(pidFile); i++) Thread.Sleep(25);
            if (int.TryParse(File.ReadAllText(pidFile).Trim(), out int pid))
                using (var orphan = Process.GetProcessById(pid))   // throws if it is already gone — fine, nothing to do
                    orphan.Kill();
        }
        catch { }
        finally { try { File.Delete(pidFile); } catch { } }
    }

    // Tear the session down on a WORKER, bounded — never on the test thread, unbounded. Dispose blocks (it queues a
    // `disconnect`, joins the write pump, kills the adapter), and a blocking call in a `finally` is the one every
    // "bound the test body" fix forgets: it runs on the FAILURE paths too, so when it wedges it does not merely delay
    // the fact, it SWALLOWS it — the assertion that just failed never gets reported and CI hangs with no signal.
    // MEASURED (see the class doc): with the write on the caller's thread, this is the exact line that parked forever.
    // Deliberately NOT asserted — a throw from a `finally` would mask the body's real diagnostic with a symptom of it.
    // The deaf fact, where a wedged Dispose is a REAL risk rather than a hypothetical one, asserts it in its body.
    private static void DisposeBounded(CoreClrDebugSession s) => Task.Run(s.Dispose).Wait(10_000);
}
