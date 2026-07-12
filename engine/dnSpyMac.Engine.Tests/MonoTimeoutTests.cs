using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Mono.Debugger.Soft;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// The Mono half of the deadlock fix, proven against a real target.
///
/// SIGSTOP freezes the debuggee: the process stays resident and its socket stays open, but the SDB agent never
/// answers again. That is exactly the case `disconnected_check()` CANNOT catch — and the case that used to block
/// an SDB read forever inside RpcApi's process-wide semaphore, freezing the whole engine rather than just the
/// debugger.
///
/// Drives the vendored patch (VirtualMachine.SetReplyTimeout) directly, with a SHORT bound so the test is quick;
/// MonoDebugSession.Attach opts in at 10 s in production. Two of the three patched waits are executed here:
/// ThreadMirror.GetFrames (the async-callback WaitAny) and Connection.SendReceive (the monitor wait).
/// VirtualMachine.GetThreads' WaitAny is the same shape as GetFrames' and is patched identically, but it cannot be
/// forced to time out here: it is served from `threadCache` after the first (healthy) call.
public class MonoTimeoutTests
{
    private static string? Which(string tool)
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
           .Select(d => string.IsNullOrEmpty(d) ? null : Path.Combine(d, tool))
           .FirstOrDefault(p => p != null && File.Exists(p));

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start(); int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return port;
    }

    // macOS/BSD signal numbers. This repo is macOS-only; Linux differs (SIGSTOP=19, SIGCONT=18), so if this test
    // is ever ported, these must be conditioned on the platform.
    private const int SIGSTOP = 17;
    private const int SIGCONT = 19;

    // Signal the target with kill(2) DIRECTLY — deliberately NOT `Process.Start("/bin/kill", …) + WaitForExit()`.
    // That spawns a CHILD process, and .NET's Unix child-reaping then makes WaitForExit() on that child block
    // INDEFINITELY as soon as a SIBLING child (our mono target) is stopped: the SIGSTOP itself lands (the target
    // really does go to state T), but the helper never returns, so the test hangs BEFORE it reaches a single
    // assertion below — a wedge test that wedges the test runner instead of the target. Measured twice while
    // developing this: 656 s and 176 s inside that helper, released only when the stopped child was resumed.
    // kill(2) spawns nothing and returns in ~1 ms.
    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [Fact]
    public void A_wedged_target_times_out_instead_of_blocking_forever()
    {
        var mono = Which("mono"); var mcs = Which("mcs");
        if (LiveTarget.Missing(("mono", mono), ("mcs", mcs))) return;

        var dir = Path.Combine(Path.GetTempPath(), "dnspy-wedge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, "Debuggee.cs");
        var exe = Path.Combine(dir, "Debuggee.exe");
        File.WriteAllText(src, """
            using System.Threading;
            static class Debuggee {
                static void Main() {
                    while (true) { Thread.Sleep(50); }
                }
            }
            """);

        Process? target = null;
        VirtualMachine? vm = null;
        try
        {
            var compile = Process.Start(new ProcessStartInfo(mcs!, $"-debug -out:\"{exe}\" \"{src}\"") { UseShellExecute = false })!;
            Assert.True(compile.WaitForExit(60_000) && compile.ExitCode == 0, "mcs failed");

            int port = FreePort();
            target = Process.Start(new ProcessStartInfo(mono!,
                $"--debugger-agent=transport=dt_socket,server=y,suspend=y,address=127.0.0.1:{port} \"{exe}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;

            for (int k = 0; k < 60 && vm == null; k++)
            {
                try { vm = VirtualMachineManager.Connect(new IPEndPoint(IPAddress.Loopback, port)); }
                catch { Thread.Sleep(100); }
            }
            Assert.NotNull(vm);

            // Healthy round-trip FIRST, still at the library's default (infinite) bound — so a slow first command
            // on a cold VM can never make this test flake. That the bound is invisible when healthy is proven at
            // the production 10 s by the live Mono suite, not by racing a 700 ms clock here.
            var threads = vm!.GetThreads();
            Assert.NotEmpty(threads);

            vm.SetReplyTimeout(700);   // production is 10_000 (MonoDebugSession.Attach); short here to stay quick

            // WEDGE IT: alive, socket open, never answers again.
            Assert.Equal(0, kill(target.Id, SIGSTOP));

            var sw = Stopwatch.StartNew();
            // ThreadMirror.GetFrames — the async-callback WaitAny. First fetch for this ThreadMirror, so it really
            // does go to the wire (a cached fetch would return instantly and prove nothing).
            Assert.Throws<TimeoutException>(() => threads[0].GetFrames());
            // Connection.SendReceive — the monitor wait. An empty result would be fine; we assert on the throw.
            Assert.Throws<TimeoutException>(() => vm.GetTypes("Debuggee", false));
            sw.Stop();

            // Two bounded waits at 700 ms each. Generous ceiling: the claim is BOUNDED, not fast. Before the patch
            // the first line above never returned — and it would have been holding the engine's RPC semaphore.
            Assert.True(sw.ElapsedMilliseconds < 5_000,
                $"the wedged reads took {sw.ElapsedMilliseconds} ms — a bound is not holding");

            // UN-WEDGE: the connection heals — a timeout must not corrupt it (the only residue is one stale entry
            // in reply_packets, which is the documented accepted minor). A generous bound for the healed call, so
            // this assertion is about CORRECTNESS, not about winning a race with a just-resumed process.
            kill(target.Id, SIGCONT);
            vm.SetReplyTimeout(5_000);
            vm.GetTypes("Debuggee", false);   // must not throw
        }
        finally
        {
            if (target is { HasExited: false })
            {
                try { kill(target.Id, SIGCONT); } catch { }   // never leave a STOPPED process behind
                try { target.Kill(true); } catch { }
            }
            try { vm?.Detach(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
