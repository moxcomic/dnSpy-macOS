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
    private int _generation;   // bumped on teardown to fence out late events from a disposed/superseded session

    public Func<string, object?, Task>? Notify { get; set; }

    public DebugService(Workspace ws, Func<IDebugSession>? factory = null, DecompileService? decompile = null)
    {
        _ws = ws;
        _factory = factory ?? DefaultFactory;
        _decompile = decompile;
        _breakpoints = decompile is null ? null : new BreakpointService(decompile);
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
        var off = f.ILOffset < 0 ? "native" : $"+IL_{f.ILOffset:X4}";
        int line = _decompile?.LocationToLine(moduleIndex, f.Token, f.ILOffset) ?? -1;
        return new FrameInfo(f.Index, f.Method, $"{f.Assembly}!{f.Method} {off}", nodeId, line);
    }

    private void OnStateChanged(DebugState state, long? threadId)
        => Notify?.Invoke("debug/state", new DebugStateEvent(state.ToString().ToLowerInvariant(), threadId));
}
