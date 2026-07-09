using ICSharpCode.Decompiler.TypeSystem;
using System.Reflection.Metadata.Ecma335;

namespace DnSpyMac.Engine;

/// Maps a decompiler entity to a workspace tree nodeId, or null when the entity's
/// declaring assembly is not loaded (external reference, e.g. System.*).
public sealed class ReferenceResolver
{
    private readonly Workspace _ws;
    public ReferenceResolver(Workspace ws) => _ws = ws;

    public string? Resolve(IEntity? entity)
    {
        if (entity is null || entity.MetadataToken.IsNil) return null;
        var idx = FindModuleIndex(entity.ParentModule);
        if (idx < 0) return null;
        var tok = (uint)MetadataTokens.GetToken(entity.MetadataToken);
        return entity.SymbolKind == SymbolKind.TypeDefinition
            ? NodeId.Type(idx, tok)
            : NodeId.Member(idx, tok);
    }

    private int FindModuleIndex(IModule? module)
    {
        if (module is null) return -1;
        // Match on the FULL assembly identity (name+version+culture+PKT), not the simple name:
        // two loaded assemblies that share a simple name would otherwise resolve references to
        // whichever was loaded first — the wrong module. FullAssemblyName is the ICSharpCode.
        // Decompiler 9.0 IModule property; it formats identically to dnlib's AssemblyDef.FullName.
        var full = module.FullAssemblyName;
        if (string.IsNullOrEmpty(full)) return -1;

        // Collect every loaded module with this identity and resolve only when EXACTLY one matches;
        // zero (external reference) or more than one (ambiguous) both yield -1 → null nodeId.
        var match = -1;
        for (var i = 0; i < _ws.Modules.Count; i++)
        {
            if (!string.Equals(_ws.Modules[i].Assembly?.FullName, full, StringComparison.Ordinal))
                continue;
            if (match >= 0) return -1; // second match → ambiguous
            match = i;
        }
        return match;
    }
}
