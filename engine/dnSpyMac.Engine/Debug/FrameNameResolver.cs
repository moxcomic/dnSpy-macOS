using dnlib.DotNet;

namespace DnSpyMac.Engine;

/// Resolve a DAP stack-frame's method DISPLAY name (e.g. "Program.Work()") to a tree nodeId, for CoreCLR
/// frames that carry no metadata token. Used by DebugService.Enrich's Token==0 branch (and, later, by
/// M3b-2's function-breakpoint mapping). Best-effort + first-match: DAP display names carry no signature,
/// so overloads resolve to the first method of that name; a matched type with no matched method falls back
/// to the type node; a bare name with no "Type." qualifier returns null.
public static class FrameNameResolver
{
    public static string? Resolve(Workspace ws, string assembly, string methodDisplayName)
    {
        if (string.IsNullOrEmpty(assembly) || string.IsNullOrEmpty(methodDisplayName)) return null;

        // Locate the module by assembly SIMPLE name — the same key DebugService.Enrich matches on.
        int moduleIndex = -1;
        for (int i = 0; i < ws.Modules.Count; i++)
        {
            string name = ws.Modules[i].Assembly?.Name ?? ws.Modules[i].Name;
            if (string.Equals(name, assembly, StringComparison.Ordinal)) { moduleIndex = i; break; }
        }
        if (moduleIndex < 0) return null;

        // "Namespace.Type.Method(args)" → typeFullName="Namespace.Type", method="Method".
        string sig = methodDisplayName;
        int paren = sig.IndexOf('(');
        if (paren >= 0) sig = sig[..paren];
        sig = sig.Trim();
        int dot = sig.LastIndexOf('.');
        if (dot <= 0) return null;                       // bare name (no type qualifier) → unresolvable
        string typeFullName = sig[..dot];
        string method = sig[(dot + 1)..];

        var module = ws.Modules[moduleIndex];
        foreach (var type in module.GetTypes())          // includes nested types
        {
            if (!string.Equals(type.FullName, typeFullName, StringComparison.Ordinal)) continue;
            foreach (var m in type.Methods)
                if (string.Equals(m.Name, method, StringComparison.Ordinal))
                    return NodeId.Member(moduleIndex, m.MDToken.Raw);
            return NodeId.Type(moduleIndex, type.MDToken.Raw);   // type matched, method didn't → type node
        }
        return null;
    }
}
