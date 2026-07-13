using System.ComponentModel;
using ModelContextProtocol.Server;

namespace DnSpyMac.Engine;

/// The MCP tool surface — each tool forwards 1:1 into the shared RpcApi (already serialized by RpcApi.Guarded),
/// so an agent operates on the LIVE workspace + debug session. A later task fills in the full set; this stub
/// carries only health_ping. The static Catalog is the source of truth the control RPCs return to the app; keep
/// it in lockstep with the [McpServerTool] methods (a later round-trip test asserts they match).
[McpServerToolType]
public sealed class McpTools
{
    private readonly RpcApi _api;
    public McpTools(RpcApi api) => _api = api;

    [McpServerTool(Name = "health_ping"), Description("Liveness check; returns \"ok\".")]
    public string HealthPing() => _api.Ping();

    public static DnSpyMac.Engine.Protocol.McpToolInfo[] Catalog { get; } =
    [
        new("health_ping", "Liveness check; returns \"ok\"."),
    ];
}
