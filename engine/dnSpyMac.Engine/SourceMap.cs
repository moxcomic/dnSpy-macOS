namespace DnSpyMac.Engine;

/// A per-type IL-offset ↔ source-line map, built from decompiler sequence points. Non-hidden points
/// only. Keyed internally by method metadata token; a type's methods all live in one SourceMap.
public sealed class SourceMap
{
    private readonly Dictionary<uint, List<(int line, int offset, int endOffset)>> _byMethod = new();

    public void Add(uint methodToken, int line, int offset, int endOffset)
    {
        if (!_byMethod.TryGetValue(methodToken, out var list)) { list = new(); _byMethod[methodToken] = list; }
        list.Add((line, offset, endOffset));
    }

    public void Sort() { foreach (var l in _byMethod.Values) l.Sort((a, b) => a.line.CompareTo(b.line)); }

    /// The executable point at/after `line`: the non-hidden point with the smallest StartLine >= line,
    /// across all of the type's methods. Null if none (blank/brace line past the last statement).
    public (uint methodToken, int ilOffset)? LineToLocation(int line)
    {
        (uint tok, int off, int startLine)? best = null;
        foreach (var (tok, pts) in _byMethod)
            foreach (var (l, off, _) in pts)
                if (l >= line && (best is null || l < best.Value.startLine))
                    best = (tok, off, l);
        return best is null ? null : (best.Value.tok, best.Value.off);
    }

    /// The source line for an IL offset in a method: the point whose [offset, endOffset) contains it.
    public int LocationToLine(uint methodToken, int ilOffset)
    {
        if (!_byMethod.TryGetValue(methodToken, out var pts)) return -1;
        foreach (var (l, off, end) in pts) if (off <= ilOffset && ilOffset < end) return l;
        return -1;
    }
}
