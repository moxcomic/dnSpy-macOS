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
        var name = module.AssemblyName;
        for (var i = 0; i < _ws.Modules.Count; i++)
        {
            if (string.Equals(_ws.Modules[i].Assembly?.Name, name, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }
}
