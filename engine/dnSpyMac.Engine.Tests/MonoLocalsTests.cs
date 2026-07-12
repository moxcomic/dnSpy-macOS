using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using dnlib.DotNet;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// Real SDB round-trip for locals: pause inside a method and read + expand its locals, invoke-free.
/// Self-skips when `mono`/`mcs` aren't on PATH.
public class MonoLocalsTests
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

    [Fact]
    public void Locals_read_and_expand_against_a_live_target()
    {
        var mono = Which("mono"); var mcs = Which("mcs");
        // Quiet skip without a Mono runtime; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("mono", mono), ("mcs", mcs))) return;

        var dir = Path.Combine(Path.GetTempPath(), "dnspy-locals-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, "Debuggee.cs");
        var exe = Path.Combine(dir, "Debuggee.exe");
        File.WriteAllText(src, """
            using System.Threading;
            class Thing { public int Bar; }
            static class Debuggee {
                static int Work(int a) {
                    int n = 42;
                    string s = "hi";
                    var t = new Thing();
                    t.Bar = 7;
                    int sum = n + s.Length + t.Bar;
                    return sum;
                }
                static void Main() {
                    while (true) { Work(0); Thread.Sleep(50); }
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
            // A line late in Work() (the `return ... + t.Bar` line, onto which the decompiler collapses
            // `int sum = ...; return sum;`) so n, s, t are all assigned + in scope and t.Bar == 7 has run.
            // Starting at workLine+6 skips the `t.Bar = 7;` assignment line (workLine+5), where a breakpoint
            // would pause *before* the field is set and read Bar as 0.
            int bpLine = 0;
            for (int line = workLine + 6; line < workLine + 9; line++)
                if (decompile.LineToLocation(typeNodeId, line) is not null) { bpLine = line; break; }
            if (bpLine == 0)
                for (int line = workLine + 1; line < workLine + 12; line++)
                    if (decompile.LineToLocation(typeNodeId, line) is not null) { bpLine = line; }   // last mappable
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

            // Find the paused thread with a Work() frame, read its locals.
            long tid = 0; bool found = false;
            foreach (var th in svc.Threads().Threads)
                if (svc.CallStack(th.Id).Frames.Any(f => f.Method == "Work")) { tid = th.Id; found = true; break; }
            Assert.True(found, $"no Work() frame\n--- mono ---\n{stdout}");

            var locals = svc.Locals(tid, 0).Locals;
            Assert.Contains(locals, l => l.Value == "42");                                   // int n
            Assert.Contains(locals, l => l.Value.Contains("\"hi\""));                        // string s (quoted)
            var obj = locals.FirstOrDefault(l => l.HasChildren && l.Value.Contains("Thing")); // object t
            Assert.True(obj != null, $"no Thing object local\n--- locals ---\n{string.Join("\n", locals.Select(l => $"{l.Name}={l.Value} [{l.Type}] kids={l.HasChildren} h={l.Handle}"))}\n--- mono ---\n{stdout}");

            var fields = svc.ExpandValue(obj!.Handle).Locals;
            Assert.Contains(fields, f => f.Name == "Bar" && f.Value == "7");                 // t.Bar == 7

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
