using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Real SDB attach via Mono.Debugger.Soft. STUB — the real wrapper lands in the "real MonoDebugSession"
/// task; until then attaching reports a clear error and the fake session (host "fake" / DNSPY_FAKE_DEBUG=1)
/// is used for tests. Mono.Debugger.Soft is not sourceable on net10.0 yet — see docs/debug-mono-debugger-soft.md.
public sealed class MonoDebugSession : IDebugSession
{
    public DebugState State { get; private set; } = DebugState.Disconnected;
#pragma warning disable CS0067   // raised by the real impl (pending Mono.Debugger.Soft — see docs/debug-mono-debugger-soft.md)
    public event Action<DebugState, long?>? StateChanged;
#pragma warning restore CS0067

    public void Attach(string host, int port)
        => throw new NotSupportedException("Mono SDB attach not yet implemented (pending Mono.Debugger.Soft wrapper)");
    public void Detach() { }
    public void Suspend() { }
    public void Resume() { }
    public IReadOnlyList<ThreadInfo> Threads() => Array.Empty<ThreadInfo>();
    public IReadOnlyList<RawFrame> CallStack(long threadId) => Array.Empty<RawFrame>();
    public void Dispose() { }
}
