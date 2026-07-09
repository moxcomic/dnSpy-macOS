using System.Diagnostics;
using StreamJsonRpc;

namespace DnSpyMac.Engine.Tests;

/// Launches the engine as a child process and speaks JSON-RPC to it over stdio.
public sealed class StdioClient : IAsyncDisposable
{
    private readonly Process _proc;
    public JsonRpc Rpc { get; }

    private StdioClient(Process proc, JsonRpc rpc) { _proc = proc; Rpc = rpc; }

    public static StdioClient Launch()
    {
        var enginePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "dnSpyMac.Engine", "bin", "Debug", "net10.0", "dnSpyMac.Engine.dll"));
        var psi = new ProcessStartInfo("dotnet", $"\"{enginePath}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        var proc = Process.Start(psi)!;
        // client sends to engine stdin, receives from engine stdout
        var rpc = JsonRpc.Attach(proc.StandardInput.BaseStream, proc.StandardOutput.BaseStream);
        return new StdioClient(proc, rpc);
    }

    public async ValueTask DisposeAsync()
    {
        Rpc.Dispose();
        if (!_proc.HasExited) _proc.Kill(true);
        await _proc.WaitForExitAsync();
    }
}
