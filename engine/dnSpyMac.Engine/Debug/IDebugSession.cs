using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

public enum DebugState { Disconnected, Connecting, Running, Paused, Exited }

/// Single-step granularity: into a call, over it, or out of the current method.
public enum StepKind { Into, Over, Out }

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
    /// Single-step the given thread; the session transitions back to Paused at the new location.
    void Step(long threadId, StepKind kind);
    IReadOnlyList<ThreadInfo> Threads();
    IReadOnlyList<RawFrame> CallStack(long threadId);
    /// Set a breakpoint at (declaring-type full name, method metadata token, IL offset). Returns an
    /// opaque handle, or null if it can't be bound yet (e.g. the type isn't loaded in the target).
    object? SetBreakpoint(string typeFullName, uint methodToken, int ilOffset, string methodName);
    void ClearBreakpoint(object handle);
    /// Raised when a type loads in the target, so pending breakpoints can try to bind.
    event Action? TypeLoaded;
    /// Raised when the target reports a breakpoint's bound state changed: (handle, verified, ilOffset).
    /// ilOffset is the bound IL offset if the backend exposes it, else -1 (bind at method entry).
    /// Only CoreCLR fires this; Mono/Fake binding is synchronous.
    event Action<object, bool, int>? BreakpointChanged;
    /// The given frame's locals (+ `this`), formatted for display, with lazy-expand handles. Empty if not paused.
    IReadOnlyList<LocalInfo> Locals(long threadId, int frameIndex);
    /// Children (fields/elements) of the value the handle points at, re-resolved from the live suspension.
    IReadOnlyList<LocalInfo> ExpandValue(string handle);
}
