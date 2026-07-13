using System.Linq;
using System.Text.Json;
using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// A CoreCLR debug session over netcoredbg's Debug Adapter Protocol (via DapClient), behind IDebugSession.
/// Implements the full IDebugSession surface over DAP: launch (stop-at-entry) + state + threads + call stack
/// + suspend/resume (M3b-1), function breakpoints (M3b-2), and stepping + locals/expand (M3b-3). Attach is
/// NotSupported — we launch netcoredbg ourselves rather than attaching by port.
/// Two DAP-imposed seams to keep in mind:
///   • Frames carry Token:0/ILOffset:-1 (DAP exposes no metadata token) — DebugService.Enrich resolves them to
///     a tree node by method NAME, and breakpoints bind by the "Type.Method" name for the same reason.
///   • Locals handles ARE the DAP variablesReference: valid ONLY for the current stop, never cached across one.
/// Cross-thread discipline mirrors MonoDebugSession: the DAP read-pump fires state transitions; a lock guards
/// State + dedups. The pump must never block on a DAP response (see OnDapEvent).
public sealed class CoreClrDebugSession : IDebugSession
{
    private readonly DapClient _dap;
    private readonly object _gate = new();
    private long _stoppedThreadId;                       // opaque threadId from the last `stopped` (guarded by _gate)
    private volatile bool _initialized;
    private readonly Dictionary<string, string> _moduleNames = new();   // DAP moduleId → assembly simple name (guarded by _gate)

    // DAP stackFrame ids by OUR frame index, captured at stackTrace time. `scopes` needs the DAP id, not our index.
    // INVARIANT — a captured map belongs to ONE thread's ONE stop. DAP guarantees NO id stability and NO non-reuse
    // across stops (an id is only valid for the suspension it was issued in), so we lean on no vendor behaviour.
    // MEASURED (Task 4, netcoredbg 3.x, raw DAP probe over 8 consecutive stops): ids are currently MONOTONIC and
    // never reused ([0], [1,2], [3,4] … [13,14], zero overlap), and a DEAD id FAILS CLOSED — `scopes` with it answers
    // success:false (0x80004005) rather than serving some other frame. The REAL hazard, also MEASURED, is a LIVE id
    // belonging to the WRONG FRAME OR THREAD: that one IS served silently (a probe passing the CALLER's live frame id
    // got `Main`'s locals where `Work`'s were expected). A STOP EPOCH plus the (thread, index) checks exclude it BY
    // CONSTRUCTION, not by timing:
    //   • _stopEpoch is bumped on every `stopped` AND on every transition away from Paused (resume / step / exit /
    //     disconnect — SetState is the single choke point). Anything that changes "which stop we are in" moves it.
    //   • CallStack snapshots the epoch BEFORE the (unlocked, in-flight) stackTrace request and commits its ids only
    //     if the epoch is UNCHANGED on return. A stackTrace overtaken by a `continued`/step/new `stopped` is thus
    //     DISCARDED — it cannot write dead ids back in behind the clear that just happened. (Its RawFrames are still
    //     returned; only the id map is withheld.) A FAILED stackTrace likewise leaves no map.
    //   • FrameIdFor re-checks _frameIdsEpoch == _stopEpoch — one test that subsumes both "same stop" and "still
    //     paused" — plus the owning thread and the index range.
    // Net effect: FrameIdFor yields THIS thread's, THIS frame's, still-live id — or -1. Callers MUST read -1 as
    // "re-fetch the stack", never as "close enough". The epoch guard is DEFENCE IN DEPTH: it does not depend on
    // netcoredbg's id-allocation strategy, so do NOT remove it on the grounds that ids look monotonic today.
    // (all four fields guarded by _gate)
    private readonly List<int> _frameIds = new();
    private long _frameIdsThread = -1;   // which thread _frameIds was captured from (-1 = none)
    private long _stopEpoch;             // bumped on every stop AND every transition away from Paused
    private long _frameIdsEpoch = -1;    // the _stopEpoch _frameIds was captured in (-1 = none)

