namespace DnSpyMac.Engine.Protocol;

public record ErrorEnvelope(string Code, string Message, string? Detail = null);

public record AssemblyRef(string Id, string Name, string Path);
public record LoadResult(AssemblyRef[] Assemblies);

// kind ∈ { "assembly","namespace","type","method","field","property","event" }
public record TreeNode(string Id, string Kind, string Label, bool HasChildren);
public record ChildrenResult(TreeNode[] Nodes);

// Maps a tree node id (type:/member:) to the 1-based line it starts on in Text.
public record MemberLine(string Id, int Line);
// Attribute runs over UTF-16 offsets into Text. Non-overlapping, sorted by Start.
public record ColorRun(int Start, int Len, string Kind);
// Target = tree nodeId ("type:{i}:{tok}"/"member:{i}:{tok}") when the referenced entity is in a
// loaded workspace assembly; null for external refs. Name = display/tooltip.
public record RefRun(int Start, int Len, string? Target, string Name);
public record DecompileResult(string Language, string Text, MemberLine[] Members, ColorRun[] Colors, RefRun[] Refs);

// A search hit. NodeId reuses the tree scheme (type:/member:) so results navigate via the
// existing selection→decompile→scroll path. For a string hit, NodeId is the containing method.
// Kind ∈ "type","method","field","property","event","string".
public record SearchResult(string NodeId, string Kind, string Label, string Context);
public record SearchResponse(SearchResult[] Results);

// An analyze hit (a caller for "usedBy", a callee/accessed member for "uses"). NodeId reuses the
// tree scheme so results navigate via the existing selection→decompile→scroll path. Kind ∈
// "type","method","field".
public record AnalyzeResult(string NodeId, string Kind, string Label, string Context);
public record AnalyzeResponse(AnalyzeResult[] Results);

// The metadata inspector's kind-agnostic property bag. RefTarget = a tree nodeId when a value
// (base/declaring type, accessor) points at a loaded entity, so the row navigates.
public record InspectRow(string Label, string Value, string? RefTarget = null);
public record InspectSection(string Heading, InspectRow[] Rows);
public record InspectResult(string NodeId, string Title, string Subtitle, InspectSection[] Sections);

// A resource's metadata + decoded text (text resources only). ContentType ∈ text|image|binary.
public record ResourceResult(string Name, string Kind, long Size, string ContentType, string? Text);
// A base64 byte slice of a resource / an assembly's PE, plus the full size (for the hex viewer).
public record BytesResult(string Base64, long TotalSize);

// Debugging (M2a). NodeId on a frame is set when the frame's assembly is loaded, so it navigates.
public record AttachResult(bool Ok, string? Error);
public record ThreadInfo(long Id, string Name);
public record FrameInfo(int Index, string Method, string Location, string? NodeId, int Line);
public record Breakpoint(int Id, int ResolvedLine, bool Bound);
public record ThreadsResult(ThreadInfo[] Threads);
public record CallStackResult(FrameInfo[] Frames);
public record LocalInfo(string Name, string Value, string Type, bool HasChildren, string Handle);
public record LocalsResult(LocalInfo[] Locals);
public record DebugStateEvent(string State, long? ThreadId);   // the debug/state notification payload
public record BreakpointEvent(int Id, int ResolvedLine, bool Bound);   // the debug/breakpoint notification payload
