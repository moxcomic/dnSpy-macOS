using System.Net;
using Mono.Debugger.Soft;
using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Real SDB attach via the vendored Mono.Debugger.Soft. Wraps a VirtualMachine behind IDebugSession:
/// connect, a background event-pump thread mapping SDB events to DebugState, suspend/resume, thread
/// list, and per-frame RawFrame (method name + declaring-assembly SIMPLE name + metadata token + IL
/// offset) that DebugService.Enrich resolves to a tree node. Selected by DefaultFactory when
/// DNSPY_FAKE_DEBUG != 1; the fake path still uses FakeDebugSession.
public sealed class MonoDebugSession : IDebugSession
{
    private VirtualMachine? _vm;
    private Thread? _pump;
    private volatile bool _stop;
    // Set when a breakpoint/step hit or a manual Suspend intentionally paused the target, so the event
    // pump's post-event auto-resume won't blanket-resume past that stop. Cleared by Resume().
    private volatile bool _intentionallySuspended;
    // The in-flight one-shot step request (create+enable → Resume → StepEvent → disable). Held so the
    // pump can disable it exactly once when it fires; else it would re-trigger on every subsequent line.
    private StepEventRequest? _stepRequest;
    private readonly object _gate = new();
    // The bound Attach applies to every SDB reply wait on this session (see Attach's SetReplyTimeout).
    private readonly int _replyTimeoutMs;
    // The bound Attach applies to the SDB CONNECT HANDSHAKE (VirtualMachineManager.Connect). Separate from the reply
    // bound because the handshake runs BEFORE the reply bound is even in force (SetReplyTimeout is reached only after
    // Connect returns), and it is bounded by a different mechanism — a worker Wait, not the vendored ReplyTimeoutMs.
    private readonly int _handshakeTimeoutMs;

    public MonoDebugSession() : this(10_000, 10_000) { }

    /// Preserved so T4's MonoTimeoutTests keeps compiling (it constructs `new MonoDebugSession(replyTimeoutMs)`): a
    /// shorter reply bound for the pump/wedge tests, production handshake bound.
    public MonoDebugSession(int replyTimeoutMs) : this(replyTimeoutMs, 10_000) { }

    /// Test seam: shorten the reply and/or handshake bounds so the wedged-target tests run in ms rather than seconds.
    /// Production always uses the parameterless constructor's defaults (DebugService.DefaultFactory).
    public MonoDebugSession(int replyTimeoutMs, int handshakeTimeoutMs)
    {
        // REJECT non-positive, never clamp — 0 means INFINITE (the reply bound to the vendored library, its documented
        // "0 = infinite = upstream"; and a Task.Wait(0) handshake bound would time out INSTANTLY). Either 0 silently
        // restores an unbounded/broken state while reading like "a shorter timeout"; negative is refused for the same
        // reason. Same rule, same reasoning, as CoreClrDebugSession's test seam.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(replyTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(handshakeTimeoutMs);
        _replyTimeoutMs = replyTimeoutMs;
        _handshakeTimeoutMs = handshakeTimeoutMs;
    }

    public DebugState State { get; private set; } = DebugState.Disconnected;
    public event Action<DebugState, long?>? StateChanged;

    // Fire each transition at most once so a manual Suspend/Resume and a pump event can't double-emit
    // the same state. Off-thread invocation is safe downstream (DebugService generation-fence + app
    // @MainActor hop) — no locking is added there.
    private void SetState(DebugState s, long? tid)
    {
        lock (_gate) { if (State == s) return; State = s; StateChanged?.Invoke(s, tid); }
    }

