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
        public string MethodName = "";
        public int ModuleIndex;
        public int ResolvedLine;
        public uint MethodToken;
        public int ILOffset;
        public bool Bound;
        public object? Handle;
    }

    private readonly DecompileService _decompile;
    private readonly Dictionary<int, Bp> _bps = new();
    private readonly object _gate = new();
    private int _nextId = 1;
    private IDebugSession? _session;

    /// Fired when the session reports a breakpoint's binding changed (CoreCLR async bind). DebugService
    /// wires this to the debug/breakpoint push.
    public Action<Breakpoint>? OnChanged;

    public BreakpointService(DecompileService decompile) => _decompile = decompile;

    public void OnAttach(IDebugSession session)
    {
        lock (_gate)
        {
            if (_session is not null) { _session.TypeLoaded -= BindPending; _session.BreakpointChanged -= OnBpChanged; }
            _session = session;
            session.TypeLoaded += BindPending;
            session.BreakpointChanged += OnBpChanged;
            BindPendingLocked();
        }
    }

    public void OnDetach()
    {
        lock (_gate)
        {
            if (_session is not null) { _session.TypeLoaded -= BindPending; _session.BreakpointChanged -= OnBpChanged; }
            _session = null;
            foreach (var bp in _bps.Values) { bp.Bound = false; bp.Handle = null; }
        }
    }

    public Breakpoint Set(string nodeId, int line)
    {
        var loc = _decompile.LineToLocation(nodeId, line);
        if (loc is null)
        {
            lock (_gate) { var u = new Bp { Id = _nextId++, ResolvedLine = -1 }; _bps[u.Id] = u; return Snapshot(u); }
        }
        var (_, moduleIndex, _) = NodeId.Parse(nodeId);
        int resolvedLine = _decompile.LocationToLine(moduleIndex, loc.Value.methodToken, loc.Value.ilOffset);
        lock (_gate)
        {
            var bp = new Bp
            {
                Id = _nextId++,
                TypeFullName = loc.Value.typeFullName,
                MethodName = loc.Value.methodName,
                ModuleIndex = moduleIndex,
                MethodToken = loc.Value.methodToken,
                ILOffset = loc.Value.ilOffset,
                ResolvedLine = resolvedLine,
            };
            _bps[bp.Id] = bp;
            TryBindLocked(bp);
            return Snapshot(bp);
        }
    }

    public bool Clear(int id)
    {
        lock (_gate)
        {
            if (!_bps.Remove(id, out var bp)) return false;
            if (bp.Bound && bp.Handle is not null && _session is not null)
                try { _session.ClearBreakpoint(bp.Handle); } catch { }
            return true;
        }
    }

    public bool Bound(int id) { lock (_gate) { return _bps.TryGetValue(id, out var bp) && bp.Bound; } }

    private void BindPending() { lock (_gate) { BindPendingLocked(); } }
    private void BindPendingLocked() { foreach (var bp in _bps.Values) TryBindLocked(bp); }

    private void TryBindLocked(Bp bp)
    {
        if (bp.Bound || bp.ResolvedLine < 0 || _session is null) return;
        var handle = _session.SetBreakpoint(bp.TypeFullName, bp.MethodToken, bp.ILOffset, bp.MethodName);
        if (handle is not null) { bp.Handle = handle; bp.Bound = true; }
    }

    // The session reported a binding change (handle, verified, ilOffset). Map the binding into the DECOMPILED
    // coordinate system (netcoredbg's own line is original-source and doesn't apply): a real IL offset maps
    // precisely; -1 means "method entry" → the method's first decompiled line.
    private void OnBpChanged(object handle, bool verified, int ilOffset)
    {
        Breakpoint? snap = null;
        lock (_gate)
        {
            Bp? bp = null;
            foreach (var candidate in _bps.Values)
                if (ReferenceEquals(candidate.Handle, handle)) { bp = candidate; break; }
            if (bp is null) return;
            int mapped = _decompile.LocationToLine(bp.ModuleIndex, bp.MethodToken, ilOffset >= 0 ? ilOffset : 0);
            if (mapped >= 0) bp.ResolvedLine = mapped;   // keep the prior resolved line if the offset doesn't map
            bp.Bound = verified;
            snap = Snapshot(bp);
        }
        OnChanged?.Invoke(snap);
    }

    private static Breakpoint Snapshot(Bp bp) => new(bp.Id, bp.ResolvedLine, bp.Bound);
}
