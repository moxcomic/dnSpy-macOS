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
    public IReadOnlyList<ThreadInfo> Threads() => new[] { new ThreadInfo(1, "main") };
    public IReadOnlyList<RawFrame> CallStack(long threadId) => Frames;
    public void Dispose() { }
}
