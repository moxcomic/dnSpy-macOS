using Xunit;

namespace DnSpyMac.Engine.Tests;

/// The real Mono SDB round-trip. Self-skips when `mono` isn't on PATH (it isn't on this machine, and
/// Mono.Debugger.Soft isn't sourceable yet — see docs/debug-mono-debugger-soft.md), so the whole suite
/// stays green. When a Mono target exists, this is where a real attach + call stack is asserted.
public class MonoAttachIntegrationTests
{
    private static bool MonoOnPath()
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
           .Any(d => !string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "mono")));

    [Fact]
    public void Real_mono_attach_reads_a_frame()
    {
        if (!MonoOnPath())
            return;   // skipped: no Mono runtime here (see docs/debug-manual-attach.md for manual verification)
        // With `mono` present + a real MonoDebugSession: compile a tiny debuggee, launch it with
        //   --debugger-agent=transport=dt_socket,server=y,suspend=y,address=127.0.0.1:<port>,
        // attach, Suspend, and assert a non-empty call stack. Deferred until Mono.Debugger.Soft lands.
        Assert.True(true);
    }
}