    public void Attach(string host, int port)
    {
        var ep = new IPEndPoint(IPAddress.Parse(host), port);
        // Bound the SDB connect HANDSHAKE. VirtualMachineManager.Connect runs the whole DWP handshake — a raw
        // socket Receive of the handshake string, then the VM_GetVersion reply exchange — on THIS thread, which
        // holds RpcApi's process-wide semaphore. A target that accepts the TCP connection but never completes the
        // handshake (SIGSTOPped before attach — you attach BECAUSE it's hung; or a wrong host:port that accepts
        // but never speaks DWP) would otherwise park here forever and freeze the WHOLE engine (tree, decompile,
        // search), not just debugging. SetReplyTimeout below cannot help: it is reached only AFTER Connect returns.
        // Bound Connect on a worker and abandon it on timeout. DELIBERATELY NOT a socket ReceiveTimeout — the SDB
        // receiver thread shares this socket and must wait on it indefinitely (events arrive at arbitrary
        // intervals); a ReceiveTimeout surviving into its steady loop would tear the connection down and break the
        // event pump. A worker Wait touches no socket timeout and cannot do that.
        var connect = Task.Run(() => VirtualMachineManager.Connect(ep));
        // Task.Wait(int) has THREE outcomes, and the middle one is the trap:
        //   • timed out          → returns false → abandon the worker + throw TimeoutException below
        //   • completed FAULTED  → THROWS AggregateException(inner) — it does NOT return — so unwrap it, or a
        //                          refused/reset Connect surfaces AggregateException and breaks callers that
        //                          catch SocketException (MonoAttachIntegrationTests retries on exactly that).
        //   • completed OK       → returns true → GetResult() hands back the VM
        bool completed;
        try
        {
            completed = connect.Wait(_handshakeTimeoutMs);
        }
        catch (AggregateException ae) when (ae.InnerException is not null)
        {
            throw ae.InnerException;   // restore the original SocketException (or whatever Connect threw)
        }
        if (!completed)
        {
            // Observe the abandoned task's eventual fault so it is not an unobserved task exception (same
            // discipline as CoreCLR's WaitBounded). The worker + any started receiver thread are IsBackground and
            // die with the process; only a socket leaks until exit — a LEAK, not a freeze. DebugService.Attach
            // catches this, tears down, returns AttachResult(false, …), and releases the process-wide semaphore.
            connect.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            throw new TimeoutException(
                $"mono attach: the SDB handshake to {host}:{port} did not complete within {_handshakeTimeoutMs} ms (target alive but not answering).");
        }
        _vm = connect.GetAwaiter().GetResult();   // completed successfully → hand back the VM
        // Bound every reply wait (vendored patch #3; the library's default is infinite). A target that is ALIVE but
        // SILENT — wedged, not dead — would otherwise block an SDB read forever INSIDE RpcApi's process-wide
        // semaphore and freeze the whole engine: assembly tree, decompilation, search, analyze, not just debugging.
        // A DEAD target is already handled (the receive thread sets `disconnected` → VMDisconnectedException).
        // 10 s is deliberately generous — the claim is "not forever", not "snappy". Threads/CallStack/Locals/
        // ExpandValue already `catch → return empty` and DebugService wraps Pause/Resume/Step, so the resulting
        // TimeoutException degrades exactly like CoreCLR's bounded reads do. Best-effort like the request below:
        // an SDB build that rejects it must not fail the attach.
        try { _vm.SetReplyTimeout(_replyTimeoutMs); } catch { }   // 10 s in production; the ctor seam shortens it for tests
        // Enable TypeLoad events so the pump can fire TypeLoaded and let pending breakpoints bind as their
        // declaring types load. Best-effort: a runtime that rejects the request must not fail the attach.
        try { _vm.CreateTypeLoadRequest().Enable(); } catch { }
        _stop = false;
        _intentionallySuspended = false;   // robustness if this instance is ever reused for a fresh attach
        _pump = new Thread(Pump) { IsBackground = true, Name = "sdb-event-pump" };
        _pump.Start();
    }

    // The agent suspends the VM as it queues each event set (suspend=y at startup, and per-event under
    // the default policy). For events we don't surface as Paused, resume so the target keeps running —
    // so a bare attach settles on Running.
    private void Pump()
    {
        var vm = _vm;
        if (vm is null) return;
        try
        {
            while (!_stop)
            {
                EventSet set = vm.GetNextEventSet();
                bool pause = false;
                foreach (var e in set.Events)
                {
                    switch (e)
                    {
                        case VMDeathEvent: SetState(DebugState.Exited, null); _stop = true; break;
                        case VMDisconnectEvent: SetState(DebugState.Disconnected, null); _stop = true; break;
                        case StepEvent se: try { _stepRequest?.Disable(); } catch { } _stepRequest = null; _intentionallySuspended = true; SetState(DebugState.Paused, SafeThreadId(se)); pause = true; break;
                        case Mono.Debugger.Soft.BreakpointEvent be: _intentionallySuspended = true; SetState(DebugState.Paused, SafeThreadId(be)); pause = true; break;
                        case TypeLoadEvent: TypeLoaded?.Invoke(); break;   // let pending BPs bind BEFORE the post-loop resume
                        // VMStart / ThreadStart / ThreadDeath / others: nothing to surface this slice.
                    }
                }
                if (_stop) break;
                // Auto-resume only when nothing in this set paused us AND no intentional stop is in effect
                // (a breakpoint/step above, or a manual Suspend) — otherwise leave the target suspended.
                if (!pause && !_intentionallySuspended) { SetState(DebugState.Running, null); try { vm.Resume(); } catch { } }
            }
        }
        catch (VMDisconnectedException) { SetState(DebugState.Disconnected, null); }
        catch { /* pump exits on teardown */ }
    }

