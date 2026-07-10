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
    private readonly object _gate = new();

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
        _vm = VirtualMachineManager.Connect(ep);   // throws (SocketException) fast if nothing listens
        _stop = false;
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
                        case StepEvent se: SetState(DebugState.Paused, se.Thread.ThreadId); pause = true; break;
                        case BreakpointEvent be: SetState(DebugState.Paused, be.Thread.ThreadId); pause = true; break;
                        // VMStart / ThreadStart / ThreadDeath / others: nothing to surface this slice.
                    }
                }
                if (_stop) break;
                if (!pause) { SetState(DebugState.Running, null); try { vm.Resume(); } catch { } }
            }
        }
        catch (VMDisconnectedException) { SetState(DebugState.Disconnected, null); }
        catch { /* pump exits on teardown */ }
    }

    public void Suspend()
    {
        var vm = _vm;
        if (vm is null) return;
        vm.Suspend();
        long tid = 0;   // a manual suspend has no "causing" thread — surface a REAL thread id (the first),
        try { var ts = vm.GetThreads(); if (ts.Count > 0) tid = ts[0].ThreadId; } catch { }
        SetState(DebugState.Paused, tid);   // ...because DebugStore immediately calls CallStack(tid).
    }

    public void Resume()
    {
        var vm = _vm;
        if (vm is null) return;
        try { vm.Resume(); } catch { }
        SetState(DebugState.Running, null);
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

#pragma warning disable CS0067   // TypeLoaded is raised for real in Task 3
    public event Action? TypeLoaded;
#pragma warning restore CS0067
    public object? SetBreakpoint(string typeFullName, uint methodToken, int ilOffset) => null;
    public void ClearBreakpoint(object handle) { }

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
        _vm = null;
        SetState(DebugState.Disconnected, null);
    }

    private static string SafeName(ThreadMirror t) { try { return t.Name ?? ""; } catch { return ""; } }
}
