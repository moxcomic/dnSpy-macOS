using System.Diagnostics;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using dnlib.DotNet;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// Real SDB round-trip for LAUNCH: set a breakpoint, launch the assembly under the Mono agent, and
/// confirm the live target stops at that line. Self-skips when `mono`/`mcs` aren't on PATH.
public class MonoLaunchTests
{
    private static string? Which(string tool)
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
           .Select(d => string.IsNullOrEmpty(d) ? null : Path.Combine(d, tool))
           .FirstOrDefault(p => p != null && File.Exists(p));

    private static bool Spin(Func<bool> cond, int iters = 100)
    {
        for (int i = 0; i < iters; i++) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }

    [Fact]
    public void Launch_bad_path_returns_error()
    {
        var svc = new DebugService(new Workspace());
        var r = svc.Launch("/nonexistent/does-not-exist.exe");
        Assert.False(r.Ok);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public void Launch_hits_a_pre_set_breakpoint()
    {
        var mono = Which("mono"); var mcs = Which("mcs");
        // Quiet skip without a Mono runtime; DNSPY_REQUIRE_LIVE=1 turns that skip into a loud failure.
        if (LiveTarget.Missing(("mono", mono), ("mcs", mcs))) return;

        var dir = Path.Combine(Path.GetTempPath(), "dnspy-launch-" + Guid.NewGuid().ToString("N"));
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

        MonoDebugSession? session = null;
        DebugService? svc = null;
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
            int bpLine = 0;
            for (int line = workLine + 1; line < workLine + 8; line++)
                if (decompile.LineToLocation(typeNodeId, line) is not null) { bpLine = line; break; }
            Assert.True(bpLine > 0, "no mappable line found in Work()");

            session = new MonoDebugSession();
            svc = new DebugService(ws, () => session, decompile);

            // Set the breakpoint BEFORE launching (pending; binds on TypeLoad as the launched target runs).
            var bp = svc.SetBreakpoint(typeNodeId, bpLine);
            Assert.True(bp.ResolvedLine > 0, $"breakpoint did not resolve a line (bpLine={bpLine})");

            var attach = svc.Launch(exe);
            Assert.True(attach.Ok, $"launch failed: {attach.Error}");

            Assert.True(Spin(() => session.State == DebugState.Paused, 300),
                $"launched target did not hit the breakpoint (state={session.State})");

            var hit = svc.Threads().Threads
                .SelectMany(t => svc.CallStack(t.Id).Frames)
                .FirstOrDefault(f => f.Method == "Work");
            Assert.True(hit != null, "paused but no Work() frame found");
            Assert.Equal(bp.ResolvedLine, hit!.Line);

            svc.Detach();   // kills the launched child (DebugService owns it via _launched)
        }
        finally
        {
            try { svc?.Detach(); } catch { }
            try { session?.Dispose(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
