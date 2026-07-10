namespace DnSpyMac.Engine;

/// Node id formats:
///   asm:{i}                       — loaded assembly at index i
///   ns:{i}:{namespace}            — namespace (empty namespace => "-")
///   type:{i}:{mdToken}            — a TypeDef by raw metadata token
///   member:{i}:{mdToken}          — a method/field/property/event
public static class NodeId
{
    public static string Asm(int i) => $"asm:{i}";
    public static string Ns(int i, string ns) => $"ns:{i}:{(ns.Length == 0 ? "-" : ns)}";
    public static string Type(int i, uint tok) => $"type:{i}:{tok}";
    public static string Member(int i, uint tok) => $"member:{i}:{tok}";
    public static string ResFolder(int i) => $"resfolder:{i}";
    public static string Res(int i, int index) => $"res:{i}:{index}";

    public static (string kind, int index, string rest) Parse(string id)
    {
        var parts = id.Split(':', 3);
        return (parts[0], int.Parse(parts[1]), parts.Length > 2 ? parts[2] : "");
    }
}
