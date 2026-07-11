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
    private readonly ReferenceResolver _resolver;
    private readonly Dictionary<string, CSharpDecompiler> _cache = new();
    private readonly Dictionary<string, SourceMap> _sourceMaps = new();   // keyed by type nodeId
    private readonly DecompilerSettings _settings =
        new(LanguageVersion.CSharp10_0) { ThrowOnAssemblyResolveErrors = false };
    public DecompileService(Workspace ws)
    {
        _ws = ws;
        _resolver = new ReferenceResolver(ws);
    }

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

        // IL: disassemble the type via ReflectionDisassembler, recording opcode/directive colors
        // and operand reference runs. C# (the default) falls through to the syntax-tree path below.
        if (language == "il")
        {
            var (ilText, ilColors, ilRefs, ilMembers) = IlEmitter.Emit(i, module, td, _resolver);
            return new DecompileResult("il", ilText, ilMembers, ilColors, ilRefs);
        }

        var decompiler = GetDecompiler(module.Location);
        var ftn = new FullTypeName(new TopLevelTypeName(td.Namespace, td.Name));

        // Decompile to a syntax tree, then format it with a writer that records each node's
        // source location — this lets us map every member back to the line it starts on.
        var tree = decompiler.DecompileType(ftn);
        using var sw = new StringWriter();
        // CreateWriterThatSetsLocationsInAST records each node's source location (drives the
        // member→line map below); HighlightingTokenWriter decorates it to also record color/ref
        // runs. It reads offsets from `sw`, so it must sit above the location-setting writer.
        var located = TokenWriter.CreateWriterThatSetsLocationsInAST(sw);
        var hl = new HighlightingTokenWriter(located, sw, _resolver);
        tree.AcceptVisitor(new CSharpOutputVisitor(hl, _settings.CSharpFormattingOptions));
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
            hl.Colors.ToArray(), hl.Refs.ToArray());
    }

    private CSharpDecompiler GetDecompiler(string path)
    {
        if (_cache.TryGetValue(path, out var d)) return d;
        d = new CSharpDecompiler(path, _settings);
        _cache[path] = d;
        return d;
    }

    /// Resolve a type/member nodeId + source line to (declaring-type full name, method token, IL offset),
    /// building + caching the type's source map on demand. Null if the line maps to no executable point.
    public (string typeFullName, string methodName, uint methodToken, int ilOffset)? LineToLocation(string nodeId, int line)
    {
        var (_, i, rest) = NodeId.Parse(nodeId);
        var module = _ws.ModuleAt(i);
        var top = TopType(module, uint.Parse(rest));
        if (top is null) return null;
        var typeNodeId = NodeId.Type(i, top.MDToken.Raw);
        var map = SourceMapFor(module, typeNodeId, top);
        var loc = map.LineToLocation(line);
        if (loc is null) return null;
        if (module.ResolveToken(loc.Value.methodToken) is not MethodDef md) return null;
        return (md.DeclaringType.ReflectionFullName, md.Name.String, loc.Value.methodToken, loc.Value.ilOffset);
    }

    /// The source line for a frame's (method token, IL offset), building the declaring type's map on
    /// demand. -1 when unmapped (native/hidden/unresolved).
    public int LocationToLine(int moduleIndex, uint methodToken, int ilOffset)
    {
        if (moduleIndex < 0 || moduleIndex >= _ws.Modules.Count) return -1;
        var module = _ws.ModuleAt(moduleIndex);
        if (module.ResolveToken(methodToken) is not MethodDef md) return -1;
        var top = md.DeclaringType;
        while (top.DeclaringType is not null) top = top.DeclaringType;
        var typeNodeId = NodeId.Type(moduleIndex, top.MDToken.Raw);
        return SourceMapFor(module, typeNodeId, top).LocationToLine(methodToken, ilOffset);
    }

    private static TypeDef? TopType(ModuleDef module, uint token)
    {
        var member = module.ResolveToken(token);
        TypeDef? td = member as TypeDef ?? (member as IMemberDef)?.DeclaringType;
        if (td is null) return null;
        while (td.DeclaringType is not null) td = td.DeclaringType;
        return td;
    }

    private SourceMap SourceMapFor(ModuleDef module, string typeNodeId, TypeDef top)
    {
        if (_sourceMaps.TryGetValue(typeNodeId, out var cached)) return cached;
        var map = BuildSourceMap(module, top);
        _sourceMaps[typeNodeId] = map;
        return map;
    }

    private SourceMap BuildSourceMap(ModuleDef module, TypeDef top)
    {
        var decompiler = GetDecompiler(module.Location);
        var ftn = new FullTypeName(new TopLevelTypeName(top.Namespace, top.Name));
        var tree = decompiler.DecompileType(ftn);
        // CreateSequencePoints reads AST node locations, so run the location-setting output pass first
        // (same pass Decompile() uses to build MemberLine).
        using var sw = new StringWriter();
        var located = ICSharpCode.Decompiler.CSharp.OutputVisitor.TokenWriter.CreateWriterThatSetsLocationsInAST(sw);
        tree.AcceptVisitor(new ICSharpCode.Decompiler.CSharp.OutputVisitor.CSharpOutputVisitor(
            located, _settings.CSharpFormattingOptions));

        var map = new SourceMap();
        foreach (var (func, points) in decompiler.CreateSequencePoints(tree))
        {
            var m = func.Method;
            if (m is null || m.MetadataToken.IsNil) continue;
            uint tok = (uint)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(m.MetadataToken);
            foreach (var p in points)
                if (!p.IsHidden) map.Add(tok, p.StartLine, p.Offset, p.EndOffset);
        }
        map.Sort();
        return map;
    }
}
