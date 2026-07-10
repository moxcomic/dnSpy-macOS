using dnlib.DotNet;
using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Read-only metadata inspector: resolves a nodeId to a dnlib entity and produces a kind-agnostic
/// sectioned property bag. RefTarget rows carry a tree nodeId so base/declaring/accessor navigate.
public sealed class InspectService
{
    private readonly Workspace _ws;
    public InspectService(Workspace ws) => _ws = ws;

    public InspectResult Inspect(string? nodeId)
    {
        var empty = Empty(nodeId ?? "");
        if (string.IsNullOrEmpty(nodeId)) return empty;
        string kind; int i; string rest;
        try { (kind, i, rest) = NodeId.Parse(nodeId); } catch { return empty; }
        if (i < 0 || i >= _ws.Modules.Count) return empty;
        var m = _ws.Modules[i];
        try
        {
            return kind switch
            {
                "asm" => InspectAssembly(i, m),
                "type" when uint.TryParse(rest, out var tt) => InspectType(i, m, tt),
                "member" when uint.TryParse(rest, out var mt) => InspectMember(i, m, mt),
                "res" when int.TryParse(rest, out var ri) => InspectResource(i, m, ri),
                _ => empty,
            };
        }
        catch { return empty; }
    }

    private static InspectResult Empty(string id) => new(id, "", "", Array.Empty<InspectSection>());
    private static string Tok(MDToken t) => $"0x{t.Raw:X8} · {t.Table} RID {t.Rid}";

    private int ModuleIndex(ModuleDef? m)
    { for (var k = 0; k < _ws.Modules.Count; k++) if (ReferenceEquals(_ws.Modules[k], m)) return k; return -1; }

    private string? TypeRef(ITypeDefOrRef? t)
    {
        var td = (t as TypeSpec)?.ScopeType?.ResolveTypeDef() ?? t?.ResolveTypeDef();
        if (td == null) return null;
        var idx = ModuleIndex(td.Module);
        return idx < 0 ? null : NodeId.Type(idx, td.MDToken.Raw);
    }
    private string? MemberRef(IMemberDef? d)
    {
        if (d == null) return null;
        var idx = ModuleIndex(d.Module);
        return idx < 0 ? null : NodeId.Member(idx, d.MDToken.Raw);
    }

    private static InspectRow[] CustomAttrs(CustomAttributeCollection cas)
    {
        try
        {
            return cas.Select(a => new InspectRow(a.TypeFullName,
                "(" + string.Join(", ", a.ConstructorArguments.Select(x => x.Value?.ToString() ?? "null")) + ")")).ToArray();
        }
        catch { return Array.Empty<InspectRow>(); }   // a malformed attribute must not blank the whole inspector
    }

    // Full CLI visibility mapping — protected / protected internal / private protected are common
    // and must not collapse to "internal".
    private static string TypeVisibility(TypeDef t) => (t.Attributes & TypeAttributes.VisibilityMask) switch
    {
        TypeAttributes.Public or TypeAttributes.NestedPublic => "public",
        TypeAttributes.NestedFamily => "protected",
        TypeAttributes.NestedFamORAssem => "protected internal",
        TypeAttributes.NestedFamANDAssem => "private protected",
        TypeAttributes.NestedPrivate => "private",
        TypeAttributes.NestedAssembly => "internal",
        _ => "internal",
    };
    private static string MemberVisibility(MethodAttributes a) => (a & MethodAttributes.MemberAccessMask) switch
    {
        MethodAttributes.Public => "public",
        MethodAttributes.Family => "protected",
        MethodAttributes.FamORAssem => "protected internal",
        MethodAttributes.FamANDAssem => "private protected",
        MethodAttributes.Assembly => "internal",
        MethodAttributes.Private => "private",
        _ => "private",
    };
    private static string MemberVisibility(FieldAttributes a) => (a & FieldAttributes.FieldAccessMask) switch
    {
        FieldAttributes.Public => "public",
        FieldAttributes.Family => "protected",
        FieldAttributes.FamORAssem => "protected internal",
        FieldAttributes.FamANDAssem => "private protected",
        FieldAttributes.Assembly => "internal",
        FieldAttributes.Private => "private",
        _ => "private",
    };

