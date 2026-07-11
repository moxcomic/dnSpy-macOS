using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Deterministic debug session (no socket). Selected by the "fake" attach host or DNSPY_FAKE_DEBUG=1 for
/// end-to-end tests, and used directly in-process with `Frames` seeded to a real fixture token for the
/// enrichment test.
public sealed class FakeDebugSession : IDebugSession
{
    public DebugState State { get; private set; } = DebugState.Disconnected;
    public event Action<DebugState, long?>? StateChanged;

    // Default canned stack; settable so a test can seed SampleLib + Move's real token.
    public IReadOnlyList<RawFrame> Frames { get; set; } = new[]
    {
        new RawFrame(0, "Move", "SampleLib", 0, 0),
        new RawFrame(1, "Tick", "SampleLib", 0, 5),
    };

    private void Set(DebugState s, long? t = null) { State = s; StateChanged?.Invoke(s, t); }

    public void Attach(string host, int port) => Set(DebugState.Running);
    public void Detach() => Set(DebugState.Disconnected);
    public void Suspend() => Set(DebugState.Paused, 1);
    public void Resume() => Set(DebugState.Running);

    // Model a completed step: the top frame advances one "line" (ILOffset+1) and we re-pause on the
    // stepped thread — so DebugService.Enrich maps the new offset to a new line and the app re-highlights.
    public void Step(long threadId, StepKind kind)
    {
        var top = Frames.Count > 0 ? Frames[0] : new RawFrame(0, "?", "", 0, 0);
        Frames = new[] { new RawFrame(0, top.Method, top.Assembly, top.Token, top.ILOffset + 1) };
        Set(DebugState.Paused, threadId);
    }

    public IReadOnlyList<ThreadInfo> Threads() => new[] { new ThreadInfo(1, "main") };
    public IReadOnlyList<RawFrame> CallStack(long threadId) => Frames;

    public event Action? TypeLoaded;
    private bool _typesLoaded;
    private readonly List<(string type, uint token, int offset)> _bps = new();

    public event Action<object, bool, int>? BreakpointChanged;
    public object? LastHandle { get; private set; }

    public object? SetBreakpoint(string typeFullName, uint methodToken, int ilOffset, string methodName)
    {
        if (!_typesLoaded) return null;                 // simulate "declaring type not loaded yet"
        _bps.Add((typeFullName, methodToken, ilOffset));
        var h = new object();
        LastHandle = h;
        return h;                                       // opaque handle (reference identity)
    }
    public void ClearBreakpoint(object handle) { }

    // Test hooks:
    public int BoundBreakpointCount => _bps.Count;   // SetBreakpoint calls that returned a handle (actually bound)
    public void SimulateTypeLoad() { _typesLoaded = true; TypeLoaded?.Invoke(); }
    public void SimulateHit(RawFrame top) { Frames = new[] { top }; Set(DebugState.Paused, 1); }

    // Test hook: drive the async bound-state path that only CoreCLR fires in production.
    public void SimulateBreakpointChanged(object handle, bool verified, int ilOffset)
        => BreakpointChanged?.Invoke(handle, verified, ilOffset);

    public IReadOnlyList<LocalInfo> Locals(long threadId, int frameIndex)
        => (threadId == 1 && frameIndex == 0)
            ? new[]
            {
                new LocalInfo("x", "5", "int", false, "1/0/R0"),
                new LocalInfo("s", "\"hi\"", "string", false, "1/0/R1"),
                new LocalInfo("o", "{Sample.Thing}", "Sample.Thing", true, "1/0/R2"),
            }
            : Array.Empty<LocalInfo>();

    public IReadOnlyList<LocalInfo> ExpandValue(string handle)
        => handle == "1/0/R2"
            ? new[] { new LocalInfo("bar", "7", "int", false, "1/0/R2/F0") }
            : Array.Empty<LocalInfo>();

    public void Dispose() { }
}
