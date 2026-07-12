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
    private Thread? _writePump;
    private int _seq;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();

    // Frames queued for the adapter's stdin, drained by the ONE dap-write-pump thread (see Send/WritePump).
    // UNBOUNDED ON PURPOSE. A bounded queue can only react to a full outbox by BLOCKING (reintroducing the exact
    // caller-side deadlock this exists to remove) or by DROPPING a frame — and a dropped frame CORRUPTS the stream:
    // Content-Length framing has no resynchronisation point, so a missing or half-written frame desynchronises the
    // adapter's parser for good. Growth is not a real risk: a frame is ~90 bytes and only a user action produces one,
    // against a session that is ALREADY wedged and about to be killed. Do NOT "fix" this into a lossy queue.
    private readonly BlockingCollection<byte[]> _outbox = new();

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
        _writePump = new Thread(WritePump) { IsBackground = true, Name = "dap-write-pump" };
        _writePump.Start();
    }

    /// Send a DAP request and await its response body (throws if the adapter reports success=false).
    // ORDERING IS LOAD-BEARING and is preserved by construction: the seq is allocated and the TCS is REGISTERED
    // before the frame is queued, so a response can never race ahead of its own pending entry. And because the
    // outbox is FIFO with exactly ONE draining thread, frames reach the wire in the order callers queued them —
    // the same order the old `lock (stdin)` put them in.
    public Task<JsonElement> Request(string command, object? args = null)
    {
        int seq = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;
        var msg = new { seq, type = "request", command, arguments = args };
        Send(msg);
        return tcs.Task;
    }

    // Serialize the frame (Content-Length header + JSON — the exact bytes that used to go out here) and HAND IT OFF.
    // NEVER blocks, never throws at a caller.
    //
    // WHY THIS IS NOT A WRITE: the write(2) to the adapter's stdin is BLOCKING. An adapter that is alive but has
    // stopped READING its stdin (a hung or SIGSTOPped netcoredbg) lets the OS pipe buffer fill, and the write then
    // blocks FOREVER. Done on the caller's thread that write runs inside RpcApi.Guarded's process-wide
    // SemaphoreSlim(1,1) (RpcApi.cs:15,28-32), which serializes EVERY engine RPC — so one deaf adapter would freeze
    // the WHOLE engine (tree, decompile, search, analyze), not just debugging. And it happens BEFORE
    // CoreClrDebugSession.TryRequest ever reaches its bounded Wait, so the READ bound cannot save it either.
    // Queuing means the caller only ever waits on the RESPONSE — which IS bounded. (Pinned by CoreClrTimeoutTests'
    // non-reading-adapter test.)
    private void Send(object msg)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(msg);
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {json.Length}\r\n\r\n");
        var frame = new byte[header.Length + json.Length];
        header.CopyTo(frame, 0);
        json.CopyTo(frame, header.Length);
        // Add() after CompleteAdding() (i.e. after Dispose) throws — swallow it: a send after teardown is meaningless,
        // and Dispose's own disconnect is the last frame anyone has any business queueing.
        try { _outbox.Add(frame); } catch (InvalidOperationException) { }
    }

    // The ONE thread that ever writes to the adapter's stdin — so there is no lock here, and NO LOCK MAY EVER BE
    // HELD ACROSS THIS BLOCKING WRITE AGAIN (the old `lock (stdin)` piled every other sender up behind a wedged one).
    // A deaf adapter parks THIS thread in write(2) instead of an RPC thread; it holds no gate, so nothing else stalls.
    private void WritePump()
    {
        var stdin = _proc!.StandardInput.BaseStream;
        try
        {
            foreach (var frame in _outbox.GetConsumingEnumerable())   // blocks while empty; ends on CompleteAdding
            {
                stdin.Write(frame, 0, frame.Length);
                stdin.Flush();
            }
        }
        catch { /* pump exits on teardown — like ReadPump (a killed process makes the parked write fail EPIPE) */ }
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

    // Say goodbye, then kill — but BOUNDED at every step: Dispose runs on an RPC thread too (Detach → the same
    // process-wide semaphore), and the adapter it is saying goodbye to may be the very deaf one Send defends against.
    public void Dispose()
    {
        // Queue the disconnect (never blocks), close the outbox, and give the write pump a SHORT window to flush it.
        // A HEALTHY adapter still receives its disconnect. A wedged one — pipe already full — simply loses it, and is
        // killed a line later regardless; that Kill is also what unblocks the pump's parked write (the pipe's read end
        // dies → EPIPE → the catch in WritePump → the thread exits). Dispose must NEVER hang, so the join is bounded.
        try { Send(new { seq = Interlocked.Increment(ref _seq), type = "request", command = "disconnect", arguments = new { } }); } catch { }
        try { _outbox.CompleteAdding(); } catch { }
        try { _writePump?.Join(500); } catch { }
        try { _proc?.Kill(true); } catch { }
        try { _proc?.Dispose(); } catch { }
        FailAllPending();
    }
}
