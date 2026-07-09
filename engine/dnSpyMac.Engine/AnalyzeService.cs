using dnlib.DotNet;
using dnlib.DotNet.Emit;
using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Call-hierarchy analysis over loaded modules via dnlib instruction operands (no decompilation).
///   usedBy = methods that reference the target (callers / field accessors / type users)
///   uses   = the members the target references (its callees / accessed fields)
/// Property/event targets delegate to their accessor methods. Results carry tree nodeIds, are
/// limited to loaded modules so every leaf is navigable, deduped by nodeId, ordered by (kind, label).
///
/// Known limitations (documented follow-ups — see the analyzer spec §9):
///  - Cross-assembly edges between two loaded modules are not resolved: TreeService loads each module
///    without a shared AssemblyResolver, so a reference from module A into module B resolves to null
///    and is dropped. This under-reports (never corrupts); intra-module analysis is exact. A shared
///    ModuleContext in the loader is the multi-assembly follow-up.
///  - Operand-scan only: a type used solely in a signature (parameter/return/field/base/constraint)
///    or reached via virtual/interface dispatch is not attributed to that type. No result cap yet.
public sealed class AnalyzeService
{
    private readonly Workspace _ws;
    public AnalyzeService(Workspace ws) => _ws = ws;

    public AnalyzeResponse Analyze(string? nodeId, string? relation)
    {
        var targets = ResolveTargets(nodeId);
        if (targets.Count == 0) return new AnalyzeResponse(Array.Empty<AnalyzeResult>());

        var acc = new Dictionary<string, AnalyzeResult>(StringComparer.Ordinal);   // dedup by nodeId
        if (string.Equals(relation, "usedBy", StringComparison.OrdinalIgnoreCase))
            foreach (var t in targets) UsedBy(t, acc);
        else if (string.Equals(relation, "uses", StringComparison.OrdinalIgnoreCase))
            foreach (var t in targets) Uses(t, acc);

        var results = acc.Values
            .OrderBy(r => r.Kind, StringComparer.Ordinal)
            .ThenBy(r => r.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new AnalyzeResponse(results);
    }

    // Resolve a type:/member: nodeId to concrete defs. Property/event → accessor methods, so all
    // matching below operates only on TypeDef / MethodDef / FieldDef targets.
    private List<IMemberDef> ResolveTargets(string? nodeId)
    {
        var list = new List<IMemberDef>();
        if (string.IsNullOrEmpty(nodeId)) return list;
        string kind; int i; string rest;
        try { (kind, i, rest) = NodeId.Parse(nodeId); }
        catch { return list; }
        if ((kind != "type" && kind != "member") || i < 0 || i >= _ws.Modules.Count) return list;
        if (!uint.TryParse(rest, out var tok)) return list;

        IMemberDef? resolved;
        try { resolved = _ws.Modules[i].ResolveToken(tok) as IMemberDef; }
        catch { return list; }   // arbitrary / out-of-range client token → no targets

        switch (resolved)
        {
            case PropertyDef p:
                foreach (var m in p.GetMethods) list.Add(m);
                foreach (var m in p.SetMethods) list.Add(m);
                foreach (var m in p.OtherMethods) list.Add(m);
                break;
            case EventDef e:
                if (e.AddMethod is { } am) list.Add(am);
                if (e.RemoveMethod is { } rm) list.Add(rm);
                if (e.InvokeMethod is { } inv) list.Add(inv);
                foreach (var m in e.OtherMethods) list.Add(m);
                break;
            case MethodDef md: list.Add(md); break;
            case FieldDef fd: list.Add(fd); break;
            case TypeDef td: list.Add(td); break;
        }
        return list;
    }

    private void UsedBy(IMemberDef target, Dictionary<string, AnalyzeResult> acc)
    {
        for (var i = 0; i < _ws.Modules.Count; i++)
            foreach (var type in _ws.Modules[i].GetTypes())
                foreach (var caller in type.Methods)
                {
                    if (!caller.HasBody) continue;
                    try
                    {
                        foreach (var ins in caller.Body.Instructions)
                            if (References(ins, target)) { Add(caller, i, acc); break; }
                    }
                    catch { /* skip a malformed body rather than failing the whole query */ }
                }
    }

    private static bool References(Instruction ins, IMemberDef target) => target switch
    {
        MethodDef tm => ins.OpCode.OperandType is OperandType.InlineMethod or OperandType.InlineTok
            && ins.Operand is IMethod im && SameDef(im.ResolveMethodDef(), tm),
        FieldDef tf => ins.OpCode.OperandType is OperandType.InlineField or OperandType.InlineTok
            && ins.Operand is IField f && SameDef(f.ResolveFieldDef(), tf),
        TypeDef tt => ReferencesType(ins, tt),
        _ => false,
    };

    private static bool ReferencesType(Instruction ins, TypeDef tt) => ins.OpCode.OperandType switch
    {
        OperandType.InlineType => ins.Operand is ITypeDefOrRef tr && SameType(ToTypeDef(tr), tt),
        OperandType.InlineMethod => ins.Operand is IMethod im && SameType(ToTypeDef(im.DeclaringType), tt),
        OperandType.InlineField => ins.Operand is IField f && SameType(ToTypeDef(f.DeclaringType), tt),
        OperandType.InlineTok => ins.Operand switch
        {
            ITypeDefOrRef tr => SameType(ToTypeDef(tr), tt),
            IMethod im => SameType(ToTypeDef(im.DeclaringType), tt),
            IField f => SameType(ToTypeDef(f.DeclaringType), tt),
            _ => false,
        },
        _ => false,
    };

    // Resolve a type reference to its TypeDef, peeling a TypeSpec (constructed generic, array, …) to
    // its underlying scope type so usedBy(genericType) matches List<int>, Foo[], etc. Non-TypeSpec
    // refs resolve exactly as before — no behavior change for the tested (non-generic) paths.
    private static TypeDef? ToTypeDef(ITypeDefOrRef? t)
        => (t as TypeSpec)?.ScopeType?.ResolveTypeDef() ?? t?.ResolveTypeDef();

    private void Uses(IMemberDef target, Dictionary<string, AnalyzeResult> acc)
    {
        switch (target)
        {
            case TypeDef td: foreach (var m in td.Methods) UsesOfMethod(m, acc); break;
            case MethodDef md: UsesOfMethod(md, acc); break;
            // FieldDef → a field calls nothing: no results.
        }
    }

    private void UsesOfMethod(MethodDef md, Dictionary<string, AnalyzeResult> acc)
    {
        if (!md.HasBody) return;
        try
        {
            foreach (var ins in md.Body.Instructions)
                switch (ins.OpCode.OperandType)
                {
                    case OperandType.InlineMethod when ins.Operand is IMethod im:
                        Add(im.ResolveMethodDef(), acc); break;
                    case OperandType.InlineField when ins.Operand is IField f:
                        Add(f.ResolveFieldDef(), acc); break;
                    case OperandType.InlineTok:
                        if (ins.Operand is IMethod im2) Add(im2.ResolveMethodDef(), acc);
                        else if (ins.Operand is IField f2) Add(f2.ResolveFieldDef(), acc);
                        break;
                }
        }
        catch { /* skip a malformed body */ }
    }

    private void Add(MethodDef caller, int moduleIndex, Dictionary<string, AnalyzeResult> acc)
    {
        var r = ToResult(caller, moduleIndex);
        if (r != null) acc[r.NodeId] = r;
    }

    private void Add(IMemberDef? def, Dictionary<string, AnalyzeResult> acc)
    {
        if (def is null) return;
        var idx = ModuleIndex(def.Module);
        if (idx < 0) return;                    // outside the loaded set → keep every leaf navigable
        var r = ToResult(def, idx);
        if (r != null) acc[r.NodeId] = r;
    }

    private int ModuleIndex(ModuleDef? m)
    {
        for (var i = 0; i < _ws.Modules.Count; i++) if (ReferenceEquals(_ws.Modules[i], m)) return i;
        return -1;
    }

    private static AnalyzeResult? ToResult(IMemberDef def, int i) => def switch
    {
        TypeDef t => new AnalyzeResult(NodeId.Type(i, t.MDToken.Raw), "type", t.Name, t.Namespace),
        MethodDef m => new AnalyzeResult(NodeId.Member(i, m.MDToken.Raw), "method", m.Name + "()", m.DeclaringType?.FullName ?? ""),
        FieldDef f => new AnalyzeResult(NodeId.Member(i, f.MDToken.Raw), "field", f.Name, f.DeclaringType?.FullName ?? ""),
        _ => null,
    };

    private static bool SameDef(IMemberDef? a, IMemberDef? b)
        => a != null && b != null && ReferenceEquals(a.Module, b.Module) && a.MDToken.Raw == b.MDToken.Raw;

    private static bool SameType(TypeDef? a, TypeDef? b)
        => a != null && b != null && ReferenceEquals(a.Module, b.Module) && a.MDToken.Raw == b.MDToken.Raw;
}
