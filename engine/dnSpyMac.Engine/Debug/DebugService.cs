using System.Diagnostics;
using dnlib.DotNet;
using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Owns the current IDebugSession, exposes debug operations, enriches frames with tree nodeIds, and
/// pushes state changes to the app via the injected Notify delegate (jsonRpc.NotifyAsync).
public sealed class DebugService
{
    private readonly Workspace _ws;
    private readonly Func<IDebugSession> _factory;
    private readonly DecompileService? _decompile;
    private readonly BreakpointService? _breakpoints;
    private IDebugSession? _session;
    private Process? _launched;   // the process WE launched (killed on teardown); null when merely attached
    private int _generation;   // bumped on teardown to fence out late events from a disposed/superseded session

    public Func<string, object?, Task>? Notify { get; set; }

    public DebugService(Workspace ws, Func<IDebugSession>? factory = null, DecompileService? decompile = null)
    {
        _ws = ws;
        _factory = factory ?? DefaultFactory;
        _decompile = decompile;
        _breakpoints = decompile is null ? null : new BreakpointService(decompile);
        if (_breakpoints is not null)
            _breakpoints.OnChanged = bp => Notify?.Invoke("debug/breakpoint", new BreakpointEvent(bp.Id, bp.ResolvedLine, bp.Bound));
    }

    private static IDebugSession DefaultFactory()
        => Environment.GetEnvironmentVariable("DNSPY_FAKE_DEBUG") == "1"
            ? new FakeDebugSession()
            : new MonoDebugSession();

    public AttachResult Attach(string host, int port)
    {
        Teardown();
        var gen = ++_generation;
        try
        {
            var session = host == "fake" ? new FakeDebugSession() : _factory();   // "fake" host = deterministic loopback
            session.StateChanged += (state, tid) => { if (gen == _generation) OnStateChanged(state, tid); };
            _session = session;
            session.Attach(host, port);
            _breakpoints?.OnAttach(session);   // bind pending breakpoints (now + on the session's TypeLoaded)
            return new AttachResult(true, null);
        }
        catch (Exception e) { Teardown(); return new AttachResult(false, e.Message); }
    }

