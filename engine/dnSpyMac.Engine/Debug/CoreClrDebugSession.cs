using System.Text.Json;
using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// A CoreCLR debug session over netcoredbg's Debug Adapter Protocol (via DapClient), behind IDebugSession.
/// M3b-1 scope: launch (stop-at-entry) + state + threads + call stack + suspend/resume. Breakpoints,
/// stepping, and locals are stubbed (M3b-2/M3b-3). Frames carry Token:0/ILOffset:-1 — DebugService.Enrich
/// resolves them to a tree node by method NAME (DAP gives no metadata token). Cross-thread discipline
/// mirrors MonoDebugSession: the DAP read-pump fires state transitions; a lock guards State + dedups.
public sealed class CoreClrDebugSession : IDebugSession
{
    private readonly DapClient _dap;
    private readonly object _gate = new();
    private long _stoppedThreadId;                       // opaque threadId from the last `stopped` (guarded by _gate)
    private volatile bool _initialized;
    private readonly Dictionary<string, string> _moduleNames = new();   // DAP moduleId → assembly simple name (guarded by _gate)

    public DebugState State { get; private set; } = DebugState.Disconnected;
    public event Action<DebugState, long?>? StateChanged;
    public event Action? TypeLoaded;                     // wired in M3b-2; never fired in M3b-1
    public event Action<object, bool, int>? BreakpointChanged;   // fired in Task 5

    public CoreClrDebugSession(string netcoredbgPath) => _dap = new DapClient(netcoredbgPath);

    private void SetState(DebugState s, long? tid)
    {
        lock (_gate) { if (State == s) return; State = s; }
        StateChanged?.Invoke(s, tid);
    }

    private static bool Spin(Func<bool> cond, int iters)
    {
        for (int i = 0; i < iters; i++) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }

    // Launch `program` under netcoredbg and configure to stop at entry. Returns once the DAP handshake
    // completes; the entry `stopped` arrives asynchronously via the pump and drives StateChanged(Paused).
    public void Launch(string program)
    {
        _dap.OnEvent += OnDapEvent;                      // subscribe BEFORE launching so no event is missed
        _dap.Start();
        SetState(DebugState.Connecting, null);
        if (!_dap.Request("initialize", new { clientID = "dnspy", adapterID = "coreclr", linesStartAt1 = true, columnsStartAt1 = true, pathFormat = "path" }).Wait(15_000))
            throw new Exception("netcoredbg: initialize timed out");
        if (!_dap.Request("launch", new { program, stopAtEntry = true }).Wait(15_000))
            throw new Exception("netcoredbg: launch timed out");
        if (!Spin(() => _initialized, 100)) throw new Exception("netcoredbg: no 'initialized' event");
        if (!_dap.Request("configurationDone").Wait(15_000))
            throw new Exception("netcoredbg: configurationDone timed out");
    }

