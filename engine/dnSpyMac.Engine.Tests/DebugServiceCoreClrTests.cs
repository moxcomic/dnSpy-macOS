using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class DebugServiceCoreClrTests
{
    [Fact]
    public void Launch_coreclr_missing_assembly_reaches_the_coreclr_branch_and_errors()
    {
        var svc = new DebugService(new Workspace());
        var r = svc.Launch("/no/such/CoreDebuggee.dll", "coreclr");
        Assert.False(r.Ok);
        Assert.Contains("assembly not found", r.Error);   // proves the coreclr branch + File.Exists guard
    }
}
