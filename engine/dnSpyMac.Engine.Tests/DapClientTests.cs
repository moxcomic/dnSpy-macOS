using System.Diagnostics;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class DapClientTests
{
    // A fake adapter that ignores its args and reads stdin forever (never emits a DAP response), so a
    // request stays pending until we Dispose — proving Dispose faults pending requests instead of hanging.
    [Fact]
    public void Pending_request_faults_on_dispose_rather_than_hanging()
    {
        string script = Path.Combine(Path.GetTempPath(), $"fake-dap-{Guid.NewGuid():N}.sh");
        File.WriteAllText(script, "#!/bin/sh\nexec cat\n");
        using (var chmod = Process.Start("/bin/chmod", $"+x {script}")) chmod!.WaitForExit();
        try
        {
            var dap = new DapClient(script);
            dap.Start();
            var t = dap.Request("initialize");
            Assert.False(t.Wait(300), "fake adapter never responds; the request must stay pending");
            dap.Dispose();
            Assert.Throws<AggregateException>(() => t.Wait(5000));   // faulted, not hung
        }
        finally { try { File.Delete(script); } catch { } }
    }
}