    private InspectResult InspectAssembly(int i, ModuleDefMD m)
    {
        var asm = m.Assembly;
        var assembly = new InspectRow[]
        {
            new("Name", asm?.Name ?? m.Name),
            new("Version", asm?.Version?.ToString() ?? "—"),
            new("Culture", string.IsNullOrEmpty(asm?.Culture) ? "neutral" : asm!.Culture),
            new("Public Key Token", asm?.PublicKeyToken?.ToString() ?? "null"),
        };
        var module = new InspectRow[]
        {
            new("Module", m.Name),
            new("Mvid", m.Mvid?.ToString() ?? "—"),
            new("Runtime", m.RuntimeVersion ?? "—"),
            new("Entry Point", m.EntryPoint?.FullName ?? "—"),
        };
        var contents = new InspectRow[]
        {
            new("Types", m.Types.Count(t => !t.IsGlobalModuleType).ToString()),
            new("Resources", m.Resources.Count.ToString()),
        };
        var sections = new List<InspectSection>
        {
            new("Assembly", assembly), new("Module", module), new("Contents", contents),
        };
        var refs = m.GetAssemblyRefs().Select(a => new InspectRow(a.Name, a.Version?.ToString() ?? "")).ToArray();
        if (refs.Length > 0) sections.Add(new("References", refs));
        return new InspectResult(NodeId.Asm(i), asm?.Name ?? m.Name, "assembly", sections.ToArray());
    }

    private InspectResult InspectType(int i, ModuleDefMD m, uint tok)
    {
        if (m.ResolveToken(tok) is not TypeDef t) return Empty(NodeId.Type(i, tok));
        string typeKind = t.IsInterface ? "interface"
            : t.IsEnum ? "enum"
            : (t.BaseType?.FullName == "System.MulticastDelegate" || t.BaseType?.FullName == "System.Delegate") ? "delegate"
            : t.IsValueType ? "struct" : "class";
        var mods = new List<string>();
        if (t.IsAbstract && t.IsSealed) mods.Add("static");
        else { if (t.IsAbstract && !t.IsInterface) mods.Add("abstract"); if (t.IsSealed && !t.IsEnum && !t.IsValueType) mods.Add("sealed"); }
        var typeRows = new List<InspectRow>
        {
            new("Full Name", t.FullName),
            new("Token", Tok(t.MDToken)),
            new("Kind", typeKind),
            new("Visibility", TypeVisibility(t)),
        };
        if (mods.Count > 0) typeRows.Add(new("Modifiers", string.Join(" ", mods)));
        if (t.BaseType != null) typeRows.Add(new("Base Type", t.BaseType.FullName, TypeRef(t.BaseType)));
        if (t.HasGenericParameters)
            typeRows.Add(new("Generic Parameters", string.Join(", ", t.GenericParameters.Select(g => (string)g.Name))));
        var sections = new List<InspectSection> { new("Type", typeRows.ToArray()) };
        var ifaces = t.Interfaces.Select(ii => new InspectRow("Interface", ii.Interface.FullName, TypeRef(ii.Interface))).ToArray();
        if (ifaces.Length > 0) sections.Add(new("Interfaces", ifaces));
        sections.Add(new("Members", new InspectRow[]
        {
            new("Methods", t.Methods.Count.ToString()),
            new("Fields", t.Fields.Count.ToString()),
            new("Properties", t.Properties.Count.ToString()),
            new("Events", t.Events.Count.ToString()),
        }));
        var ca = CustomAttrs(t.CustomAttributes);
        if (ca.Length > 0) sections.Add(new("Custom Attributes", ca));
        return new InspectResult(NodeId.Type(i, tok), t.Name, t.Namespace, sections.ToArray());
    }

    private InspectResult InspectMember(int i, ModuleDefMD m, uint tok) => m.ResolveToken(tok) switch
    {
        MethodDef md => InspectMethod(i, md),
        FieldDef fd => InspectField(i, fd),
        PropertyDef pd => InspectProperty(i, pd),
        EventDef ed => InspectEvent(i, ed),
        _ => Empty(NodeId.Member(i, tok)),
    };

    private InspectResult InspectMethod(int i, MethodDef md)
    {
        var mods = new List<string> { MemberVisibility(md.Attributes) };
        if (md.IsStatic) mods.Add("static");
        if (md.IsAbstract) mods.Add("abstract"); else if (md.IsVirtual) mods.Add("virtual");
        var rows = new List<InspectRow>
        {
            new("Name", md.Name),
            new("Token", Tok(md.MDToken)),
            new("Signature", md.MethodSig?.ToString() ?? md.FullName),
            new("Modifiers", string.Join(" ", mods)),
            new("Declaring Type", md.DeclaringType.FullName, TypeRef(md.DeclaringType)),
            new("RVA", $"0x{(uint)md.RVA:X}"),
        };
        var sections = new List<InspectSection> { new("Method", rows.ToArray()) };
        var ps = md.Parameters.Where(p => p.IsNormalMethodParameter)
            .Select(p => new InspectRow(p.Name.Length == 0 ? $"arg{p.MethodSigIndex}" : p.Name, p.Type?.FullName ?? "")).ToArray();
        if (ps.Length > 0) sections.Add(new("Parameters", ps));
        var ca = CustomAttrs(md.CustomAttributes);
        if (ca.Length > 0) sections.Add(new("Custom Attributes", ca));
        return new InspectResult(NodeId.Member(i, md.MDToken.Raw), md.Name + "()", md.DeclaringType.FullName, sections.ToArray());
    }

