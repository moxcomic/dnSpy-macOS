using System.Diagnostics;
using Newtonsoft.Json.Serialization;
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
        var formatter = new JsonMessageFormatter();
        formatter.JsonSerializer.ContractResolver = new CamelCasePropertyNamesContractResolver();
        var handler = new HeaderDelimitedMessageHandler(
            proc.StandardInput.BaseStream,   // sending → engine stdin
            proc.StandardOutput.BaseStream,  // receiving ← engine stdout
            formatter);
        var rpc = new JsonRpc(handler);
        rpc.StartListening();
        return new StdioClient(proc, rpc);
    }

    /// Launches the engine with DNSPY_FAKE_DEBUG=1 and collects debug/state notification values.
    public static StdioClient LaunchFakeDebug(out System.Collections.Concurrent.ConcurrentBag<string> states)
    {
        var enginePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "dnSpyMac.Engine", "bin", "Debug", "net10.0", "dnSpyMac.Engine.dll"));
        var psi = new ProcessStartInfo("dotnet", $"\"{enginePath}\"")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
        };
        psi.Environment["DNSPY_FAKE_DEBUG"] = "1";
        var proc = Process.Start(psi)!;
        var formatter = new JsonMessageFormatter();
        formatter.JsonSerializer.ContractResolver = new CamelCasePropertyNamesContractResolver();
        var handler = new HeaderDelimitedMessageHandler(proc.StandardInput.BaseStream, proc.StandardOutput.BaseStream, formatter);
        var rpc = new JsonRpc(handler);
        var bag = new System.Collections.Concurrent.ConcurrentBag<string>();
        states = bag;
        rpc.AddLocalRpcMethod("debug/state", (DnSpyMac.Engine.Protocol.DebugStateEvent e) => bag.Add(e.State));
        rpc.StartListening();
        return new StdioClient(proc, rpc);
    }

    public async ValueTask DisposeAsync()
    {
        Rpc.Dispose();
        if (!_proc.HasExited) _proc.Kill(true);
        await _proc.WaitForExitAsync();
    }
}
