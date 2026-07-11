using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class CoreClrLocatorTests
{
    [Fact]
    public void Env_override_wins_when_the_file_exists()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"nc-{Guid.NewGuid():N}");
        File.WriteAllText(tmp, "x");
        var prev = Environment.GetEnvironmentVariable("DNSPY_NETCOREDBG");
        try
        {
            Environment.SetEnvironmentVariable("DNSPY_NETCOREDBG", tmp);
            Assert.Equal(tmp, CoreClrLocator.Find());
        }
        finally { Environment.SetEnvironmentVariable("DNSPY_NETCOREDBG", prev); try { File.Delete(tmp); } catch { } }
    }

    [Fact]
    public void Env_override_ignored_when_the_file_is_missing()
    {
        var prev = Environment.GetEnvironmentVariable("DNSPY_NETCOREDBG");
        try
        {
            Environment.SetEnvironmentVariable("DNSPY_NETCOREDBG", "/no/such/netcoredbg");
            // Falls through to the walk-up: either the vendored binary (returns its path) or null. Never the bogus override.
            Assert.NotEqual("/no/such/netcoredbg", CoreClrLocator.Find());
        }
        finally { Environment.SetEnvironmentVariable("DNSPY_NETCOREDBG", prev); }
    }
}
