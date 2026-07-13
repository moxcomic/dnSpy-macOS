using DnSpyMac.Engine;
using Newtonsoft.Json.Serialization;
using StreamJsonRpc;

// stdout = messages to the app; stdin = messages from the app.
// camelCase JSON so PascalCase C# records match the Swift app's lowerCamelCase Codable structs.
var ws = new Workspace();
var api = new RpcApi(ws);
var formatter = new JsonMessageFormatter();
formatter.JsonSerializer.ContractResolver = new CamelCasePropertyNamesContractResolver();
var handler = new HeaderDelimitedMessageHandler(
    Console.OpenStandardOutput(),
    Console.OpenStandardInput(),
    formatter);
var rpc = new JsonRpc(handler);
rpc.AddLocalRpcTarget(api);
api.SetDebugNotify((method, arg) => rpc.NotifyAsync(method, arg));
rpc.StartListening();
// The MCP host (if the app started one via mcp/start) is torn down here on engine exit. Normal teardown is
// stdin-EOF: when the app closes the pipe, rpc.Completion completes and this finally runs. KNOWN LIMITATION
// (documented, not fixed this slice): the ASP.NET host installs a SIGTERM handler, so if the engine is SIGTERMed
// WHILE the MCP host is running it won't exit on that signal (needs SIGKILL); the app uses stdin-EOF teardown,
// not SIGTERM, so this doesn't bite in normal operation.
try { await rpc.Completion; }
finally { await api.ShutdownMcp(); }