    // The active function-breakpoint set (guarded by _gate). The FuncBp instance IS the opaque handle
    // (reference identity), so BreakpointChanged/ClearBreakpoint match by reference.
    private sealed class FuncBp { public string Name = ""; public int DapId = -1; }
    private readonly List<FuncBp> _funcBps = new();

    public DebugState State { get; private set; } = DebugState.Disconnected;
    public event Action<DebugState, long?>? StateChanged;
    // Declared to satisfy IDebugSession, but NEVER invoked here (only Mono/Fake fire it): netcoredbg resolves
    // pending function breakpoints ITSELF as types load and reports the bind through a `breakpoint` event, so
    // there is nothing for a TypeLoaded re-bind pass to do. BreakpointService still subscribes; it just never runs.
    public event Action? TypeLoaded;
    // Fired on BOTH legs of netcoredbg's async bind: once from the setFunctionBreakpoints response continuation
    // (verified:false — it has not resolved yet), then again from the `breakpoint` event once it actually binds.
    public event Action<object, bool, int>? BreakpointChanged;

    // Every bound in this class comes from these two fields — one place to reason about, one place to change.
    private readonly int _handshakeTimeoutMs;
    private readonly int _requestTimeoutMs;

    public CoreClrDebugSession(string netcoredbgPath) : this(netcoredbgPath, 15_000, 5_000) { }

    /// Test seam (CoreClrTimeoutTests): shorten the bounds so the wedged-adapter test runs in milliseconds rather
    /// than seconds. Production always uses the single-argument constructor's defaults.
    public CoreClrDebugSession(string netcoredbgPath, int handshakeTimeoutMs, int requestTimeoutMs)
    {
        // REJECT non-positive bounds, never clamp them. Task.Wait(-1) is Timeout.Infinite — it waits FOREVER, which
        // would resurrect through this very seam the unbounded wait that TryRequest's comment below forbids, and with
        // it the whole-engine freeze this class was hardened against. 0 is refused too: a bound that expires before
        // the request is even sent is not a shorter timeout, it is a broken session that answers empty to everything.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(handshakeTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestTimeoutMs);
        _dap = new DapClient(netcoredbgPath);
        _handshakeTimeoutMs = handshakeTimeoutMs;
        _requestTimeoutMs = requestTimeoutMs;
    }

