using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using dnlib.DotNet;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// Real SDB round-trip for stepping: hit a breakpoint inside Work(), Step Over, and confirm the live
/// target re-pauses one line further down the same method. Self-skips when `mono`/`mcs` aren't on PATH.
public class MonoStepTests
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

    private static bool Spin(Func<bool> cond, int iters = 100)
    {
        for (int i = 0; i < iters; i++) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }

    // Find the thread currently stopped inside Work() and return (threadId, its FrameInfo).
    private static (long tid, FrameInfo frame)? WorkFrame(DebugService svc)
    {
        foreach (var t in svc.Threads().Threads)
        {
            var f = svc.CallStack(t.Id).Frames.FirstOrDefault(fr => fr.Method == "Work");
            if (f != null) return (t.Id, f);
        }
        return null;
    }

    [Fact]
    public void StepOver_advances_the_paused_line()
    {
        var mono = Which("mono"); var mcs = Which("mcs");
        // Quiet skip without a Mono runtime; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("mono", mono), ("mcs", mcs))) return;

        var dir = Path.Combine(Path.GetTempPath(), "dnspy-step-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, "Debuggee.cs");
        var exe = Path.Combine(dir, "Debuggee.exe");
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
        var stdout = new StringBuilder();
        try
        {
            var compile = Process.Start(new ProcessStartInfo(mcs, $"-debug -out:\"{exe}\" \"{src}\"") { UseShellExecute = false })!;
            Assert.True(compile.WaitForExit(60_000) && compile.ExitCode == 0, "mcs failed");

            var ws = new Workspace();
            var module = ModuleDefMD.Load(exe);
            var i = ws.Add(module);
            var decompile = new DecompileService(ws);
            var work = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Work");
            var typeNodeId = NodeId.Type(i, work.DeclaringType.MDToken.Raw);
            int workLine = decompile.Decompile(typeNodeId, "csharp").Members
                .First(m => m.Id == NodeId.Member(i, work.MDToken.Raw)).Line;
            Assert.True(workLine > 0, "Work() did not decompile to a line");
            // Breakpoint on the FIRST executable body line so a Step Over lands on a later line still in Work().
            int bpLine = 0;
            for (int line = workLine + 1; line < workLine + 8; line++)
                if (decompile.LineToLocation(typeNodeId, line) is not null) { bpLine = line; break; }
            Assert.True(bpLine > 0, "no mappable line found in Work()");

            int port = FreePort();
            var psi = new ProcessStartInfo(mono,
                $"--debugger-agent=transport=dt_socket,server=y,suspend=y,address=127.0.0.1:{port} \"{exe}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            target = Process.Start(psi)!;
            void Sink(object _, DataReceivedEventArgs e) { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); }
            target.OutputDataReceived += Sink; target.ErrorDataReceived += Sink;
            target.BeginOutputReadLine(); target.BeginErrorReadLine();

            session = new MonoDebugSession();
            var svc = new DebugService(ws, () => session, decompile);
            AttachResult attach = new(false, "not attempted");
            for (int k = 0; k < 60; k++) { attach = svc.Attach("127.0.0.1", port); if (attach.Ok) break; Thread.Sleep(100); }
            Assert.True(attach.Ok, $"attach failed: {attach.Error}\n--- mono ---\n{stdout}");

            var bp = svc.SetBreakpoint(typeNodeId, bpLine);
            Assert.True(bp.ResolvedLine > 0, $"breakpoint did not resolve a line (bpLine={bpLine})");

            Assert.True(Spin(() => session.State == DebugState.Paused, 300),
                $"breakpoint did not hit (state={session.State})\n--- mono ---\n{stdout}");

            var before = WorkFrame(svc);
            Assert.True(before != null, $"paused but no Work() frame\n--- mono ---\n{stdout}");
            int lineBefore = before!.Value.frame.Line;
            long tid = before.Value.tid;

            // Step Over the current line; the target runs to the next line in Work() and re-pauses there.
            svc.Step(tid, StepKind.Over);

            Assert.True(Spin(() =>
            {
                if (session.State != DebugState.Paused) return false;   // skip the brief Running window
                var w = WorkFrame(svc);
                return w != null && w.Value.frame.Line > lineBefore;
            }, 200), $"step did not advance the line (lineBefore={lineBefore}, state={session.State})\n--- mono ---\n{stdout}");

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