    // Launch `path` under the Mono soft-debugger and attach. Spawns mono with the SDB agent listening,
    // drains its output, and reuses the Attach retry loop. The launched process is tracked in _launched
    // and killed on teardown. Run-to-breakpoint: the pump auto-resumes past VMStart, so a breakpoint set
    // before Launch binds on TypeLoad and hits as the target runs.
    public AttachResult Launch(string path, string targetKind = "mono")
    {
        if (string.Equals(targetKind, "coreclr", StringComparison.OrdinalIgnoreCase))
            return LaunchCoreClr(path);

        var mono = MonoLocator.Find();
        if (mono is null) return new AttachResult(false, "mono runtime not found on PATH");
        if (!File.Exists(path)) return new AttachResult(false, $"assembly not found: {path}");
        int port = MonoLocator.FreePort();
        Process proc;
        try
        {
            var psi = new ProcessStartInfo(mono,
                $"--debugger-agent=transport=dt_socket,server=y,suspend=y,address=127.0.0.1:{port} \"{path}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            proc = Process.Start(psi)!;
            proc.OutputDataReceived += (_, __) => { };   // drain so the child never blocks on a full pipe
            proc.ErrorDataReceived += (_, __) => { };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (Exception e) { return new AttachResult(false, $"launch failed: {e.Message}"); }

        AttachResult attach = new(false, "not attempted");
        for (int k = 0; k < 60 && !proc.HasExited; k++)
        {
            attach = Attach("127.0.0.1", port);   // Attach's leading Teardown kills any PRIOR _launched, not this child
            if (attach.Ok) break;
            Thread.Sleep(100);
        }
        if (!attach.Ok)
        {
            try { proc.Kill(true); } catch { }
            return new AttachResult(false, $"launch: agent did not connect ({attach.Error})");
        }
        _launched = proc;   // set ONLY after a successful attach
        return attach;
    }

    // Launch `path` under netcoredbg over DAP (the CoreCLR backend). Mirrors Attach's generation fence. The
    // CoreClrDebugSession owns the netcoredbg subprocess (via DapClient), so — unlike the Mono path — we do
    // NOT track it in _launched; Teardown's _session.Dispose() tears it down.
    private AttachResult LaunchCoreClr(string path)
    {
        if (!File.Exists(path)) return new AttachResult(false, $"assembly not found: {path}");
        var netcoredbg = CoreClrLocator.Find();
        if (netcoredbg is null) return new AttachResult(false, "netcoredbg not found; run scripts/get-netcoredbg.sh");
        Teardown();
        var gen = ++_generation;
        try
        {
            var session = new CoreClrDebugSession(netcoredbg);
            session.StateChanged += (state, tid) => { if (gen == _generation) OnStateChanged(state, tid); };
            _session = session;
            session.Launch(path);
            _breakpoints?.OnAttach(session);
            return new AttachResult(true, null);
        }
        catch (Exception e) { Teardown(); return new AttachResult(false, e.Message); }
    }

    public void Detach() { try { _session?.Detach(); } catch { } Teardown(); }
    public void Pause() { try { _session?.Suspend(); } catch { } }
    public void Resume() { try { _session?.Resume(); } catch { } }
    public void Step(long threadId, StepKind kind) { try { _session?.Step(threadId, kind); } catch { } }

    public Breakpoint SetBreakpoint(string nodeId, int line) => _breakpoints?.Set(nodeId, line) ?? new Breakpoint(0, -1, false);
    public bool ClearBreakpoint(int id) => _breakpoints?.Clear(id) ?? false;

    public ThreadsResult Threads() => new((_session?.Threads() ?? Array.Empty<ThreadInfo>()).ToArray());

    public CallStackResult CallStack(long threadId)
    {
        var frames = _session?.CallStack(threadId) ?? Array.Empty<RawFrame>();
        return new CallStackResult(frames.Select(Enrich).ToArray());
    }

    public LocalsResult Locals(long threadId, int frameIndex)
        => new((_session?.Locals(threadId, frameIndex) ?? Array.Empty<LocalInfo>()).ToArray());
    public LocalsResult ExpandValue(string handle)
        => new((_session?.ExpandValue(handle) ?? Array.Empty<LocalInfo>()).ToArray());

    // Fence out any late events (bump generation), dispose, and clear the current session.
    private void Teardown()
    {
        try { _launched?.Kill(true); } catch { }
        _launched = null;
        _breakpoints?.OnDetach();
        _generation++;
        try { _session?.Dispose(); } catch { }
        _session = null;
    }

    private FrameInfo Enrich(RawFrame f)
    {
        string? nodeId = null;
        int moduleIndex = -1;
        if (f.Token != 0)
            for (var i = 0; i < _ws.Modules.Count; i++)
            {
                string name = _ws.Modules[i].Assembly?.Name ?? _ws.Modules[i].Name;
                if (!string.Equals(name, f.Assembly, StringComparison.Ordinal)) continue;
                moduleIndex = i;   // matched module (used for both nodeId and source-line lookup)
                // validate the token resolves to a member in THIS module — guards wrong-module / duplicate simple names
                try { if (_ws.Modules[i].ResolveToken(f.Token) is IMemberDef) nodeId = NodeId.Member(i, f.Token); } catch { }
                break;
            }
        else
            // CoreCLR frame: no metadata token → resolve the method DISPLAY name to a node (M3b-1 seam).
            // Returns null for bare names (e.g. the FakeDebugSession's "Move"/"Tick"), keeping their nodeId null.
            nodeId = FrameNameResolver.Resolve(_ws, f.Assembly, f.Method);
        var off = f.ILOffset < 0 ? "native" : $"+IL_{f.ILOffset:X4}";
        int line = _decompile?.LocationToLine(moduleIndex, f.Token, f.ILOffset) ?? -1;
        return new FrameInfo(f.Index, f.Method, $"{f.Assembly}!{f.Method} {off}", nodeId, line);
    }

    private void OnStateChanged(DebugState state, long? threadId)
        => Notify?.Invoke("debug/state", new DebugStateEvent(state.ToString().ToLowerInvariant(), threadId));
}