    // THE ONE PLACE THIS CLASS EVER WAITS ON A DAP RESPONSE. Every bounded wait — the three handshake steps in Launch,
    // TryRequest's four reads, and Suspend/Resume/Step — goes through here; do not hand-roll another `.Wait(ms)`.
    //
    // NEVER go unbounded. These waits run inside RpcApi.Guarded's process-wide SemaphoreSlim(1,1) (RpcApi.cs:15,28-32),
    // which serializes EVERY engine RPC — tree, decompile, search, analyze, inspect, resources. An alive-but-unresponsive
    // netcoredbg would hold that gate forever and freeze the ENTIRE engine, not just debugging.
    //
    // Wait for the bound, then ABANDON. Observing the abandoned task's eventual fault is NOT OPTIONAL: the task stays in
    // DapClient._pending, and FailAllPending() faults it at teardown — with nobody left awaiting, that lands as an
    // UNOBSERVED task exception. Benign by default (nothing here sets ThrowUnobservedTaskExceptions), but it is garbage
    // the old unbounded `.Result` never made, so observe-and-drop it. Costs no wait: the continuation runs later, on
    // whoever faults the task, never on this thread.
    //
    // Returns TRUE only when the task COMPLETED inside the bound. A task that completed FAULTED — the normal shape of a
    // DEAD adapter, where DapClient faults the request the moment it cannot be sent or answered — makes Wait ITSELF
    // throw the AggregateException out of here, straight into the caller's catch, which degrades to empty. That is the
    // fast path, not an error path: it is what keeps a crashed netcoredbg from costing a full bound per click.
    private static bool WaitBounded(Task t, int ms)
    {
        if (t.Wait(ms)) return true;
        t.ContinueWith(static x => { _ = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        return false;
    }

    // Await a DAP response with a BOUND; false on timeout, and the caller degrades to an empty result.
    // On timeout, return WITHOUT touching t.Result — reading it would block again, UNBOUNDED, defeating the entire
    // point of the bound. (See WaitBounded for why the wait is bounded at all.)
    // This bounds the READ only. The matching WRITE hazard — a deaf adapter blocking the send itself, BEFORE we ever
    // get here — is DapClient's job (see its Send: the frame is queued, never written on this thread).
    private bool TryRequest(string command, object? args, out JsonElement body)
    {
        body = default;
        var t = _dap.Request(command, args);
        if (!WaitBounded(t, _requestTimeoutMs)) return false;   // wedged → degrade to empty AND release the gate
        // WaitBounded returned TRUE, so the task is COMPLETE — and if it completed FAULTED, its Wait ITSELF already threw
        // the AggregateException (→ the caller's catch → empty), so this line is only ever reached on RanToCompletion.
        // t.Result can therefore neither block nor throw here; it just reads the settled value.
        body = t.Result;
        return true;
    }

    private void SetState(DebugState s, long? tid)
    {
        lock (_gate)
        {
            if (State == s) return;
            State = s;
            // Frame ids live only while paused: DAP scopes them to the current suspension, so drop them the moment we
            // run. Bumping the epoch does more than clear — it also POISONS any stackTrace still in flight, which
            // would otherwise commit this dead stop's ids right back over the clear.
            if (s != DebugState.Paused) { _frameIds.Clear(); _frameIdsThread = -1; _frameIdsEpoch = -1; _stopEpoch++; }
        }
        StateChanged?.Invoke(s, tid);   // OUTSIDE the lock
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
        if (!WaitBounded(_dap.Request("initialize", new { clientID = "dnspy", adapterID = "coreclr", linesStartAt1 = true, columnsStartAt1 = true, pathFormat = "path" }), _handshakeTimeoutMs))
            throw new Exception("netcoredbg: initialize timed out");
        if (!WaitBounded(_dap.Request("launch", new { program, stopAtEntry = true }), _handshakeTimeoutMs))
            throw new Exception("netcoredbg: launch timed out");
        if (!Spin(() => _initialized, 100)) throw new Exception("netcoredbg: no 'initialized' event");
        if (!WaitBounded(_dap.Request("configurationDone"), _handshakeTimeoutMs))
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
            case "breakpoint": OnBreakpointEvent(body); break;
            case "stopped":
                long tid = 0;
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("threadId", out var t)) tid = t.GetInt64();
                // A NEW stop → new epoch, even if SetState below dedups (Paused → Paused): the previous stop's frame
                // ids are dead, and the epoch is what makes FrameIdFor say so.
                lock (_gate) { _stoppedThreadId = tid; _stopEpoch++; }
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
            if (!TryRequest("threads", null, out var body)) return Array.Empty<ThreadInfo>();
            var list = new List<ThreadInfo>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("threads", out var arr))
                foreach (var th in arr.EnumerateArray())
                {
                    // Skip a malformed entry instead of losing the WHOLE list. GetProperty("id") throws when the
                    // key is absent, and GetInt64() throws on a non-integer — either would hit the outer catch and
                    // degrade EVERY thread to none. The ValueKind guard is load-bearing: TryGetInt64 itself throws
                    // InvalidOperationException when ValueKind isn't Number. (Same defence as CallStack's id read.)
                    if (!th.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number
                        || !idEl.TryGetInt64(out long id)) continue;
                    list.Add(new ThreadInfo(id, th.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : ""));
                }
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
            // The stop we are asking about. The request below runs with NO lock held (never hold _gate across a DAP
            // await), so the pump can resume/re-stop us mid-flight — the epoch is how we find out on the way back.
            long epoch;
            lock (_gate) epoch = _stopEpoch;
            // Deliberately do NOT clear the frame-id map on a timeout (the catch below still clears on a FAULT).
            // A timeout says "no answer", not "the ids are stale" — their validity is governed by the epoch check
            // in FrameIdFor, not by this request's outcome. Clearing here would only force the next Locals into an
            // extra round-trip against an adapter we already know is wedged, costing another full timeout.
            if (!TryRequest("stackTrace", new { threadId }, out var body)) return Array.Empty<RawFrame>();
            var raw = new List<RawFrame>();
            var ids = new List<int>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("stackFrames", out var arr))
            {
                int i = 0;
                foreach (var f in arr.EnumerateArray())
                {
                    string method = f.TryGetProperty("name", out var nm) ? (nm.GetString() ?? "?") : "?";
                    // -1 (not an exception) on a non-Int32 id: GetInt32() would throw on 1.5 or 2^40, and the outer
                    // catch would swallow it — degrading the ENTIRE call stack to empty. The ValueKind guard is load-
                    // bearing: TryGetInt32 itself throws InvalidOperationException when ValueKind isn't Number.
                    ids.Add(f.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number
                        && idEl.TryGetInt32(out var fid) ? fid : -1);
                    raw.Add(new RawFrame(i++, method, ResolveAsm(f), 0, -1));
                }
            }
            lock (_gate)
            {
                // The stop we asked about ended while the request was in flight (resumed/stepped, or a new stop
                // began) → these ids are already dead. Refuse to commit; a later FrameIdFor then returns -1 and the
                // caller re-fetches. Committing would resurrect ids from a stop that is over.
                // Otherwise: replace + record the owner — the ids die with this stop, and belong to THIS thread only.
                if (_stopEpoch == epoch)
                {
                    _frameIds.Clear(); _frameIds.AddRange(ids);
                    _frameIdsThread = threadId; _frameIdsEpoch = epoch;
                }
            }
            return raw;                 // the frames themselves are still good to show, on BOTH paths
        }
        // On failure the map would be STALE (ids from an earlier stop) — clear it rather than leave a live-looking lie.
        catch { lock (_gate) { _frameIds.Clear(); _frameIdsThread = -1; _frameIdsEpoch = -1; } return Array.Empty<RawFrame>(); }
    }

    // The DAP stackFrame id for (thread, frame index) from the last stackTrace, or -1 if unknown — no map, a map
    // captured in an OLDER stop (the epoch test also covers "we have since resumed"), a map belonging to a DIFFERENT
    // thread, or an out-of-range index. All three checks earn their keep: a DEAD id fails closed at netcoredbg
    // (`scopes` → success:false), but a LIVE id for the WRONG frame or thread is answered SILENTLY with that other
    // frame's variables (MEASURED) — the (epoch, thread, index) triple is what rules that out. Callers MUST treat
    // -1 as "re-fetch the stack", never as a usable id.
    private int FrameIdFor(long threadId, int frameIndex)
    {
        lock (_gate)
            return _frameIdsEpoch == _stopEpoch && _frameIdsThread == threadId
                && frameIndex >= 0 && frameIndex < _frameIds.Count
                ? _frameIds[frameIndex] : -1;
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
        try { long tid; lock (_gate) tid = _stoppedThreadId; WaitBounded(_dap.Request("pause", new { threadId = tid }), _requestTimeoutMs); } catch { }
    }

    public void Resume()
    {
        try { long tid; lock (_gate) tid = _stoppedThreadId; WaitBounded(_dap.Request("continue", new { threadId = tid }), _requestTimeoutMs); } catch { }
    }

    public void Detach() => Dispose();
    public void Dispose() { try { _dap.Dispose(); } catch { } SetState(DebugState.Disconnected, null); }

    // ── Breakpoints (M3b-2): function breakpoints via DAP setFunctionBreakpoints ──

    // Register a function breakpoint by "Type.Method" name and (re)send the WHOLE set (DAP setFunctionBreakpoints
    // REPLACES, never appends). Returns the FuncBp as the opaque handle; the verified state arrives async via
    // BreakpointChanged (from the response continuation, then any `breakpoint` event). methodToken/ilOffset are
    // unused — netcoredbg breaks at method entry.
    public object? SetBreakpoint(string typeFullName, uint methodToken, int ilOffset, string methodName)
    {
        // RECONCILED LIVE (Task 5 Step 4, netcoredbg 3.x on macOS): the accepted name is "Type.Method" with NO
        // signature and NO assembly qualifier — e.g. "Program.Work" (params dropped, mirroring the frame `name`
        // seam of Task 4; a namespaced type reads "Ns.Type.Method"). Confirmed end-to-end: netcoredbg async-verifies
        // this exact string and the breakpoint binds + HITS at method entry.
        string name = string.IsNullOrEmpty(methodName) ? typeFullName : $"{typeFullName}.{methodName}";
        var fb = new FuncBp { Name = name };
        lock (_gate) _funcBps.Add(fb);
        SendFunctionBreakpoints();
        return fb;
    }

    public void ClearBreakpoint(object handle)
    {
        lock (_gate) { if (handle is FuncBp fb) _funcBps.Remove(fb); }
        SendFunctionBreakpoints();
    }

    // Re-send the whole set. Process the response OFF the caller's stack (a continuation) so BreakpointChanged
    // never fires synchronously inside BreakpointService's lock (avoids reentrancy). DapClient completes the
    // Request on the threadpool (RunContinuationsAsynchronously), so the continuation is off the DAP pump too.
    // This is the one wait-free DAP call in the class — it never blocks the caller, so it does NOT go through
    // WaitBounded; but it owes the same debt, and the `else` below is how it pays it (see there).
    private void SendFunctionBreakpoints()
    {
        FuncBp[] snapshot;
        lock (_gate) snapshot = _funcBps.ToArray();
        var args = new { breakpoints = snapshot.Select(b => new { name = b.Name }).ToArray() };
        _dap.Request("setFunctionBreakpoints", args).ContinueWith(t =>
        {
            if (t.Status == TaskStatus.RanToCompletion) ApplyBreakpointResponse(t.Result, snapshot);
            // OBSERVE the fault, exactly as WaitBounded does for the blocking calls: a dead or wedged adapter makes
            // DapClient fault this request (Send refused it, or FailAllPending got it at teardown), and a faulted task
            // whose Exception nobody ever reads is an UNOBSERVED task exception. Benign by default — but this is the
            // ONLY DAP call here with no awaiter at all, so if we don't read it, nothing ever will.
            else _ = t.Exception;
        });
    }

    // The setFunctionBreakpoints response returns Breakpoint[] in REQUEST ORDER: correlate by index → record
    // each DAP id, and fire BreakpointChanged with the verified state.
    // RECONCILED LIVE (netcoredbg 3.x): the response bp is {id:<number>, line, verified} — `verified` is ALWAYS
    // false at this point. netcoredbg resolves function breakpoints ASYNC and reports the actual bind through a
    // later `breakpoint` event (see OnBreakpointEvent), so this initial false is expected, not a failure. No
    // `offset`/`instructionReference` field is present → ReadIlOffset yields -1 (bind at method entry).
    private void ApplyBreakpointResponse(JsonElement body, FuncBp[] snapshot)
    {
        try
        {
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("breakpoints", out var arr)) return;
            int idx = 0;
            foreach (var bpEl in arr.EnumerateArray())
            {
                if (idx >= snapshot.Length) break;
                var fb = snapshot[idx++];
                bool verified = bpEl.TryGetProperty("verified", out var v) && v.GetBoolean();
                int id = bpEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : -1;
                lock (_gate) { if (id >= 0) fb.DapId = id; }
                BreakpointChanged?.Invoke(fb, verified, ReadIlOffset(bpEl));
            }
        }
        catch { }
    }

    // netcoredbg's DAP breakpoint object carries NO IL offset for function breakpoints; -1 means "bind at method
    // entry" (BreakpointService maps that to the method's first decompiled line).
    // RECONCILED LIVE (Step 4): neither the setFunctionBreakpoints response ({id,line,verified}) nor the
    // `breakpoint` event ({endLine,id,line,verified}) exposes "offset"/"instructionReference" — only a source
    // `line` (0, and in original-source coords → inapplicable to the decompiled view). So this always returns -1;
    // the "offset" probe stays defensive in case a future netcoredbg starts emitting one.
    private static int ReadIlOffset(JsonElement bpEl)
        => bpEl.TryGetProperty("offset", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : -1;

    // A `breakpoint` event upgrades a pending function breakpoint to verified once netcoredbg resolves it.
    // RECONCILED LIVE (netcoredbg 3.x): shape is {"reason":"changed","breakpoint":{endLine,id,line,verified}};
    // `id` is a number equal to the setFunctionBreakpoints response id. Map DAP id → FuncBp handle and fire
    // BreakpointChanged. Runs on the DAP pump thread — non-blocking (reads the set + fires the event; no DAP await).
    private void OnBreakpointEvent(JsonElement body)
    {
        try
        {
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("breakpoint", out var bpEl)) return;
            int id = bpEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : -1;
            if (id < 0) return;
            FuncBp? fb;
            lock (_gate) fb = _funcBps.FirstOrDefault(b => b.DapId == id);
            if (fb is null) return;
            bool verified = bpEl.TryGetProperty("verified", out var v) && v.GetBoolean();
            BreakpointChanged?.Invoke(fb, verified, ReadIlOffset(bpEl));
        }
        catch { }
    }

    // ── Stepping + locals (M3b-3); attach is not a CoreCLR concept here — we launch netcoredbg ourselves ──
    public void Attach(string host, int port) => throw new NotSupportedException("CoreCLR sessions launch, not attach-by-port");
    // Single-step the given thread. Publish Running FIRST — this is LOAD-BEARING, not cosmetic: the app
    // refreshes the Variables tree and the paused-line highlight on `.onChange(of: debug.state){ if s == .paused }`
    // (WorkspaceView.swift:72-73), and SetState DEDUPES a same-state transition — so a step that went
    // Paused→Paused would leave the app stale. MonoDebugSession.Step publishes Running before its resume for
    // exactly this reason.
    // RECONCILED LIVE (Task 4, raw DAP dump): all three commands are accepted as `stepIn`/`next`/`stepOut` with
    // {threadId} and each answers success:{} — and netcoredbg DOES emit its own `continued`
    // ({allThreadsContinued:true, threadId}) before that response, followed by stopped{reason:"step"}. So the pump
    // would publish Running on its own; ours just gets there first and netcoredbg's is then deduped by SetState.
    // The belt stays: the ordering is ours by construction (we set Running before the request is even sent), so the
    // state is guaranteed to CYCLE paused→running→paused rather than depending on a vendor event we don't control,
    // and any step variant that does NOT emit `continued` is covered too.
    // ⚠ NOT TEST-PINNED — DO NOT DELETE THE SetState BELOW ON THE STRENGTH OF A GREEN SUITE. Precisely because
    // netcoredbg emits `continued` first (and DapClient's pump is a single FIFO thread, so a test cannot observe the
    // later `stopped` without having already seen it), CoreClrStepLocalsTests' cycle assertion is satisfied by the
    // VENDOR's event alone: removing this line leaves every test green while dropping the by-construction guarantee.
    // Pinning it would take a fake DAP adapter that withholds `continued`. Kept deliberately; see that test's doc.
    public void Step(long threadId, StepKind kind)
    {
        string cmd = kind switch { StepKind.Into => "stepIn", StepKind.Out => "stepOut", _ => "next" };
        SetState(DebugState.Running, null);   // deliberate + by construction, NOT covered by a live test (see above)
        try { WaitBounded(_dap.Request(cmd, new { threadId }), _requestTimeoutMs); } catch { }   // off the pump, like Suspend/Resume
    }
    // The frame's locals + params, flattened from the DAP scopes. netcoredbg already renders `value` as a
    // display string, so (unlike Mono) NO value formatter is needed. Handles are the DAP variablesReference,
    // valid ONLY for the current stop — re-resolved from the live suspension each call, never cached.
    public IReadOnlyList<LocalInfo> Locals(long threadId, int frameIndex)
    {
        try
        {
            // -1 = no map, a map for a DIFFERENT thread, or a bad index → (re-)fetch this thread's stack, then retry.
            // Never work around a -1: FrameIdFor is all that stands between us and a LIVE id for the WRONG frame,
            // which netcoredbg serves silently with THAT frame's variables (a dead id, by contrast, just fails).
            int frameId = FrameIdFor(threadId, frameIndex);
            if (frameId < 0) { CallStack(threadId); frameId = FrameIdFor(threadId, frameIndex); }
            if (frameId < 0) return Array.Empty<LocalInfo>();

            if (!TryRequest("scopes", new { frameId }, out var body)) return Array.Empty<LocalInfo>();
            var list = new List<LocalInfo>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("scopes", out var arr))
                foreach (var sc in arr.EnumerateArray())
                {
                    // Skip a statics/globals scope — Mono's Locals surfaces only this+params+locals, and we match it.
                    // CONFIRMED DEAD CODE against netcoredbg: this `continue` has never once fired, and Task 6 settled
                    // WHY. `scopes` returns EXACTLY ONE scope, with params AND locals already flattened into it:
                    //     {"expensive": false, "name": "Locals", "namedVariables": N, "variablesReference": 1}
                    // (Task 4, raw DAP dump, N=2 for Program.Work's `a` + `x`; re-measured in Task 6 THROUGH this
                    // method, N=3 for Probe.Inspect — both params AND its own local `sum`.) There is no "Arguments"/
                    // "Statics"/"Globals" scope at all — and the node this skip was really written against, netcoredbg's
                    // "Static members", is NOT a scope either: it arrives as a CHILD of an expanded object, where
                    // ReadVariables deliberately KEEPS it (see there). Nothing this filter names is reachable today.
                    // KEPT ANYWAY: one string compare per scope buys a guard for a future netcoredbg — or a second DAP
                    // backend — that does emit such a scope, which DAP expressly permits. It identifies statics
                    // POSITIVELY, by name (ordinal equality, not Contains), rather than by the `expensive` flag: DAP's
                    // `expensive` means "costly to fetch", NOT "is statics", so keying off it would risk silently
                    // dropping the ONLY scope there is and serving an always-empty Variables tree.
                    string scopeName = sc.TryGetProperty("name", out var sn) ? (sn.GetString() ?? "") : "";
                    if (scopeName is "Statics" or "Globals" or "Static members") continue;

                    // TryGetInt32, not GetInt32 — the same defence as CallStack's frame-id read: the Number guard
                    // does NOT prevent a FormatException on 1.5 or a value past Int32, and the outer catch would
                    // swallow it, silently emptying the WHOLE scope list. 0 = "no variables" → skipped below.
                    int vr = sc.TryGetProperty("variablesReference", out var vrEl) && vrEl.ValueKind == JsonValueKind.Number
                        && vrEl.TryGetInt32(out var vrv) ? vrv : 0;
                    if (vr != 0) list.AddRange(ReadVariables(vr));   // flatten every kept scope, in order
                }
            return list;
        }
        catch { return Array.Empty<LocalInfo>(); }
    }

    // Children of the value the handle points at — the handle IS the DAP variablesReference. A stale
    // reference (used after a resume) makes netcoredbg fault → caught → empty (no throw).
    // <= 0, not != 0: a DAP variablesReference is always POSITIVE (0 = leaf), but int.TryParse happily
    // accepts "-5", which would otherwise be sent to netcoredbg as if it were a real handle.
    public IReadOnlyList<LocalInfo> ExpandValue(string handle)
    {
        if (!int.TryParse(handle, out int varRef) || varRef <= 0) return Array.Empty<LocalInfo>();
        try { return ReadVariables(varRef); }
        catch { return Array.Empty<LocalInfo>(); }
    }

    // DAP variables{variablesReference} → LocalInfo[]. A child's own variablesReference is both its
    // HasChildren flag (0 = leaf) and its Handle. Runs on the RPC/caller thread, never the pump.
    // RECONCILED LIVE (Task 4, raw DAP dump): a variable is
    //     {"evaluateName":"a", "name":"a", "type":"int", "value":"0", "variablesReference":0}
    // — exactly the four fields read below (`evaluateName` is netcoredbg's expression round-trip; we have no watch
    // window yet, so we ignore it), with `value` already rendered as a display string (hence no Mono-style formatter)
    // and `variablesReference:0` marking a leaf.
    // "Static members" — MEASURED, and no longer the inference it used to be. Task 6 (CoreClrExpandValueTests,
    // netcoredbg 3.2.0-1 / net10.0, live THROUGH this method, 3/3 identical runs) expanded an object with a static
    // field for the first time. netcoredbg DOES synthesize the node, and it arrives as a CHILD of the expanded object,
    // NEVER as a scope (which is why the scope-name skip in Locals is dead code — see there):
    //     {"name":"Static members", "type":"", "value":"", "variablesReference":4}
    // Note the EMPTY type AND EMPTY value — it is a pure container, not a rendered value. That pair is NOT an
    // identifying invariant, though, and must NOT be used as one (nothing we measured rules out some other child
    // arriving empty/empty). What actually separates it from a genuinely empty leaf is its NON-ZERO
    // variablesReference — expanding THAT handle in turn yields the statics themselves (the fixture's `Thing` →
    // {"name":"Count","type":"int","value":"3"}). Identify it by the handle, never by `type == "" && value == ""`.
    // We deliberately KEEP it (the M3b-3 decision, now on measured ground): dnSpy's own Locals/Watch shows static
    // members; the node arrives already LAZY — behind its own handle, so it costs NOTHING (no extra `variables`
    // round-trip) until the user actually expands it; and dropping a node on a display-string match would discard real
    // data the backend handed us just to look more like Mono, whose omission of statics is a limitation, not a spec.
    // The two backends are allowed to differ in richness.
    private List<LocalInfo> ReadVariables(int variablesReference)
    {
        var list = new List<LocalInfo>();
        if (!TryRequest("variables", new { variablesReference }, out var body)) return list;   // wedged → empty
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("variables", out var arr))
            foreach (var v in arr.EnumerateArray())
            {
                string name = v.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                string value = v.TryGetProperty("value", out var val) ? (val.GetString() ?? "") : "";
                string type = v.TryGetProperty("type", out var t) ? (t.GetString() ?? "") : "";
                // TryGetInt32 (see Locals): a non-Int32 Number would throw out of the whole variables read,
                // emptying the ENTIRE list rather than degrading this one child to a leaf.
                int childRef = v.TryGetProperty("variablesReference", out var cr) && cr.ValueKind == JsonValueKind.Number
                    && cr.TryGetInt32(out var crv) ? crv : 0;
                list.Add(new LocalInfo(name, value, type, childRef != 0, childRef.ToString()));
            }
        return list;
    }
}