    // The managed thread id of the thread an event fired on — a WIRE read, and never fatal to the pump.
    //
    // BOTH halves of `e.Thread.ThreadId` are SDB commands, not fields of the event packet: `Event.Thread` calls
    // Object_GetInfo when that ThreadMirror isn't cached yet, and `ThreadMirror.ThreadId` calls Thread_GetId.
    // (Hence the parameter is the EVENT, not a ThreadMirror: `SafeThreadId(e.Thread)` would evaluate `e.Thread` at
    // the CALL SITE, leaving its wire read outside this try.) Attach now bounds every reply (SetReplyTimeout), so
    // against a target that is ALIVE but SILENT these throw TimeoutException on the pump thread instead of blocking
    // on it forever. Letting that reach the pump's outer catch would kill the pump SILENTLY — no state transition at
    // all — leaving the session permanently deaf: even after the target un-wedges (SIGCONT) it could never report
    // Paused/Running/Exited again, and the UI would sit on a stale state with no error. So swallow it here and
    // return null: the EVENT is still true (the agent has already suspended the target for this breakpoint/step), we
    // just don't know WHICH thread — so the pump still publishes Paused, still withholds the auto-resume, and keeps
    // pumping. The session then recovers fully the moment the target answers again.
    //
    // NOT substitutable by the event's raw thread_id: that is the SDB OBJECT id, whereas ThreadId is the MANAGED
    // thread id that Threads()/CallStack()/Step() all key off — swapping them would silently corrupt every thread id
    // the app sees. Null degrades honestly instead (DebugStateEvent.ThreadId is long?, and the app renders a paused
    // state with an empty call stack) — the same "wire failed → surface nothing" shape Threads()/CallStack()/Locals()
    // already use.
    //
    // VMDisconnectedException is deliberately re-thrown: it means the target is genuinely DEAD, and the pump's outer
    // handler must keep its existing meaning (SetState(Disconnected) → stop the pump).
    //
    // PINNED BY A TEST — MonoTimeoutTests.A_wedged_connection_does_not_kill_the_event_pump wedges a real SDB connection
    // in one direction and asserts the pump survives the resulting TimeoutException. Both ways of losing this guard go
    // red there, including the tempting `SafeThreadId(e.Thread)` "simplification" the parameter note above forbids.
    private static long? SafeThreadId(Mono.Debugger.Soft.Event e)
    {
        try { return e.Thread?.ThreadId; }
        catch (VMDisconnectedException) { throw; }
        catch { return null; }   // TimeoutException (wedged target) or any other wire failure → id unknown, pump lives
    }

    public void Suspend()
    {
        var vm = _vm;
        if (vm is null) return;
        _intentionallySuspended = true;   // set before vm.Suspend() so a racing pump event can't auto-resume
        vm.Suspend();
        long tid = 0;   // a manual suspend has no "causing" thread — surface a REAL thread id (the first),
        try { var ts = vm.GetThreads(); if (ts.Count > 0) tid = ts[0].ThreadId; } catch { }
        SetState(DebugState.Paused, tid);   // ...because DebugStore immediately calls CallStack(tid).
    }

    public void Resume()
    {
        var vm = _vm;
        if (vm is null) return;
        _intentionallySuspended = false;
        // Fully continue: drain the SDB global suspend count to 0 (the manual/breakpoint suspend plus any
        // incidental event-suspend the pump withheld while intentionally paused). vm.Resume() throws once
        // the count is already 0, so the loop terminates; the cap guards against a never-throwing Resume.
        for (int k = 0; k < 64; k++) { try { vm.Resume(); } catch { break; } }
        SetState(DebugState.Running, null);
    }

