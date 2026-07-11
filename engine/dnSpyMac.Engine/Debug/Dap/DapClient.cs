using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace DnSpyMac.Engine;

/// Minimal Debug Adapter Protocol client over a netcoredbg subprocess (stdio, Content-Length-framed
/// JSON — the same framing the engine's own RPC uses). Enough DAP to drive the M3a CoreCLR spike:
/// seq-correlated request/response + an event stream. Not a full DAP surface.
public sealed class DapClient : IDisposable
{
    private readonly string _adapterPath;
    private Process? _proc;
    private Thread? _pump;
    private int _seq;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();

    /// (eventName, body) for every DAP event (stopped/initialized/terminated/output/…).
    public event Action<string, JsonElement>? OnEvent;

    public DapClient(string adapterPath) => _adapterPath = adapterPath;

    public void Start()
    {
        var psi = new ProcessStartInfo(_adapterPath, "--interpreter=vscode")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        _proc = Process.Start(psi)!;
        _proc.ErrorDataReceived += (_, __) => { };   // drain stderr
        _proc.BeginErrorReadLine();
        _pump = new Thread(ReadPump) { IsBackground = true, Name = "dap-read-pump" };
        _pump.Start();
    }

    /// Send a DAP request and await its response body (throws if the adapter reports success=false).
    public Task<JsonElement> Request(string command, object? args = null)
    {
        int seq = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;
        var msg = new { seq, type = "request", command, arguments = args };
        Send(msg);
        return tcs.Task;
    }

    private void Send(object msg)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(msg);
        var stdin = _proc!.StandardInput.BaseStream;
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {json.Length}\r\n\r\n");
        lock (stdin) { stdin.Write(header, 0, header.Length); stdin.Write(json, 0, json.Length); stdin.Flush(); }
    }

    private void ReadPump()
    {
        var stdout = _proc!.StandardOutput.BaseStream;
        try
        {
            while (true)
            {
                int len = ReadContentLength(stdout);
                if (len < 0) break;                       // EOF
                var body = new byte[len];
                int read = 0;
                while (read < len)
                {
                    int n = stdout.Read(body, read, len - read);
                    if (n <= 0) break;                    // EOF mid-body
                    read += n;
                }
                if (read < len) break;                    // incomplete final frame → stop
                Dispatch(body);
            }
        }
        catch { /* pump exits on teardown */ }
        finally { FailAllPending(); }                     // no awaiter may hang once the pump can't deliver
    }

    // Fault every outstanding request so no awaiter hangs once responses can no longer arrive.
    private void FailAllPending()
    {
        foreach (var seq in _pending.Keys.ToArray())
            if (_pending.TryRemove(seq, out var tcs))
                tcs.TrySetException(new Exception("DAP connection closed"));
    }

    // Read the header block (bytes up to and including \r\n\r\n) and return the Content-Length, or -1 on EOF.
    private static int ReadContentLength(Stream s)
    {
        var sb = new StringBuilder();
        int b;
        while ((b = s.ReadByte()) != -1)
        {
            sb.Append((char)b);
            int L = sb.Length;
            if (L >= 4 && sb[L - 1] == '\n' && sb[L - 2] == '\r' && sb[L - 3] == '\n' && sb[L - 4] == '\r') break;
        }
        if (b == -1) return -1;
        foreach (var line in sb.ToString().Split("\r\n"))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                return int.Parse(line["Content-Length:".Length..].Trim());
        return -1;
    }

    private void Dispatch(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string type = root.GetProperty("type").GetString() ?? "";
        if (type == "response")
        {
            int reqSeq = root.GetProperty("request_seq").GetInt32();
            bool success = root.TryGetProperty("success", out var sEl) && sEl.GetBoolean();
            // Clone so the element survives this JsonDocument's disposal.
            JsonElement bodyEl = root.TryGetProperty("body", out var be) ? be.Clone() : default;
            if (_pending.TryRemove(reqSeq, out var tcs))
            {
                if (success) tcs.TrySetResult(bodyEl);
                else tcs.TrySetException(new Exception(
                    root.TryGetProperty("message", out var m) ? (m.GetString() ?? "DAP request failed")
                        : $"DAP {root.GetProperty("command").GetString()} failed"));
            }
        }
        else if (type == "event")
        {
            string ev = root.GetProperty("event").GetString() ?? "";
            JsonElement bodyEl = root.TryGetProperty("body", out var be) ? be.Clone() : default;
            OnEvent?.Invoke(ev, bodyEl);
        }
    }

    public void Dispose()
    {
        try { Send(new { seq = Interlocked.Increment(ref _seq), type = "request", command = "disconnect", arguments = new { } }); } catch { }
        try { _proc?.Kill(true); } catch { }
        try { _proc?.Dispose(); } catch { }
        FailAllPending();
    }
}
