using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Owns the session's breakpoints. Resolves a (nodeId, line) to (typeFullName, method token, IL offset)
/// via the source map, then binds it to the live session (retrying on type-load and attach). Coded
/// against IDebugSession — works with the real Mono session or the fake.
public sealed class BreakpointService
{
    private sealed class Bp
    {
        public int Id;
        public string TypeFullName = "";
        public int ResolvedLine;
        public uint MethodToken;
        public int ILOffset;
        public bool Bound;
        public object? Handle;
    }

    private readonly DecompileService _decompile;
    private readonly Dictionary<int, Bp> _bps = new();
    private int _nextId = 1;
    private IDebugSession? _session;

    public BreakpointService(DecompileService decompile) => _decompile = decompile;

    public void OnAttach(IDebugSession session)
    {
        _session = session;
        session.TypeLoaded += BindPending;
        BindPending();
    }

    public void OnDetach()
    {
        if (_session is not null) _session.TypeLoaded -= BindPending;
        _session = null;
        foreach (var bp in _bps.Values) { bp.Bound = false; bp.Handle = null; }
    }

    public Breakpoint Set(string nodeId, int line)
    {
        var loc = _decompile.LineToLocation(nodeId, line);
        var bp = new Bp { Id = _nextId++ };
        if (loc is null) { bp.ResolvedLine = -1; _bps[bp.Id] = bp; return Snapshot(bp); }
        var (_, moduleIndex, _) = NodeId.Parse(nodeId);
        bp.TypeFullName = loc.Value.typeFullName;
        bp.MethodToken = loc.Value.methodToken;
        bp.ILOffset = loc.Value.ilOffset;
        // ResolvedLine is the *snapped* line: LineToLocation moves forward to the next executable
        // point, so map that point's (token, IL offset) back to the line the UI should highlight.
        bp.ResolvedLine = _decompile.LocationToLine(moduleIndex, loc.Value.methodToken, loc.Value.ilOffset);
        _bps[bp.Id] = bp;
        TryBind(bp);
        return Snapshot(bp);
    }

    public bool Clear(int id)
    {
        if (!_bps.Remove(id, out var bp)) return false;
        if (bp.Bound && bp.Handle is not null && _session is not null)
            try { _session.ClearBreakpoint(bp.Handle); } catch { }
        return true;
    }

    // Runs on the debugger pump thread while the VM is suspended (via IDebugSession.TypeLoaded). It must
    // ONLY bind — never Resume/Suspend or otherwise touch VM control, or it will race the pump.
    private void BindPending() { foreach (var bp in _bps.Values) TryBind(bp); }

    private void TryBind(Bp bp)
    {
        if (bp.Bound || bp.ResolvedLine < 0 || _session is null) return;
        var handle = _session.SetBreakpoint(bp.TypeFullName, bp.MethodToken, bp.ILOffset);
        if (handle is not null) { bp.Handle = handle; bp.Bound = true; }
    }

    private static Breakpoint Snapshot(Bp bp) => new(bp.Id, bp.ResolvedLine, bp.Bound);
}