    // Single-step `threadId`. Create+enable a one-shot StepEventRequest for the depth, then resume ONCE so
    // the target runs to the next line; the pump disables the request on the resulting StepEvent and re-Pauses.
    public void Step(long threadId, StepKind kind)
    {
        var vm = _vm;
        if (vm is null) return;
        ThreadMirror? thread = null;
        try { foreach (var t in vm.GetThreads()) if (t.ThreadId == threadId) { thread = t; break; } } catch { }
        if (thread is null) return;
        try { _stepRequest?.Disable(); } catch { }
        _stepRequest = null;
        try
        {
            var req = vm.CreateStepRequest(thread);
            req.Depth = kind switch { StepKind.Into => StepDepth.Into, StepKind.Out => StepDepth.Out, _ => StepDepth.Over };
            req.Size = StepSize.Line;
            req.Enable();
            _stepRequest = req;
        }
        catch { _stepRequest = null; return; }   // couldn't arm the step → stay paused, no resume
        // Resume EXACTLY ONCE — NOT via Resume()'s drain loop. From a breakpoint/suspend the SDB suspend
        // count is 1; one vm.Resume() balances it and lets the thread run to the step target. The StepEvent
        // re-suspends the VM the instant the step lands, and a drain would keep calling vm.Resume() right
        // past that re-suspend (the pump's StepEvent handler runs concurrently and can't halt the caller's
        // loop) — leaving the target running free, never paused on the new line. Publish Running before the
        // resume so the pump's Paused (fired when the StepEvent lands) is the last word, not clobbered by a
        // late Running here.
        // CARRY-FORWARD (deferred — the spec's Non-goal "no suspend-count refactor"): this assumes the SDB
        // suspend count is exactly 1 at the pause. If an incidental event (TypeLoad/ThreadStart) suspended
        // into the paused window, the pump withholds its drain while _intentionallySuspended, so the count
        // stays >1 and this single resume under-releases → the step wedges (recoverable via Continue). Not
        // reachable when the target's types are all loaded before it pauses; the real fix is precise
        // withheld-suspend tracking in the suspend-model refactor, out of scope for this slice.
        _intentionallySuspended = false;
        SetState(DebugState.Running, null);
        try { vm.Resume(); } catch { }
    }

    // Ordered roots of a frame: `this` (instance methods, non-null) then the visible variables. Rebuilt
    // deterministically so a handle's R<i> maps to the same root on re-resolution within a pause. Shared
    // with ExpandValue.
    private List<(string name, Value value)> BuildRoots(StackFrame frame)
    {
        var roots = new List<(string, Value)>();
        try { if (!frame.Method.IsStatic) { var t = frame.GetThis(); if (t != null) roots.Add(("this", t)); } } catch { }
        try
        {
            foreach (var v in frame.GetVisibleVariables())
            {
                try { roots.Add((v.Name, frame.GetValue(v))); } catch { /* skip this local; keep the rest */ }
            }
        }
        catch { }
        return roots;
    }

    public IReadOnlyList<LocalInfo> Locals(long threadId, int frameIndex)
    {
        var vm = _vm;
        if (vm is null) return Array.Empty<LocalInfo>();
        try
        {
            ThreadMirror? thread = null;
            foreach (var t in vm.GetThreads()) if (t.ThreadId == threadId) { thread = t; break; }
            if (thread is null) return Array.Empty<LocalInfo>();
            var frames = thread.GetFrames();
            if (frameIndex < 0 || frameIndex >= frames.Length) return Array.Empty<LocalInfo>();
            var roots = BuildRoots(frames[frameIndex]);
            var list = new List<LocalInfo>();
            for (int i = 0; i < roots.Count; i++)
            {
                var (disp, type, kids) = Format(roots[i].value);
                list.Add(new LocalInfo(roots[i].name, disp, type, kids, $"{threadId}/{frameIndex}/R{i}"));
            }
            return list;
        }
        catch { return Array.Empty<LocalInfo>(); }
    }

    // TypeMirror of an object/struct value (null for anything else).
    private static TypeMirror? TypeOf(Value v) => v switch { ObjectMirror o => o.Type, StructMirror s => s.Type, _ => null };

    // Read instance field `f` from an object (GetValue) or struct (by-name indexer). INVOKE-FREE.
    private static Value? ReadField(Value v, FieldInfoMirror f)
        => v switch { ObjectMirror o => o.GetValue(f), StructMirror s => s[f.Name], _ => null };