    private InspectResult InspectField(int i, FieldDef fd)
    {
        var mods = new List<string> { MemberVisibility(fd.Attributes) };
        if (fd.IsStatic) mods.Add("static");
        if (fd.IsLiteral) mods.Add("const"); else if (fd.IsInitOnly) mods.Add("readonly");
        var rows = new List<InspectRow>
        {
            new("Name", fd.Name),
            new("Token", Tok(fd.MDToken)),
            new("Type", fd.FieldType?.FullName ?? ""),
            new("Modifiers", string.Join(" ", mods)),
            new("Declaring Type", fd.DeclaringType.FullName, TypeRef(fd.DeclaringType)),
        };
        if (fd.IsLiteral && fd.Constant != null) rows.Add(new("Constant", fd.Constant.Value?.ToString() ?? "null"));
        var sections = new List<InspectSection> { new("Field", rows.ToArray()) };
        var ca = CustomAttrs(fd.CustomAttributes);
        if (ca.Length > 0) sections.Add(new("Custom Attributes", ca));
        return new InspectResult(NodeId.Member(i, fd.MDToken.Raw), fd.Name, fd.DeclaringType.FullName, sections.ToArray());
    }

    private InspectResult InspectProperty(int i, PropertyDef pd)
    {
        var rows = new List<InspectRow>
        {
            new("Name", pd.Name),
            new("Token", Tok(pd.MDToken)),
            new("Type", pd.PropertySig?.RetType?.FullName ?? ""),
            new("Declaring Type", pd.DeclaringType.FullName, TypeRef(pd.DeclaringType)),
        };
        if (pd.GetMethod != null) rows.Add(new("Getter", pd.GetMethod.Name, MemberRef(pd.GetMethod)));
        if (pd.SetMethod != null) rows.Add(new("Setter", pd.SetMethod.Name, MemberRef(pd.SetMethod)));
        var sections = new List<InspectSection> { new("Property", rows.ToArray()) };
        var ca = CustomAttrs(pd.CustomAttributes);
        if (ca.Length > 0) sections.Add(new("Custom Attributes", ca));
        return new InspectResult(NodeId.Member(i, pd.MDToken.Raw), pd.Name, pd.DeclaringType.FullName, sections.ToArray());
    }

    private InspectResult InspectEvent(int i, EventDef ed)
    {
        var rows = new List<InspectRow>
        {
            new("Name", ed.Name),
            new("Token", Tok(ed.MDToken)),
            new("Type", ed.EventType?.FullName ?? ""),
            new("Declaring Type", ed.DeclaringType.FullName, TypeRef(ed.DeclaringType)),
        };
        if (ed.AddMethod != null) rows.Add(new("Adder", ed.AddMethod.Name, MemberRef(ed.AddMethod)));
        if (ed.RemoveMethod != null) rows.Add(new("Remover", ed.RemoveMethod.Name, MemberRef(ed.RemoveMethod)));
        var sections = new List<InspectSection> { new("Event", rows.ToArray()) };
        var ca = CustomAttrs(ed.CustomAttributes);
        if (ca.Length > 0) sections.Add(new("Custom Attributes", ca));
        return new InspectResult(NodeId.Member(i, ed.MDToken.Raw), ed.Name, ed.DeclaringType.FullName, sections.ToArray());
    }

    private InspectResult InspectResource(int i, ModuleDefMD m, int ri)
    {
        if (ri < 0 || ri >= m.Resources.Count) return Empty(NodeId.Res(i, ri));
        var r = m.Resources[ri];
        var rows = new List<InspectRow>
        {
            new("Name", r.Name),
            new("Type", r.ResourceType.ToString()),
            new("Attributes", r.Attributes.ToString()),
        };
        if (r is EmbeddedResource er) rows.Add(new("Size", $"{er.CreateReader().Length} bytes"));
        return new InspectResult(NodeId.Res(i, ri), r.Name, "resource",
            new[] { new InspectSection("Resource", rows.ToArray()) });
    }
}
