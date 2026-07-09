using DnSpyMac.Engine;
using StreamJsonRpc;

// stdout = messages to the app; stdin = messages from the app.
// JsonRpc.Attach defaults to Content-Length framing (HeaderDelimitedMessageHandler).
var ws = new Workspace();
var api = new RpcApi(ws);
var rpc = JsonRpc.Attach(
    Console.OpenStandardOutput(),
    Console.OpenStandardInput(),
    api);
await rpc.Completion;