    // Runs on the DAP read-pump thread — MUST be non-blocking (NO Request().Wait() here: it would deadlock
    // the pump against the response it awaits). Flags + state transitions + the module map only.
    private void OnDapEvent(string ev, JsonElement body)
    {
        switch (ev)
        {
            case "initialized": _initialized = true; break;
            case "module": CaptureModule(body); break;
            case "stopped":
                long tid = 0;
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("threadId", out var t)) tid = t.GetInt64();
                lock (_gate) _stoppedThreadId = tid;
                SetState(DebugState.Paused, tid);         // opaque threadId — feeds StateChanged + CallStack
                break;
            case "continued": SetState(DebugState.Running, null); break;
            case "terminated":
            case "exited": SetState(DebugState.Exited, null); break;
        }
    }

    // DAP `module` event → remember moduleId → assembly SIMPLE name (strip .dll), so CallStack can map a
    // frame's moduleId to the name DebugService.Enrich matches against _ws.Modules[i].Assembly.Name.
    // RECONCILED (netcoredbg 3.x, net10.0): shape is {"module":{"id","name","path","symbolStatus"},"reason"};
    // `id` is a STRING (the assembly MVID GUID, e.g. "89d6bd8c-5f59-…"), `name` includes ".dll" ("CoreDebuggee.dll").
    // The number-vs-string guard below stays defensive, but live `id` is always a string.
    private void CaptureModule(JsonElement body)
    {
        try
        {
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("module", out var m)) return;
            string id = m.TryGetProperty("id", out var idEl)
                ? (idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : idEl.GetString() ?? "") : "";
            string name = m.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (id.Length > 0) lock (_gate) _moduleNames[id] = name;
        }
        catch { }
    }

    public IReadOnlyList<ThreadInfo> Threads()
    {
        try
        {
            var body = _dap.Request("threads").Result;
            var list = new List<ThreadInfo>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("threads", out var arr))
                foreach (var th in arr.EnumerateArray())
                    list.Add(new ThreadInfo(th.GetProperty("id").GetInt64(),
                        th.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : ""));
            return list;
        }
        catch { return Array.Empty<ThreadInfo>(); }
    }

    // DAP stackTrace → RawFrame. No metadata token / IL offset exists in DAP → Token:0, ILOffset:-1;
    // DebugService.Enrich resolves the method NAME to a nodeId (the M3b-1 seam).
    // RECONCILED (netcoredbg 3.x, net10.0) — the frame `name` format Task 4 must parse is "<Type>.<Method>()":
    //   entry frame → "Program.Main()"; a deeper frame → "Program.Work()". Observed facts:
    //   • trailing "()" is always present, but PARAMETERS ARE NOT RENDERED ("Work(int a)" shows as
    //     "Program.Work()"), so overloads are indistinguishable by name alone;
    //   • no assembly prefix; the type carries its namespace when it has one (the fixture's `Program` is in the
    //     global namespace, so no namespace segment appears — a namespaced type would read "Ns.Type.Method()");
    //   • every frame carries a string `moduleId` equal to the `module` event's `id` (the assembly MVID), so
    //     ResolveAsm maps it to the assembly simple name (e.g. "CoreDebuggee") — the Task 5 name-seam works.
    public IReadOnlyList<RawFrame> CallStack(long threadId)
    {
        try
        {
            var body = _dap.Request("stackTrace", new { threadId }).Result;
            var raw = new List<RawFrame>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("stackFrames", out var arr))
            {
                int i = 0;
                foreach (var f in arr.EnumerateArray())
                {
                    string method = f.TryGetProperty("name", out var nm) ? (nm.GetString() ?? "?") : "?";
                    raw.Add(new RawFrame(i++, method, ResolveAsm(f), 0, -1));
                }
            }
            return raw;
        }
        catch { return Array.Empty<RawFrame>(); }
    }

    // The frame's assembly simple name via the module-event table; "" if unmapped.
    private string ResolveAsm(JsonElement frame)
    {
        try
        {
            if (frame.TryGetProperty("moduleId", out var mid))
            {
                string id = mid.ValueKind == JsonValueKind.Number ? mid.GetRawText() : mid.GetString() ?? "";
                lock (_gate) if (_moduleNames.TryGetValue(id, out var name)) return name;
            }
        }
        catch { }
        return "";
    }

    public void Suspend()
    {
        try { long tid; lock (_gate) tid = _stoppedThreadId; _dap.Request("pause", new { threadId = tid }).Wait(5_000); } catch { }
    }

    public void Resume()
    {
        try { long tid; lock (_gate) tid = _stoppedThreadId; _dap.Request("continue", new { threadId = tid }).Wait(5_000); } catch { }
    }

    public void Detach() => Dispose();
    public void Dispose() { try { _dap.Dispose(); } catch { } SetState(DebugState.Disconnected, null); }

    // ── Deferred to M3b-2 / M3b-3 ──
    public void Attach(string host, int port) => throw new NotSupportedException("CoreCLR sessions launch, not attach-by-port");
    public void Step(long threadId, StepKind kind) { /* M3b-3 */ }
    public object? SetBreakpoint(string typeFullName, uint methodToken, int ilOffset, string methodName) => null;   // implemented in Task 5
    public void ClearBreakpoint(object handle) { /* M3b-2 */ }
    public IReadOnlyList<LocalInfo> Locals(long threadId, int frameIndex) => Array.Empty<LocalInfo>();   // M3b-3
    public IReadOnlyList<LocalInfo> ExpandValue(string handle) => Array.Empty<LocalInfo>();              // M3b-3
}
