namespace DnSpyMac.Engine.Protocol;

public record ErrorEnvelope(string Code, string Message, string? Detail = null);

public record AssemblyRef(string Id, string Name, string Path);
public record LoadResult(AssemblyRef[] Assemblies);

// kind ∈ { "assembly","namespace","type","method","field","property","event" }
public record TreeNode(string Id, string Kind, string Label, bool HasChildren);
public record ChildrenResult(TreeNode[] Nodes);

// Maps a tree node id (type:/member:) to the 1-based line it starts on in Text.
public record MemberLine(string Id, int Line);
public record DecompileResult(string Language, string Text, MemberLine[] Members);
