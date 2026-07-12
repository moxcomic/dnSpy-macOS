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
    private int _started;   // 0 = never started; see Start (a second Start would split the outbox across two adapters)
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();

    // Frames queued for the adapter's stdin, drained by the ONE dap-write-pump thread (see Send/WritePump).
    // UNBOUNDED ON PURPOSE. A bounded queue can only react to a full outbox by BLOCKING (reintroducing the exact
    // caller-side deadlock this exists to remove) or by DROPPING a frame — and a dropped frame CORRUPTS the stream:
    // Content-Length framing has no resynchronisation point, so a missing or half-written frame desynchronises the
    // adapter's parser for good. Growth is not a real risk: a frame is ~90 bytes and only a user action produces one,
    // against a session that is ALREADY wedged and about to be killed. Do NOT "fix" this into a lossy queue.
    //
    // DELIBERATELY NEVER Dispose()d, even though BlockingCollection is IDisposable — this is not an oversight, do not
    // "fix" it. Dispose() is documented as unsafe to call concurrently with any other member, and at teardown the write
    // pump may still be parked in a blocking write(2) against a deaf adapter (Dispose only BOUNDS its Join, it cannot
    // wait the pump out), while another RPC thread may be inside Send. Disposing here would turn those into
    // ObjectDisposedException — a throw at a caller, which Send exists to prevent. Nothing leaks: BlockingCollection
    // wraps a ConcurrentQueue plus SemaphoreSlims, holds NO OS handle, and dies with the object. CompleteAdding() —
    // which IS safe to race, and idempotent — is all the shutdown this needs, and both Dispose and WritePump call it.
    private readonly BlockingCollection<byte[]> _outbox = new();

    /// (eventName, body) for every DAP event (stopped/initialized/terminated/output/…).
    public event Action<string, JsonElement>? OnEvent;

    public DapClient(string adapterPath) => _adapterPath = adapterPath;

    /// Spawn the adapter and bring both pumps up. CALL EXACTLY ONCE — a second call THROWS rather than quietly
    /// starting over. It cannot be made safely idempotent-by-restart and a silent no-op would be worse still: the
    /// _writePump/_pump/_proc fields would be overwritten while the FIRST write pump kept draining the SHARED _outbox,
    /// so frames would split across two live adapter processes at random and each would see half a DAP conversation.
    /// Unreachable today (CoreClrDebugSession builds a fresh DapClient per Launch), but this is a public class and that
    /// is a silent, unrecoverable corruption — so it fails loudly at the call site instead of waiting to be found.
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("DapClient.Start may be called only once — a second adapter would split the outbox with the first.");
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
        // THE ONLY RELIABLE DEATH SIGNAL. This is NOT redundant with the pumps' EOF/EPIPE teardown — do not delete it
        // as a belt on top of a brace. netcoredbg spawns the DEBUGGEE without CLOEXEC on its own stdio, so the debuggee
        // inherits DUPS OF BOTH OUR PIPES (MEASURED with lsof against a real session: the debuggee's fd13/fd14 are the
        // very same pipe devices as netcoredbg's fd0/fd1). A netcoredbg that segfaults / is OOM-killed / is `kill -9`'d
        // therefore closes NEITHER end, because its child still holds them both:
        //   • our stdout pipe keeps a WRITER → the read pump never sees EOF; it parks in read(2) forever;
        //   • our stdin pipe keeps a READER → the write pump never takes EPIPE; it never dies, so it never runs its
        //     finally, never CompleteAdding()s, and Send keeps returning true for frames nobody will ever answer.
        // The crash is thus INVISIBLE to both pumps and every later request waits out its full bound while holding
        // RpcApi.Guarded's process-wide semaphore — freezing tree/decompile/search too, at 5 s per click. MEASURED
        // against a REAL netcoredbg (launch the fixture, stop at entry, kill -9 the adapter, then read; 2 s bound):
        // 8/8 reads at the FULL bound, 16024 ms — and 1 ms with this hook. The pumps' own teardowns still earn their
        // keep; they cover the mirror-image case, where the PROCESS is alive but the pump is not (see ReadPump).
        //
        // SUBSCRIBE BEFORE ENABLING — THE ORDER IS LOAD-BEARING, DO NOT SWAP THESE TWO LINES. Nothing watches for exit
        // until EnableRaisingEvents is set, so this order can miss nothing. The reverse CAN: against an adapter that is
        // ALREADY A CORPSE (the everyday crash — it died before we even got here), enabling first lets .NET raise
        // Exited on a threadpool thread immediately, with no subscriber attached yet; the raise LATCHES internally and
        // never repeats, so a handler added a microsecond later NEVER RUNS and the death goes undetected after all.
        // MEASURED, 5/5 trials against an already-exited process: enable-then-subscribe fired=False, this order=True.
        //
        // IDEMPOTENT + RACE-SAFE BY CONSTRUCTION, which it has to be: this runs on a threadpool thread and can
        // interleave with either pump's teardown and with Dispose. CompleteAdding() is documented safe to race and is
        // idempotent; FailAllPending() is TryRemove + TrySetException, so the loser of any race simply no-ops. It also
        // faults requests already IN FLIGHT, not just future ones — a crash mid-request fails that caller at once.
        _proc.Exited += (_, __) => { _outbox.CompleteAdding(); FailAllPending(); };
        _proc.EnableRaisingEvents = true;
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
        // A frame that can NEVER GO OUT must fault NOW — not wait out the caller's bound. Send returns false exactly
        // when the outbox is closed, i.e. the write pump is gone (adapter crashed → EPIPE) or Dispose ran; in that
        // state NOTHING can ever complete this TCS, because both pumps have already spent their one FailAllPending().
        // Registering into _pending AFTER that teardown is the window this closes: without it, every post-crash
        // request burns the full requestTimeoutMs while holding RpcApi.Guarded's process-wide semaphore (MEASURED:
        // 8/8 reads at the full 2 s bound against a crashed adapter), freezing tree/decompile/search too.
        // Losing the TryRemove race with a concurrent FailAllPending is fine: whoever removes the TCS faults it.
        if (!Send(msg) && _pending.TryRemove(seq, out var abandoned))
            abandoned.TrySetException(new Exception("DAP connection closed"));
        return tcs.Task;
    }

    // Serialize the frame (Content-Length header + JSON — the exact bytes that used to go out here) and HAND IT OFF.
    // NEVER blocks, never throws at a caller. Returns FALSE when the frame could not even be QUEUED — see Request,
    // which turns that into an immediate fault rather than a caller parked on a response that can never come.
    //
    // WHY THIS IS NOT A WRITE: the write(2) to the adapter's stdin is BLOCKING. An adapter that is alive but has
    // stopped READING its stdin (a hung or SIGSTOPped netcoredbg) lets the OS pipe buffer fill, and the write then
    // blocks FOREVER. Done on the caller's thread that write runs inside RpcApi.Guarded's process-wide
    // SemaphoreSlim(1,1) (RpcApi.cs:15,28-32), which serializes EVERY engine RPC — so one deaf adapter would freeze
    // the WHOLE engine (tree, decompile, search, analyze), not just debugging. And it happens BEFORE
    // CoreClrDebugSession.TryRequest ever reaches its bounded Wait, so the READ bound cannot save it either.
    // Queuing means the caller only ever waits on the RESPONSE — which IS bounded. (Pinned by CoreClrTimeoutTests'
    // non-reading-adapter test.)
    private bool Send(object msg)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(msg);
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {json.Length}\r\n\r\n");
        var frame = new byte[header.Length + json.Length];
        header.CopyTo(frame, 0);
        json.CopyTo(frame, header.Length);
        // Add() after CompleteAdding() throws InvalidOperationException — a Send racing a Dispose, or arriving after
        // the write pump died, must NOT throw at its caller (Dispose itself runs on an RPC thread). Report it instead:
        // "this frame will never reach the adapter" is information the caller needs, not an error it should handle.
        try { _outbox.Add(frame); return true; } catch (InvalidOperationException) { return false; }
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
        catch { /* pump exits on teardown — like ReadPump (a killed/crashed adapter makes the write fail EPIPE) */ }
        // BOTH HALVES ARE LOAD-BEARING, and the symmetry with ReadPump's `finally` is DELIBERATE — deleting either one
        // re-opens a WHOLE-ENGINE freeze, not merely a debug-side one. The rule both pumps obey: ONCE WE CAN NO LONGER
        // DELIVER, NO AWAITER MAY BE LEFT HANGING.
        //   • CompleteAdding() — we are the outbox's ONLY consumer, so once this thread is gone the queue has none,
        //     forever. Closing it releases anyone parked in GetConsumingEnumerable and, far more importantly, makes
        //     every LATER Send() fail fast (→ Request faults immediately) instead of silently enqueueing into a queue
        //     nothing will ever drain.
        //   • FailAllPending() — exactly the rule ReadPump already follows. Requests already in flight when the write
        //     died can never be answered: the read pump has long since spent its own one-and-only FailAllPending() at
        //     EOF, so nothing else in the process would ever complete or fault them.
        // Without these, a CRASHED adapter (netcoredbg dies while paused → no exited/terminated event → the app stays
        // .paused and keeps calling in) made EVERY subsequent locals/threads/callStack/step click burn the FULL
        // requestTimeoutMs — each one inside RpcApi.Guarded's process-wide semaphore, freezing tree/decompile/search
        // for 5 s per click. MEASURED against a crashed adapter: 8/8 reads at the full bound before, ~0 ms after.
        finally { _outbox.CompleteAdding(); FailAllPending(); }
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
        // SYMMETRIC WITH WritePump's finally, and BOTH HALVES ARE LOAD-BEARING HERE TOO — same rule, stated there:
        // ONCE WE CAN NO LONGER DELIVER, NO AWAITER MAY BE LEFT HANGING. FailAllPending() alone only half-obeys it: it
        // fails what is pending AT THIS INSTANT, while every LATER request still enqueues into an outbox whose replies
        // can never come (this thread was their only reader) and then waits out its full bound, process-wide semaphore
        // held. CompleteAdding() is what makes those fail fast — Send reports the closed outbox and Request faults on
        // the spot. ORDER MATTERS: close FIRST, then fail. The reverse leaves a window in which a request registers its
        // TCS, sends into a still-open outbox, and is then stranded by a CompleteAdding it never saw.
        // NOT SUBSUMED BY Start's Exited hook: there the process is dead; here it can be perfectly ALIVE. One
        // unparseable frame is enough — a `stopped` whose threadId is a STRING makes CoreClrDebugSession.OnDapEvent's
        // unguarded t.GetInt64() throw, so Dispatch throws and THIS pump dies while netcoredbg goes on happily reading
        // its stdin: nothing EOFs, nothing EPIPEs, nothing exits, and the Exited hook never fires.
        // MEASURED against a live adapter emitting exactly that frame (500 ms bound): 10 reads = 5045 ms, ALL TEN at
        // the full bound — and 2 ms once this CompleteAdding() is here.
        finally { _outbox.CompleteAdding(); FailAllPending(); }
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
        // A HEALTHY adapter still receives its disconnect (VERIFIED by recording the bytes that reach a live adapter's
        // stdin: seq 3, command "disconnect", arrives before the Kill below). A wedged one — pipe already full —
        // simply loses it, and is killed a line later regardless; that Kill is also what unblocks the pump's parked
        // write (the pipe's read end dies → EPIPE → the catch in WritePump → the thread exits). Dispose must NEVER
        // hang, so the join is bounded.
        //
        // A DEAD adapter no longer gets one QUEUED AT ALL, and that is deliberate: whoever tore down first (either
        // pump's finally, or the Exited hook) has already closed the outbox, so this Send returns false and the frame
        // is dropped on the floor. Nothing is lost — an adapter that is gone, or whose stdout has closed, can never
        // acknowledge a disconnect anyway, and it is killed on the next line. Do not "fix" this by re-opening the
        // outbox: the closed outbox IS the fast-fail that keeps a crashed adapter from costing a full bound per click.
        //
        // Both calls below are RACE-SAFE against a concurrent Send/Request on another RPC thread, and neither throws at
        // it: Send answers a closed outbox with `false` (→ Request faults that request on the spot), and CompleteAdding
        // is idempotent — WritePump's own `finally` may well have closed the outbox already, from the other direction.
        // The ignored bool is deliberate: a disconnect we could not even queue is one the adapter no longer needs.
        Send(new { seq = Interlocked.Increment(ref _seq), type = "request", command = "disconnect", arguments = new { } });
        _outbox.CompleteAdding();
        try { _writePump?.Join(500); } catch { }
        try { _proc?.Kill(true); } catch { }
        try { _proc?.Dispose(); } catch { }
        FailAllPending();
    }
}
