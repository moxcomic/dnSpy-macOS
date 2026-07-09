using StreamJsonRpc;

namespace DnSpyMac.Engine;

public sealed class RpcApi
{
    private readonly Workspace _ws;
    public RpcApi(Workspace ws) => _ws = ws;

    [JsonRpcMethod("health/ping")]
    public string Ping() => "ok";
}
