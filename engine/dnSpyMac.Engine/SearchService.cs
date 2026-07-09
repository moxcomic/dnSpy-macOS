using dnlib.DotNet;
using dnlib.DotNet.Emit;
using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Fast metadata search over loaded modules: type/member names + string literals (ldstr).
/// No decompilation. Results carry tree nodeIds for navigation.
public sealed class SearchService
{
    private readonly Workspace _ws;
    public SearchService(Workspace ws) => _ws = ws;

    public SearchResponse Search(string? query, string[]? kinds, int limit)
    {
        var q = query ?? "";
        if (q.Length == 0) return new SearchResponse(Array.Empty<SearchResult>());
        var kindSet = kinds is { Length: > 0 } ? new HashSet<string>(kinds, StringComparer.OrdinalIgnoreCase) : null;
        bool Want(string k) => kindSet is null || kindSet.Contains(k);

        var scored = new List<(int rank, string label, SearchResult r)>();
        void Add(int rank, SearchResult r) => scored.Add((rank, r.Label, r));

        for (var i = 0; i < _ws.Modules.Count; i++)
        {
            var m = _ws.Modules[i];
            foreach (var t in m.GetTypes())
            {
                if (t.IsGlobalModuleType || Generated(t.Name)) continue;
                if (Want("type") && Rank(t.Name, q) is var tr && tr >= 0)
                    Add(tr, new SearchResult(NodeId.Type(i, t.MDToken.Raw), "type", t.Name, t.Namespace));
                foreach (var md in t.Methods)
                {
                    if (Generated(md.Name)) continue; // compiler-generated (lambdas, local funcs, state machines)
                    if (Want("method") && !IsAccessor(md) && Rank(md.Name, q) is var mr && mr >= 0)
                        Add(mr, new SearchResult(NodeId.Member(i, md.MDToken.Raw), "method", md.Name + "()", t.FullName));
                    if (Want("string") && md.HasBody)
                    {
                        var seen = new HashSet<string>(StringComparer.Ordinal);   // de-dup repeated literals in one method
                        try
                        {
                            foreach (var ins in md.Body.Instructions)
                                if (ins.OpCode.Code == Code.Ldstr && ins.Operand is string s
                                    && Rank(s, q) is var sr && sr >= 0 && seen.Add(s))
                                    Add(sr, new SearchResult(NodeId.Member(i, md.MDToken.Raw), "string", Truncate(s), md.FullName));
                        }
                        catch { /* skip a malformed body rather than failing the whole query */ }
                    }
                }
                foreach (var fd in t.Fields)
                    if (Want("field") && !Generated(fd.Name) && Rank(fd.Name, q) is var r && r >= 0)
                        Add(r, new SearchResult(NodeId.Member(i, fd.MDToken.Raw), "field", fd.Name, t.FullName));
                foreach (var pd in t.Properties)
                    if (Want("property") && Rank(pd.Name, q) is var r && r >= 0)
                        Add(r, new SearchResult(NodeId.Member(i, pd.MDToken.Raw), "property", pd.Name, t.FullName));
                foreach (var ed in t.Events)
                    if (Want("event") && Rank(ed.Name, q) is var r && r >= 0)
                        Add(r, new SearchResult(NodeId.Member(i, ed.MDToken.Raw), "event", ed.Name, t.FullName));
            }
        }

        var results = scored
            .OrderBy(x => x.rank).ThenBy(x => x.label, StringComparer.OrdinalIgnoreCase)
            .Take(limit <= 0 ? 100 : limit).Select(x => x.r).ToArray();
        return new SearchResponse(results);
    }

    // -1 no match; 0 exact, 1 prefix, 2 substring, 3 subsequence (fuzzy). Case-insensitive.
    private static int Rank(string? name, string q)
    {
        var n = (name ?? "").ToLowerInvariant();
        var l = q.ToLowerInvariant();
        if (n == l) return 0;
        if (n.StartsWith(l, StringComparison.Ordinal)) return 1;
        if (n.Contains(l, StringComparison.Ordinal)) return 2;
        var j = 0;
        foreach (var ch in n) if (j < l.Length && ch == l[j]) j++;
        return j == l.Length ? 3 : -1;
    }

    private static string Truncate(string s) => s.Length <= 60 ? s : s.Substring(0, 57) + "…";

    private static bool Generated(string? name) => name is not null && name.StartsWith("<", StringComparison.Ordinal);

    // Property/event accessors (special-name get_/set_/add_/remove_). Constructors and operators are kept.
    private static bool IsAccessor(MethodDef md)
    {
        if (!md.IsSpecialName) return false;
        string n = md.Name;
        return n.StartsWith("get_", StringComparison.Ordinal) || n.StartsWith("set_", StringComparison.Ordinal)
            || n.StartsWith("add_", StringComparison.Ordinal) || n.StartsWith("remove_", StringComparison.Ordinal);
    }
}
