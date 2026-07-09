using dnlib.DotNet;
using DnSpyMac.Engine.Protocol;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.TypeSystem;

namespace DnSpyMac.Engine;

public sealed class DecompileService
{
    private readonly Workspace _ws;
    private readonly Dictionary<string, CSharpDecompiler> _cache = new();
    public DecompileService(Workspace ws) => _ws = ws;

    public DecompileResult Decompile(string nodeId, string language)
    {
        var (_, i, rest) = NodeId.Parse(nodeId);
        var module = _ws.ModuleAt(i);
        var tok = uint.Parse(rest);
        var member = module.ResolveToken(tok);

        // Resolve to the top-level declaring type.
        TypeDef? td = member as TypeDef ?? (member as IMemberDef)?.DeclaringType;
        if (td is null) return new DecompileResult(language, "// unable to resolve type");
        while (td!.DeclaringType is not null) td = td.DeclaringType;

        var decompiler = GetDecompiler(module.Location);
        var ftn = new FullTypeName(new TopLevelTypeName(td.Namespace, td.Name));
        var text = decompiler.DecompileTypeAsString(ftn);
        return new DecompileResult(language, text);
    }

    private CSharpDecompiler GetDecompiler(string path)
    {
        if (_cache.TryGetValue(path, out var d)) return d;
        var settings = new DecompilerSettings(LanguageVersion.CSharp10_0) { ThrowOnAssemblyResolveErrors = false };
        d = new CSharpDecompiler(path, settings);
        _cache[path] = d;
        return d;
    }
}
