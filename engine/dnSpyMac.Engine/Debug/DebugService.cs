using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Owns the current IDebugSession, exposes debug operations, enriches frames with tree nodeIds, and
/// pushes state changes to the app via the injected Notify delegate (jsonRpc.NotifyAsync).
public sealed class DebugService
{
    private readonly Workspace _ws;
    private readonly Func<IDebugSession> _factory;
    private IDebugSession? _session;

    public Func<string, object?, Task>? Notify { get; set; }

    public DebugService(Workspace ws, Func<IDebugSession>? factory = null)
    {
        _ws = ws;
        _factory = factory ?? DefaultFactory;
    }

    private static IDebugSession DefaultFactory()
        => Environment.GetEnvironmentVariable("DNSPY_FAKE_DEBUG") == "1"
            ? new FakeDebugSession()
            : new MonoDebugSession();

    public AttachResult Attach(string host, int port)
    {
        try
        {
            _session?.Dispose();
            _session = host == "fake" ? new FakeDebugSession() : _factory();   // "fake" host = deterministic loopback for tests
            _session.StateChanged += OnStateChanged;
            _session.Attach(host, port);
            return new AttachResult(true, null);
        }
        catch (Exception e) { return new AttachResult(false, e.Message); }
    }

    public void Detach() { try { _session?.Detach(); } catch { } _session?.Dispose(); _session = null; }
    public void Pause() { try { _session?.Suspend(); } catch { } }
    public void Resume() { try { _session?.Resume(); } catch { } }

    public ThreadsResult Threads() => new((_session?.Threads() ?? Array.Empty<ThreadInfo>()).ToArray());

    public CallStackResult CallStack(long threadId)
    {
        var frames = _session?.CallStack(threadId) ?? Array.Empty<RawFrame>();
        return new CallStackResult(frames.Select(Enrich).ToArray());
    }

    private FrameInfo Enrich(RawFrame f)
    {
        string? nodeId = null;
        if (f.Token != 0)
            for (var i = 0; i < _ws.Modules.Count; i++)
            {
                string name = _ws.Modules[i].Assembly?.Name ?? _ws.Modules[i].Name;
                if (string.Equals(name, f.Assembly, StringComparison.Ordinal)) { nodeId = NodeId.Member(i, f.Token); break; }
            }
        return new FrameInfo(f.Index, f.Method, $"{f.Assembly}!{f.Method} +IL_{f.ILOffset:X4}", nodeId);
    }

    private void OnStateChanged(DebugState state, long? threadId)
        => Notify?.Invoke("debug/state", new DebugStateEvent(state.ToString().ToLowerInvariant(), threadId));
}
