using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

// MonoLocator is deliberately `internal` per the design; this grants the test assembly access
// (the repo has no InternalsVisibleTo elsewhere, so it must be declared for the out-of-assembly test).
[assembly: InternalsVisibleTo("dnSpyMac.Engine.Tests")]

namespace DnSpyMac.Engine;

/// Finds the `mono` runtime for launching a target under the debugger, and picks a free loopback port.
/// Productionizes the loopback tests' PATH lookup so DebugService.Launch can spawn mono.
internal static class MonoLocator
{
    private static readonly string[] CommonDirs =
    {
        "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin",
        "/Library/Frameworks/Mono.framework/Versions/Current/bin",
    };

    /// The absolute path to `mono`, or null if not found. Searches $PATH first, then common install dirs.
    public static string? Find()
    {
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':');
        foreach (var d in pathDirs)
        {
            if (string.IsNullOrEmpty(d)) continue;
            var p = Path.Combine(d, "mono");
            if (File.Exists(p)) return p;
        }
        foreach (var d in CommonDirs)
        {
            var p = Path.Combine(d, "mono");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// An unused loopback TCP port (for the SDB agent's listen address).
    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
