using System.ComponentModel;
using DnSpyMac.Engine.Protocol;
using ModelContextProtocol.Server;

namespace DnSpyMac.Engine;

/// The MCP tool surface — 1:1 with RpcApi. Each tool forwards into a method already serialized by RpcApi.Guarded,
/// so agent calls and the app's own stdio calls interleave safely on one gate, against the LIVE workspace + debug
/// session. Tool names map the RPC names with '/'→'_'. `Catalog` is the source of truth the control RPCs hand to
/// the app; it MUST stay in lockstep with the [McpServerTool] methods below (a later task asserts tools/list == Catalog).
///
/// NOTE (shared workspace, intended): workspace_load changes the app's tree; the debug_* tools drive THE live debug
/// session the app's Debug drawer shows. MCP tools are request/response, so async debug/state events are NOT pushed
/// to the agent — an agent watches a run by polling debug_threads/debug_callStack/debug_locals.
[McpServerToolType]
public sealed class McpTools
{
    private readonly RpcApi _api;
    public McpTools(RpcApi api) => _api = api;

    [McpServerTool(Name = "health_ping"), Description("Liveness check; returns \"ok\".")]
    public string HealthPing() => _api.Ping();

    [McpServerTool(Name = "workspace_load"), Description("Load .NET assemblies (file paths) into the shared dnSpy workspace; changes what the app shows.")]
    public Task<LoadResult> WorkspaceLoad(string[] paths) => _api.Load(paths);

    [McpServerTool(Name = "tree_children"), Description("List the child nodes of a tree node. nodeId scheme: asm:/ns:/type:/member:.")]
    public Task<ChildrenResult> TreeChildren(string nodeId) => _api.Children(nodeId);

    [McpServerTool(Name = "decompile"), Description("Decompile a type or member node. language: \"csharp\" or \"il\".")]
    public Task<DecompileResult> Decompile(string nodeId, string language) => _api.Decompile(nodeId, language);

    [McpServerTool(Name = "search"), Description("Search types/members/strings. kinds: optional filter; limit: max results.")]
    public Task<SearchResponse> Search(string query, string[]? kinds, int limit) => _api.Search(query, kinds, limit);

    [McpServerTool(Name = "analyze"), Description("Call-hierarchy for a node. relation: \"usedBy\" or \"uses\".")]
    public Task<AnalyzeResponse> Analyze(string nodeId, string relation) => _api.Analyze(nodeId, relation);

    [McpServerTool(Name = "inspect"), Description("Metadata inspector rows for a node.")]
    public Task<InspectResult> Inspect(string nodeId) => _api.Inspect(nodeId);

    [McpServerTool(Name = "resource"), Description("A managed resource's metadata + decoded text (text resources).")]
    public Task<ResourceResult?> Resource(string nodeId) => _api.Resource(nodeId);

    [McpServerTool(Name = "bytes"), Description("A base64 byte slice of a resource/blob. offset+length window.")]
    public Task<BytesResult> Bytes(string nodeId, long offset, int length) => _api.Bytes(nodeId, offset, length);

    [McpServerTool(Name = "debug_attach"), Description("Attach the debugger to a Mono target at host:port. Drives the live session.")]
    public Task<AttachResult> DebugAttach(string host, int port) => _api.DebugAttach(host, port);

    [McpServerTool(Name = "debug_launch"), Description("Launch an assembly under the debugger. targetKind: \"mono\" or \"coreclr\".")]
    public Task<AttachResult> DebugLaunch(string path, string targetKind) => _api.DebugLaunch(path, targetKind);

    [McpServerTool(Name = "debug_detach"), Description("Detach/stop the debug session.")]
    public Task<bool> DebugDetach() => _api.DebugDetach();

    [McpServerTool(Name = "debug_pause"), Description("Pause the running target.")]
    public Task<bool> DebugPause() => _api.DebugPause();

    [McpServerTool(Name = "debug_resume"), Description("Resume the paused target.")]
    public Task<bool> DebugResume() => _api.DebugResume();

    [McpServerTool(Name = "debug_step"), Description("Single-step a thread. kind: \"into\", \"over\", or \"out\".")]
    public Task<bool> DebugStep(long threadId, string kind) => _api.DebugStep(threadId, kind);

    [McpServerTool(Name = "debug_threads"), Description("List the target's threads (poll after a stop).")]
    public Task<ThreadsResult> DebugThreads() => _api.DebugThreads();

    [McpServerTool(Name = "debug_callStack"), Description("The call stack of a thread (poll after a stop).")]
    public Task<CallStackResult> DebugCallStack(long threadId) => _api.DebugCallStack(threadId);

    [McpServerTool(Name = "debug_locals"), Description("Locals of a frame. Handles feed debug_expandValue.")]
    public Task<LocalsResult> DebugLocals(long threadId, int frameIndex) => _api.DebugLocals(threadId, frameIndex);

    [McpServerTool(Name = "debug_expandValue"), Description("Expand a structured value by its handle from debug_locals.")]
    public Task<LocalsResult> DebugExpandValue(string handle) => _api.DebugExpandValue(handle);

    [McpServerTool(Name = "debug_setBreakpoint"), Description("Set a breakpoint at a decompiled line of a node. Returns the resolved line + bound state.")]
    public Task<Breakpoint> DebugSetBreakpoint(string nodeId, int line) => _api.DebugSetBreakpoint(nodeId, line);

    [McpServerTool(Name = "debug_clearBreakpoint"), Description("Clear a breakpoint by its engine id.")]
    public Task<bool> DebugClearBreakpoint(int id) => _api.DebugClearBreakpoint(id);

    /// The catalog the control RPCs return to the app. One entry per [McpServerTool] above, same name + description.
    public static McpToolInfo[] Catalog { get; } =
    [
        new("health_ping", "Liveness check; returns \"ok\"."),
        new("workspace_load", "Load .NET assemblies (file paths) into the shared dnSpy workspace; changes what the app shows."),
        new("tree_children", "List the child nodes of a tree node. nodeId scheme: asm:/ns:/type:/member:."),
        new("decompile", "Decompile a type or member node. language: \"csharp\" or \"il\"."),
        new("search", "Search types/members/strings. kinds: optional filter; limit: max results."),
        new("analyze", "Call-hierarchy for a node. relation: \"usedBy\" or \"uses\"."),
        new("inspect", "Metadata inspector rows for a node."),
        new("resource", "A managed resource's metadata + decoded text (text resources)."),
        new("bytes", "A base64 byte slice of a resource/blob. offset+length window."),
        new("debug_attach", "Attach the debugger to a Mono target at host:port. Drives the live session."),
        new("debug_launch", "Launch an assembly under the debugger. targetKind: \"mono\" or \"coreclr\"."),
        new("debug_detach", "Detach/stop the debug session."),
        new("debug_pause", "Pause the running target."),
        new("debug_resume", "Resume the paused target."),
        new("debug_step", "Single-step a thread. kind: \"into\", \"over\", or \"out\"."),
        new("debug_threads", "List the target's threads (poll after a stop)."),
        new("debug_callStack", "The call stack of a thread (poll after a stop)."),
        new("debug_locals", "Locals of a frame. Handles feed debug_expandValue."),
        new("debug_expandValue", "Expand a structured value by its handle from debug_locals."),
        new("debug_setBreakpoint", "Set a breakpoint at a decompiled line of a node. Returns the resolved line + bound state."),
        new("debug_clearBreakpoint", "Clear a breakpoint by its engine id."),
    ];
}
