using DnSpyMac.Engine.Protocol;
using StreamJsonRpc;

namespace DnSpyMac.Engine;

public sealed class RpcApi
{
    private readonly Workspace _ws;
    private readonly TreeService _tree;
    public RpcApi(Workspace ws) { _ws = ws; _tree = new TreeService(ws); }

    [JsonRpcMethod("health/ping")]
    public string Ping() => "ok";

    [JsonRpcMethod("workspace/load")]
    public LoadResult Load(string[] paths) => _tree.Load(paths);

    [JsonRpcMethod("tree/children")]
    public ChildrenResult Children(string nodeId) => _tree.Children(nodeId);
}
