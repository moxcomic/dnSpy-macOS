namespace DnSpyMac.Engine.Protocol;

public record ErrorEnvelope(string Code, string Message, string? Detail = null);

public record AssemblyRef(string Id, string Name, string Path);
public record LoadResult(AssemblyRef[] Assemblies);

// kind ∈ { "assembly","namespace","type","method","field","property","event" }
public record TreeNode(string Id, string Kind, string Label, bool HasChildren);
public record ChildrenResult(TreeNode[] Nodes);

public record DecompileResult(string Language, string Text);
