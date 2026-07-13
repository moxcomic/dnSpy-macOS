using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// Real SDB round-trip against a live Mono VM on loopback. Self-skips when `mono`/`mcs` aren't on PATH
/// (so CI without a Mono runtime stays green). Proves: attach → Running, Suspend → Paused + a call
/// stack containing the debuggee's known method with a non-zero metadata token, Resume, Detach.
public class MonoAttachIntegrationTests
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

    [Fact]
    public void Real_mono_attach_reads_a_frame()
    {
        var mono = Which("mono"); var mcs = Which("mcs");
        // Quiet skip without a Mono runtime; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("mono", mono), ("mcs", mcs))) return;

        var dir = Path.Combine(Path.GetTempPath(), "dnspy-sdb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, "Debuggee.cs");
        var exe = Path.Combine(dir, "Debuggee.exe");
        File.WriteAllText(src, """
            using System.Threading;
            static class Debuggee {
                static void Spin() { while (true) { Thread.Sleep(50); } }
                static void Main() { Spin(); }
            }
            """);

        Process? target = null;
        MonoDebugSession? session = null;
        try
        {
            var compile = Process.Start(new ProcessStartInfo(mcs, $"-debug -out:\"{exe}\" \"{src}\"") { UseShellExecute = false })!;
            Assert.True(compile.WaitForExit(60_000) && compile.ExitCode == 0, "mcs failed");

            int port = FreePort();
            target = Process.Start(new ProcessStartInfo(mono,
                $"--debugger-agent=transport=dt_socket,server=y,suspend=y,address=127.0.0.1:{port} \"{exe}\"")
                { UseShellExecute = false })!;

            session = new MonoDebugSession();
            // Retry connect briefly while the agent opens its socket.
            for (int i = 0; ; i++)
            {
                try { session.Attach("127.0.0.1", port); break; }
                catch (System.Net.Sockets.SocketException) when (i < 50) { Thread.Sleep(100); }
            }

            Assert.True(Spin(() => session.State == DebugState.Running), "did not reach Running");

            // "Running" only means the VM resumed past its startup (VMStart) suspend — the debuggee's
            // managed code (Main -> Spin) may not have executed yet, so an immediate Suspend can catch the
            // main thread mid-runtime-init with zero managed frames. Suspend / read / retry (resume, let it
            // advance, re-suspend) until the known method surfaces. This makes the round-trip robust to
            // startup timing instead of racing a fixed sleep.
            var known = new List<RawFrame>();
            int threadCount = 0;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                if (attempt > 0)
                {
                    session.Resume();
                    Assert.True(Spin(() => session.State == DebugState.Running), "did not resume to Running");
                    Thread.Sleep(100);   // let the debuggee advance into Spin()
                }

                session.Suspend();
                Assert.True(Spin(() => session.State == DebugState.Paused), "did not reach Paused");

                var threads = session.Threads();
                threadCount = threads.Count;
                // The main thread is parked in Spin()/Main — find it ACROSS threads (threads[0] isn't
                // guaranteed to be main; GC/finalizer threads may appear too).
                known = threads
                    .SelectMany(t => session.CallStack(t.Id))
                    .Where(f => f.Method == "Spin" || f.Method == "Main")
                    .ToList();
                if (known.Any(f => f.Token != 0)) break;
            }

            Assert.True(threadCount > 0, "no threads while suspended");
            Assert.Contains(known, f => f.Token != 0);

            session.Resume();
            Assert.True(Spin(() => session.State == DebugState.Running), "did not resume to Running");

            session.Detach();
        }
        finally
        {
            try { session?.Dispose(); } catch { }
            try { target?.Kill(true); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // Poll a condition up to ~5s.
    private static bool Spin(Func<bool> cond)
    {
        for (int i = 0; i < 100; i++) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }
}
