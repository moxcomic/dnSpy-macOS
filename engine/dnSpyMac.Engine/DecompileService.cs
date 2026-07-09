using dnlib.DotNet;
using DnSpyMac.Engine.Protocol;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.TypeSystem;
using System.Reflection.Metadata.Ecma335;

namespace DnSpyMac.Engine;

public sealed class DecompileService
{
    private readonly Workspace _ws;
    private readonly Dictionary<string, CSharpDecompiler> _cache = new();
    private readonly DecompilerSettings _settings =
        new(LanguageVersion.CSharp10_0) { ThrowOnAssemblyResolveErrors = false };
    public DecompileService(Workspace ws) => _ws = ws;

    public DecompileResult Decompile(string nodeId, string language)
    {
        var (_, i, rest) = NodeId.Parse(nodeId);
        var module = _ws.ModuleAt(i);
        var tok = uint.Parse(rest);
        var member = module.ResolveToken(tok);

        // Resolve to the top-level declaring type.
        TypeDef? td = member as TypeDef ?? (member as IMemberDef)?.DeclaringType;
        if (td is null)
            return new DecompileResult(language, "// unable to resolve type",
                Array.Empty<MemberLine>(), Array.Empty<ColorRun>(), Array.Empty<RefRun>());
        while (td!.DeclaringType is not null) td = td.DeclaringType;

        var decompiler = GetDecompiler(module.Location);
        var ftn = new FullTypeName(new TopLevelTypeName(td.Namespace, td.Name));

        // Decompile to a syntax tree, then format it with a writer that records each node's
        // source location — this lets us map every member back to the line it starts on.
        var tree = decompiler.DecompileType(ftn);
        using var sw = new StringWriter();
        var tokenWriter = TokenWriter.CreateWriterThatSetsLocationsInAST(sw);
        tree.AcceptVisitor(new CSharpOutputVisitor(tokenWriter, _settings.CSharpFormattingOptions));
        var text = sw.ToString();

        var members = new List<MemberLine>();
        foreach (var node in tree.DescendantsAndSelf.OfType<EntityDeclaration>())
        {
            if (node.GetSymbol() is not IEntity entity || entity.MetadataToken.IsNil) continue;
            var memberTok = (uint)MetadataTokens.GetToken(entity.MetadataToken);
            var id = node is TypeDeclaration ? NodeId.Type(i, memberTok) : NodeId.Member(i, memberTok);
            members.Add(new MemberLine(id, node.StartLocation.Line));
        }
        return new DecompileResult(language, text, members.ToArray(),
            Array.Empty<ColorRun>(), Array.Empty<RefRun>());
    }

    private CSharpDecompiler GetDecompiler(string path)
    {
        if (_cache.TryGetValue(path, out var d)) return d;
        d = new CSharpDecompiler(path, _settings);
        _cache[path] = d;
        return d;
    }
}
