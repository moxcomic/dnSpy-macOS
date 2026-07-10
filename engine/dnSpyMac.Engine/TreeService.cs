using dnlib.DotNet;
using DnSpyMac.Engine.Protocol;
// Disambiguate: `AssemblyRef` exists in both DnSpyMac.Engine.Protocol (our DTO) and dnlib.DotNet.
using AssemblyRef = DnSpyMac.Engine.Protocol.AssemblyRef;

namespace DnSpyMac.Engine;

public sealed class TreeService
{
    private readonly Workspace _ws;
    public TreeService(Workspace ws) => _ws = ws;

    public LoadResult Load(string[] paths)
    {
        var refs = new List<AssemblyRef>();
        foreach (var p in paths)
        {
            var module = ModuleDefMD.Load(p);
            var i = _ws.Add(module);
            var name = module.Assembly?.Name ?? module.Name;
            refs.Add(new AssemblyRef(NodeId.Asm(i), name, p));
        }
        return new LoadResult(refs.ToArray());
    }

    public ChildrenResult Children(string nodeId)
    {
        var (kind, i, rest) = NodeId.Parse(nodeId);
        var module = _ws.ModuleAt(i);
        return kind switch
        {
            "asm" => Namespaces(i, module),
            "ns" => TypesInNamespace(i, module, rest == "-" ? "" : rest),
            "type" => TypeMembers(i, module, uint.Parse(rest)),
            "resfolder" => Resources(i, module),
            _ => new ChildrenResult(Array.Empty<TreeNode>()),
        };
    }

    private static ChildrenResult Namespaces(int i, ModuleDefMD m)
    {
        var namespaces = m.Types
            .Where(t => !t.IsGlobalModuleType)
            .Select(t => (string)t.Namespace)
            .Distinct()
            .OrderBy(n => n, StringComparer.Ordinal);
        var nodes = namespaces
            .Select(ns => new TreeNode(NodeId.Ns(i, ns), "namespace", ns.Length == 0 ? "-" : ns, true))
            .ToList();
        if (m.Resources.Count > 0)
            nodes.Add(new TreeNode(NodeId.ResFolder(i), "resfolder", "Resources", true));
        return new ChildrenResult(nodes.ToArray());
    }

    private static ChildrenResult Resources(int i, ModuleDefMD m)
    {
        var nodes = m.Resources
            .Select((r, idx) => new TreeNode(NodeId.Res(i, idx), "resource", r.Name, false))
            .ToArray();
        return new ChildrenResult(nodes);
    }

    private static ChildrenResult TypesInNamespace(int i, ModuleDefMD m, string ns)
    {
        var nodes = m.Types
            .Where(t => !t.IsGlobalModuleType && (string)t.Namespace == ns)
            .OrderBy(t => (string)t.Name, StringComparer.Ordinal)
            .Select(t => new TreeNode(NodeId.Type(i, t.MDToken.Raw), "type", t.Name,
                t.NestedTypes.Count + t.Methods.Count + t.Fields.Count + t.Properties.Count + t.Events.Count > 0))
            .ToArray();
        return new ChildrenResult(nodes);
    }

    private static ChildrenResult TypeMembers(int i, ModuleDefMD m, uint tok)
    {
        var td = (TypeDef)m.ResolveToken(tok);
        var nodes = new List<TreeNode>();
        foreach (var nt in td.NestedTypes.OrderBy(t => (string)t.Name, StringComparer.Ordinal))
            nodes.Add(new TreeNode(NodeId.Type(i, nt.MDToken.Raw), "type", nt.Name, true));
        foreach (var md in td.Methods.OrderBy(x => (string)x.Name, StringComparer.Ordinal))
            nodes.Add(new TreeNode(NodeId.Member(i, md.MDToken.Raw), "method", $"{md.Name}()", false));
        foreach (var fd in td.Fields.OrderBy(x => (string)x.Name, StringComparer.Ordinal))
            nodes.Add(new TreeNode(NodeId.Member(i, fd.MDToken.Raw), "field", fd.Name, false));
        foreach (var pd in td.Properties.OrderBy(x => (string)x.Name, StringComparer.Ordinal))
            nodes.Add(new TreeNode(NodeId.Member(i, pd.MDToken.Raw), "property", pd.Name, false));
        foreach (var ed in td.Events.OrderBy(x => (string)x.Name, StringComparer.Ordinal))
            nodes.Add(new TreeNode(NodeId.Member(i, ed.MDToken.Raw), "event", ed.Name, false));
        return new ChildrenResult(nodes.ToArray());
    }
}
