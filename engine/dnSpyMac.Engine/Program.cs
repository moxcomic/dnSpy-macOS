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
await rpc.Completion;
