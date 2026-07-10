using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

public enum DebugState { Disconnected, Connecting, Running, Paused, Exited }

/// A raw stack frame from the target (assembly name + metadata token + IL offset), pre-enrichment.
public record RawFrame(int Index, string Method, string Assembly, uint Token, int ILOffset);

/// A debug session against one target VM. Implementations: MonoDebugSession (real), FakeDebugSession (tests).
public interface IDebugSession : IDisposable
{
    DebugState State { get; }
    event Action<DebugState, long?>? StateChanged;   // (state, threadId when Paused)
    void Attach(string host, int port);
    void Detach();
    void Suspend();
    void Resume();
    IReadOnlyList<ThreadInfo> Threads();
    IReadOnlyList<RawFrame> CallStack(long threadId);
}
