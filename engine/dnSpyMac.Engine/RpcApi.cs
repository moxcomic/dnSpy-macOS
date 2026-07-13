using DnSpyMac.Engine.Protocol;
using StreamJsonRpc;

namespace DnSpyMac.Engine;

public sealed class RpcApi
{
    private readonly TreeService _tree;
    private readonly DecompileService _decompile;
    private readonly SearchService _search;
    private readonly AnalyzeService _analyze;
    private readonly InspectService _inspect;
    private readonly ResourceService _resources;
    private readonly DebugService _debug;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly McpServer _mcp = new();
    private readonly SemaphoreSlim _mcpGate = new(1, 1);   // serializes start/stop; NOT the workspace gate

    public RpcApi(Workspace ws)
    {
        _tree = new TreeService(ws);
        _decompile = new DecompileService(ws);
        _search = new SearchService(ws);
        _analyze = new AnalyzeService(ws);
        _inspect = new InspectService(ws);
        _resources = new ResourceService(ws);
        _debug = new DebugService(ws, decompile: _decompile);   // decompile drives source-line breakpoints + FrameInfo.Line
    }

    private async Task<T> Guarded<T>(Func<T> op)
    {
        await _gate.WaitAsync();
        try { return op(); } finally { _gate.Release(); }
    }

    [JsonRpcMethod("health/ping")]
    public string Ping() => "ok";

    [JsonRpcMethod("workspace/load")]
    public Task<LoadResult> Load(string[] paths) => Guarded(() => _tree.Load(paths));

    [JsonRpcMethod("tree/children")]
    public Task<ChildrenResult> Children(string nodeId) => Guarded(() => _tree.Children(nodeId));

    [JsonRpcMethod("decompile")]
    public Task<DecompileResult> Decompile(string nodeId, string language) => Guarded(() => _decompile.Decompile(nodeId, language));

    [JsonRpcMethod("search")]
    public Task<SearchResponse> Search(string query, string[]? kinds, int limit) => Guarded(() => _search.Search(query, kinds, limit));

    [JsonRpcMethod("analyze")]
    public Task<AnalyzeResponse> Analyze(string nodeId, string relation) => Guarded(() => _analyze.Analyze(nodeId, relation));

    [JsonRpcMethod("inspect")]
    public Task<InspectResult> Inspect(string nodeId) => Guarded(() => _inspect.Inspect(nodeId));

    [JsonRpcMethod("resource")]
    public Task<ResourceResult?> Resource(string nodeId) => Guarded(() => _resources.Resource(nodeId));

    [JsonRpcMethod("bytes")]
    public Task<BytesResult> Bytes(string nodeId, long offset, int length) => Guarded(() => _resources.Bytes(nodeId, offset, length));

    public void SetDebugNotify(Func<string, object?, Task> notify) => _debug.Notify = notify;

    [JsonRpcMethod("debug/attach")]
    public Task<AttachResult> DebugAttach(string host, int port) => Guarded(() => _debug.Attach(host, port));
    [JsonRpcMethod("debug/launch")]
    public Task<AttachResult> DebugLaunch(string path, string targetKind = "mono") => Guarded(() => _debug.Launch(path, targetKind));
    [JsonRpcMethod("debug/detach")]
    public Task<bool> DebugDetach() => Guarded(() => { _debug.Detach(); return true; });
    [JsonRpcMethod("debug/pause")]
    public Task<bool> DebugPause() => Guarded(() => { _debug.Pause(); return true; });
    [JsonRpcMethod("debug/resume")]
    public Task<bool> DebugResume() => Guarded(() => { _debug.Resume(); return true; });
    [JsonRpcMethod("debug/step")]
    public Task<bool> DebugStep(long threadId, string kind) => Guarded(() =>
    {
        var k = kind switch { "into" => StepKind.Into, "out" => StepKind.Out, _ => StepKind.Over };
        _debug.Step(threadId, k);
        return true;
    });
    [JsonRpcMethod("debug/threads")]
    public Task<ThreadsResult> DebugThreads() => Guarded(() => _debug.Threads());
    [JsonRpcMethod("debug/callStack")]
    public Task<CallStackResult> DebugCallStack(long threadId) => Guarded(() => _debug.CallStack(threadId));
    [JsonRpcMethod("debug/locals")]
    public Task<LocalsResult> DebugLocals(long threadId, int frameIndex) => Guarded(() => _debug.Locals(threadId, frameIndex));
    [JsonRpcMethod("debug/expandValue")]
    public Task<LocalsResult> DebugExpandValue(string handle) => Guarded(() => _debug.ExpandValue(handle));
    [JsonRpcMethod("debug/setBreakpoint")]
    public Task<Breakpoint> DebugSetBreakpoint(string nodeId, int line) => Guarded(() => _debug.SetBreakpoint(nodeId, line));
    [JsonRpcMethod("debug/clearBreakpoint")]
    public Task<bool> DebugClearBreakpoint(int id) => Guarded(() => _debug.ClearBreakpoint(id));

    // MCP control plane. Deliberately NOT wrapped in Guarded — these manage the HTTP host lifecycle, not the
    // Workspace; holding the workspace gate across Kestrel start/stop would be wrong. A dedicated async gate
    // serializes start against stop. The TOOLS the host exposes DO go through Guarded (they forward into the
    // guarded RpcApi methods via McpTools).
    [JsonRpcMethod("mcp/start")]
    public async Task<McpStartResult> McpStart(int port = 0)
    {
        await _mcpGate.WaitAsync();
        try
        {
            await _mcp.StartAsync(this, port);   // idempotent
            var cur = _mcp.Current;              // one atomic read — never a torn {ok:true, url:null}
            return cur is {} c
                ? new McpStartResult(true, c.Url, c.Token, McpTools.Catalog, null)
                : new McpStartResult(false, null, null, Array.Empty<McpToolInfo>(), "mcp: host stopped during start");
        }
        catch (Exception ex)
        {
            return new McpStartResult(false, null, null, Array.Empty<McpToolInfo>(), ex.Message);
        }
        finally { _mcpGate.Release(); }
    }

    [JsonRpcMethod("mcp/stop")]
    public async Task<bool> McpStop()
    {
        await _mcpGate.WaitAsync();
        try { bool was = _mcp.IsRunning; await _mcp.StopAsync(); return was; }
        finally { _mcpGate.Release(); }
    }

    [JsonRpcMethod("mcp/status")]
    public Task<McpStartResult> McpStatus()
    {
        var cur = _mcp.Current;   // one atomic read — no torn {ok:true, url:null}
        return Task.FromResult(cur is {} c
            ? new McpStartResult(true, c.Url, c.Token, McpTools.Catalog, null)
            : new McpStartResult(false, null, null, Array.Empty<McpToolInfo>(), null));
    }

    /// Called on engine shutdown (Program.cs) so the port closes cleanly.
    public Task ShutdownMcp() => _mcp.StopAsync();
}
