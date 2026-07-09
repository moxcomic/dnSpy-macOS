using DnSpyMac.Engine.Protocol;
using StreamJsonRpc;

namespace DnSpyMac.Engine;

public sealed class RpcApi
{
    private readonly Workspace _ws;
    private readonly TreeService _tree;
    private readonly DecompileService _decompile;
    public RpcApi(Workspace ws)
    {
        _ws = ws;
        _tree = new TreeService(ws);
        _decompile = new DecompileService(ws);
    }

    [JsonRpcMethod("health/ping")]
    public string Ping() => "ok";

    [JsonRpcMethod("workspace/load")]
    public LoadResult Load(string[] paths) => _tree.Load(paths);

    [JsonRpcMethod("tree/children")]
    public ChildrenResult Children(string nodeId) => _tree.Children(nodeId);

    [JsonRpcMethod("decompile")]
    public DecompileResult Decompile(string nodeId, string language) => _decompile.Decompile(nodeId, language);
}
