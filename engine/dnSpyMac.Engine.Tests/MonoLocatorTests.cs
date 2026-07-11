using System.Net;
using System.Net.Sockets;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class MonoLocatorTests
{
    private static bool MonoOnPath()
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
           .Any(d => !string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "mono")));

    [Fact]
    public void FreePort_returns_a_positive_port()
    {
        int p = MonoLocator.FreePort();
        Assert.True(p > 0 && p <= 65535);
    }

    [Fact]
    public void Find_locates_mono_when_present()
    {
        var mono = MonoLocator.Find();
        if (MonoOnPath())
        {
            Assert.NotNull(mono);
            Assert.EndsWith("mono", mono);
            Assert.True(File.Exists(mono));
        }
        // else: environment without mono — Find() may return null; nothing to assert.
    }
}
