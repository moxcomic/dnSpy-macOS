namespace DnSpyMac.Engine;

/// Finds the vendored netcoredbg binary that CoreClrDebugSession drives. Mirrors MonoLocator. The binary
/// is fetched (gitignored) by scripts/get-netcoredbg.sh into engine/vendor/netcoredbg/netcoredbg.
public static class CoreClrLocator
{
    /// The absolute path to netcoredbg, or null if not found. Honors the DNSPY_NETCOREDBG override, else
    /// walks up from the running assembly's directory to find engine/vendor/netcoredbg/netcoredbg.
    public static string? Find()
    {
        var over = Environment.GetEnvironmentVariable("DNSPY_NETCOREDBG");
        if (!string.IsNullOrEmpty(over) && File.Exists(over)) return over;

        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null)
        {
            var p = Path.Combine(d.FullName, "engine", "vendor", "netcoredbg", "netcoredbg");
            if (File.Exists(p)) return p;
            d = d.Parent;
        }
        return null;
    }
}
