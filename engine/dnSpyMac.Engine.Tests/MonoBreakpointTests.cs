using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using dnlib.DotNet;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// Real SDB round-trip: set a breakpoint on a decompiled line, confirm the live Mono target stops
/// there. Self-skips when `mono`/`mcs` aren't on PATH (so a runtime-less CI stays green). Proves the
/// whole engine breakpoint path end to end: decompile Work() → resolve a body line → bind over SDB →
/// the target pauses at that line, and the paused frame's mapped line equals the breakpoint's
/// resolved line (both come from DecompileService's one source map, so equality is exact).
public class MonoBreakpointTests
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

    // Poll a condition, sleeping 50ms between tries. Default ~5s; pass more iters for the slower waits
    // (first type-load + JIT + a couple of Work() iterations before the breakpoint binds and hits).
    private static bool Spin(Func<bool> cond, int iters = 100)
    {
        for (int i = 0; i < iters; i++) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }

    [Fact]
    public void Breakpoint_stops_the_target_at_the_line()
    {
        var mono = Which("mono"); var mcs = Which("mcs");
        // Quiet skip without a Mono runtime; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("mono", mono), ("mcs", mcs))) return;

        var dir = Path.Combine(Path.GetTempPath(), "dnspy-bp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, "Debuggee.cs");
        var exe = Path.Combine(dir, "Debuggee.exe");
        // Work() has a multi-statement body so a mid-body line owns its own sequence point; Main loops
        // Work() forever (~50ms cadence) so the breakpoint is guaranteed to hit on some iteration after
        // it binds — even if the first call raced ahead of the bind.
        File.WriteAllText(src, """
            using System.Threading;
            static class Debuggee {
                static int Work(int a) {
                    int x = a;
                    x = x + 1;
                    return x;
                }
                static void Main() {
                    int t = 0;
                    while (true) { t = Work(t); Thread.Sleep(50); }
                }
            }
            """);

        Process? target = null;
        MonoDebugSession? session = null;
        var stdout = new StringBuilder();   // mono agent chatter / debuggee output, for a BLOCKED report
        try
        {
            var compile = Process.Start(new ProcessStartInfo(mcs, $"-debug -out:\"{exe}\" \"{src}\"") { UseShellExecute = false })!;
            Assert.True(compile.WaitForExit(60_000) && compile.ExitCode == 0, "mcs failed");

            // Engine side: load the same assembly, decompile Work()'s declaring type, and resolve a line
            // inside Work() to a real executable location via the source map.
            var ws = new Workspace();
            var module = ModuleDefMD.Load(exe);
            var i = ws.Add(module);
            var decompile = new DecompileService(ws);
            var work = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Work");
            var typeNodeId = NodeId.Type(i, work.DeclaringType.MDToken.Raw);
            int workLine = decompile.Decompile(typeNodeId, "csharp").Members
                .First(m => m.Id == NodeId.Member(i, work.MDToken.Raw)).Line;
            Assert.True(workLine > 0, "Work() did not decompile to a line");
            // First line at/after the method header that maps to an executable point (skips the header/brace).
            int bpLine = 0;
            for (int line = workLine + 1; line < workLine + 8; line++)
                if (decompile.LineToLocation(typeNodeId, line) is not null) { bpLine = line; break; }
            Assert.True(bpLine > 0, "no mappable line found in Work()");

            int port = FreePort();
            var psi = new ProcessStartInfo(mono,
                $"--debugger-agent=transport=dt_socket,server=y,suspend=y,address=127.0.0.1:{port} \"{exe}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            target = Process.Start(psi)!;
            // Drain both streams async so the child never blocks on a full pipe, and so a stuck run has
            // the agent's diagnostics to report.
            void Sink(object _, DataReceivedEventArgs e) { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); }
            target.OutputDataReceived += Sink; target.ErrorDataReceived += Sink;
            target.BeginOutputReadLine(); target.BeginErrorReadLine();

            session = new MonoDebugSession();
            var svc = new DebugService(ws, () => session, decompile);
            // DebugService.Attach never throws (it returns AttachResult), so retry while the agent's
            // socket is still coming up by checking Ok — not by catching SocketException.
            AttachResult attach = new(false, "not attempted");
            for (int k = 0; k < 60; k++)
            {
                attach = svc.Attach("127.0.0.1", port);
                if (attach.Ok) break;
                Thread.Sleep(100);
            }
            Assert.True(attach.Ok, $"attach failed: {attach.Error}\n--- mono ---\n{stdout}");

            var bp = svc.SetBreakpoint(typeNodeId, bpLine);
            Assert.True(bp.ResolvedLine > 0, $"breakpoint did not resolve a line (bpLine={bpLine})");

            // No manual resume: the pump auto-resumes past VMStart, Debuggee's type loads as Main runs,
            // its TypeLoad binds the pending breakpoint, and the next Work() call trips it → pump Pauses.
            Assert.True(Spin(() => session.State == DebugState.Paused, 300),
                $"breakpoint did not hit (state={session.State}, bp.ResolvedLine={bp.ResolvedLine}, bound-at-set={bp.Bound})\n--- mono ---\n{stdout}");

            var hit = svc.Threads().Threads
                .SelectMany(t => svc.CallStack(t.Id).Frames)
                .FirstOrDefault(f => f.Method == "Work");
            Assert.True(hit != null, $"paused but no Work() frame found\n--- mono ---\n{stdout}");
            // Exact: bp.ResolvedLine and hit.Line are both DecompileService.LocationToLine of the same
            // IL offset (the breakpoint's) — the target stopped precisely where the breakpoint was set.
            Assert.Equal(bp.ResolvedLine, hit!.Line);

            Assert.True(svc.ClearBreakpoint(bp.Id));
            session.Resume();
            session.Detach();
        }
        finally
        {
            try { session?.Dispose(); } catch { }
            try { target?.Kill(true); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