    public IReadOnlyList<LocalInfo> ExpandValue(string handle)
    {
        var vm = _vm;
        if (vm is null || string.IsNullOrEmpty(handle)) return Array.Empty<LocalInfo>();
        try
        {
            var parts = handle.Split('/');
            if (parts.Length < 3) return Array.Empty<LocalInfo>();
            long threadId = long.Parse(parts[0]);
            int frameIndex = int.Parse(parts[1]);

            ThreadMirror? thread = null;
            foreach (var t in vm.GetThreads()) if (t.ThreadId == threadId) { thread = t; break; }
            if (thread is null) return Array.Empty<LocalInfo>();
            var frames = thread.GetFrames();
            if (frameIndex < 0 || frameIndex >= frames.Length) return Array.Empty<LocalInfo>();
            var roots = BuildRoots(frames[frameIndex]);

            // Walk the steps to the target value.
            Value? cur = null;
            for (int p = 2; p < parts.Length; p++)
            {
                var step = parts[p];
                if (step.Length < 2) return Array.Empty<LocalInfo>();
                if (!int.TryParse(step.Substring(1), out int idx)) return Array.Empty<LocalInfo>();
                switch (step[0])
                {
                    case 'R':
                        if (idx < 0 || idx >= roots.Count) return Array.Empty<LocalInfo>();
                        cur = roots[idx].value; break;
                    case 'F':
                        var ft = TypeOf(cur!); if (ft is null) return Array.Empty<LocalInfo>();
                        var fields = InstanceFields(ft); if (idx < 0 || idx >= fields.Length) return Array.Empty<LocalInfo>();
                        cur = ReadField(cur!, fields[idx]); break;
                    case 'I':
                        if (cur is not ArrayMirror wa || idx < 0 || idx >= wa.Length) return Array.Empty<LocalInfo>();
                        cur = wa.GetValues(idx, 1)[0]; break;
                    default: return Array.Empty<LocalInfo>();
                }
            }

            // Enumerate one level of children of `cur`.
            var list = new List<LocalInfo>();
            if (cur is ArrayMirror a)
            {
                int n = Math.Min(a.Length, 100);
                var vals = a.GetValues(0, n);
                for (int i = 0; i < n; i++)
                {
                    var (disp, type, kids) = Format(vals[i]);
                    list.Add(new LocalInfo($"[{i}]", disp, type, kids, $"{handle}/I{i}"));
                }
                if (a.Length > 100) list.Add(new LocalInfo("…", $"({a.Length - 100} more)", "", false, ""));
            }
            else if (cur is StringMirror || cur is EnumMirror || cur is PrimitiveValue)
            {
                // leaves — no children
            }
            else if (TypeOf(cur!) is TypeMirror t2)
            {
                var fields = InstanceFields(t2);
                for (int i = 0; i < fields.Length; i++)
                {
                    (string disp, string type, bool kids) c;
                    try { c = Format(ReadField(cur!, fields[i])!); } catch { c = ("<unavailable>", "", false); }
                    list.Add(new LocalInfo(fields[i].Name, c.disp, c.type, c.kids, $"{handle}/F{i}"));
                }
            }
            return list;
        }
        catch { return Array.Empty<LocalInfo>(); }
    }

    // C#-style display name of a runtime type (falls back to full name / "?").
    private static string TypeName(TypeMirror t)
    {
        try { return t?.CSharpName ?? t?.FullName ?? "?"; } catch { return "?"; }
    }

    // Quote + bound a string value for display.
    private static string Quote(string s)
    {
        s ??= "";
        if (s.Length > 200) s = s.Substring(0, 200) + "…";
        return "\"" + s + "\"";
    }

    // Instance (non-static) fields of a type, in metadata order — the tree shows these; statics are skipped.
    private static FieldInfoMirror[] InstanceFields(TypeMirror t)
    {
        var list = new List<FieldInfoMirror>();
        try { foreach (var f in t.GetFields()) if (!f.IsStatic) list.Add(f); } catch { }
        return list.ToArray();
    }

    // Format a value structurally — INVOKE-FREE (dedicated wire reads only, never BeginInvokeMethod).
    // Subtype-first: String/Array before Object, Enum before Struct.
    private (string display, string type, bool hasChildren) Format(Value v)
    {
        try
        {
            switch (v)
            {
                case null:
                    return ("null", "", false);
                case PrimitiveValue pv:
                    if (pv.Value is null) return ("null", "", false);
                    string lit = pv.Value switch
                    {
                        bool b => b ? "true" : "false",
                        char c => "'" + c + "'",
                        _ => (pv.Value is IFormattable __f ? __f.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : pv.Value.ToString()) ?? "null",
                    };
                    return (lit, pv.Value.GetType().Name, false);
                case StringMirror sm:
                    return (Quote(sm.Value), "string", false);
                case ArrayMirror am:
                    return ($"{TypeName(am.Type)}[{am.Length}]", TypeName(am.Type), am.Length > 0);
                case EnumMirror em:
                    return (em.StringValue, TypeName(em.Type), false);
                case ObjectMirror om:
                    return ("{" + TypeName(om.Type) + "}", TypeName(om.Type), InstanceFields(om.Type).Length > 0);
                case StructMirror st:
                    return ("{" + TypeName(st.Type) + "}", TypeName(st.Type), InstanceFields(st.Type).Length > 0);
                default:
                    return ("<unknown>", "", false);
            }
        }
        catch { return ("<unavailable>", "", false); }
    }

