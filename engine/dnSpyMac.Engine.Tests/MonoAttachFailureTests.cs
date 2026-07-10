using System.Diagnostics;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class MonoAttachFailureTests
{
    // Target-free + deterministic: with nothing listening, the REAL MonoDebugSession must fail the
    // connect cleanly (no hang, no crash) and surface AttachResult(false, error) through the same
    // DebugService path the RPC uses. Proves the wrapper is wired and its error path works without a VM.
    [Fact]
    public void Attach_to_closed_port_reports_error_not_hang()
    {
        var ws = new Workspace();
        var svc = new DebugService(ws, () => new MonoDebugSession());   // force the real session
        var attach = Task.Run(() => svc.Attach("127.0.0.1", 1));         // port 1: nothing listening
        Assert.True(attach.Wait(TimeSpan.FromSeconds(15)), "Attach hung instead of failing fast");
        Assert.False(attach.Result.Ok);
        Assert.False(string.IsNullOrEmpty(attach.Result.Error));
    }
}