    public IReadOnlyList<ThreadInfo> Threads()
    {
        var vm = _vm;
        if (vm is null) return Array.Empty<ThreadInfo>();
        try
        {
            var list = new List<ThreadInfo>();
            foreach (var t in vm.GetThreads()) list.Add(new ThreadInfo(t.ThreadId, SafeName(t)));
            return list;
        }
        catch { return Array.Empty<ThreadInfo>(); }
    }

    public IReadOnlyList<RawFrame> CallStack(long threadId)
    {
        var vm = _vm;
        if (vm is null) return Array.Empty<RawFrame>();
        try
        {
            ThreadMirror? thread = null;
            foreach (var t in vm.GetThreads()) if (t.ThreadId == threadId) { thread = t; break; }
            if (thread is null) return Array.Empty<RawFrame>();
            var raw = new List<RawFrame>();
            var frames = thread.GetFrames();
            for (int i = 0; i < frames.Length; i++)
            {
                var f = frames[i];
                var m = f.Method;
                string method = m?.Name ?? "?";
                string asm = ""; uint token = 0; int off;
                try { asm = m?.DeclaringType?.Assembly?.GetName()?.Name ?? ""; } catch { }
                try { token = (uint)(m?.MetadataToken ?? 0); } catch { }
                try { off = f.ILOffset; } catch { off = -1; }
                raw.Add(new RawFrame(i, method, asm, token, off));
            }
            return raw;
        }
        catch { return Array.Empty<RawFrame>(); }
    }

    // Raised (on the pump thread) when a TypeLoadEvent arrives, so a subscriber can (re)bind pending
    // breakpoints while the target is still suspended, before the pump's post-loop resume.
    public event Action? TypeLoaded;

    // Never fired: Mono binds synchronously (SetBreakpoint returns the bound handle).
    public event Action<object, bool, int>? BreakpointChanged;

    // Bind a breakpoint at (declaring-type full name, method metadata token, IL offset) over SDB. Returns
    // the BreakpointEventRequest as an opaque handle, or null if the type isn't loaded yet (or the
    // method/offset can't be bound) — the caller keeps it pending and retries on the next TypeLoaded.
    public object? SetBreakpoint(string typeFullName, uint methodToken, int ilOffset, string methodName)
    {
        var vm = _vm;
        if (vm is null) return null;
        // vm.GetTypes wants the name in Assembly.GetType() form (nested types use '+'), which is exactly
        // what dnlib's ReflectionFullName already produces — so pass typeFullName directly (no conversion).
        // Nested/generic type names are only verified for flat types in M2b-1 (constructed generics TBD).
        try
        {
            foreach (var type in vm.GetTypes(typeFullName, false))   // empty when the type isn't loaded yet
                foreach (var m in type.GetMethods())
                    if ((uint)m.MetadataToken == methodToken)   // token disambiguates overloads
                    {
                        var req = vm.CreateBreakpointRequest(m, ilOffset);
                        req.Enable();
                        return req;
                    }
        }
        catch { /* not loaded / bad offset → treat as pending, binds on a later TypeLoad */ }
        return null;
    }

    public void ClearBreakpoint(object handle)
    {
        try { (handle as EventRequest)?.Disable(); } catch { }
    }

    public void Detach()
    {
        _stop = true;
        try { _vm?.Detach(); } catch { }
        Cleanup();
    }

    public void Dispose()
    {
        _stop = true;
        try { _vm?.Detach(); } catch { }
        Cleanup();
    }

    private void Cleanup()
    {
        try { _pump?.Interrupt(); } catch { }
        _stepRequest = null;
        _vm = null;
        SetState(DebugState.Disconnected, null);
    }

    private static string SafeName(ThreadMirror t) { try { return t.Name ?? ""; } catch { return ""; } }
}
