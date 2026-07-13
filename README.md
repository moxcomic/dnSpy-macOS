# dnSpy-macOS

A native macOS reimagining of [dnSpy](https://github.com/dnSpy/dnSpy) — browse, decompile, search,
analyze, and **debug** .NET assemblies from a SwiftUI app, with an **integrated MCP server** so a
Claude or Codex agent can drive the live session.

> Not affiliated with the original dnSpy project. This is an independent macOS port built on the same
> foundation libraries; see **Acknowledgements** below.

## Architecture

A SwiftUI front end (macOS 26 "Liquid Glass") talks to a headless **.NET 10 engine** sidecar over
Content-Length-framed **JSON-RPC on stdio** (StreamJsonRpc). The engine does the heavy lifting with
[dnlib](https://github.com/0xd4d/dnlib) and
[ICSharpCode.Decompiler](https://github.com/icsharpcode/ILSpy); the app renders it.

```
SwiftUI app  ──stdio JSON-RPC──►  .NET engine (RpcApi)  ──►  dnlib · ICSharpCode.Decompiler · debuggers
   MCP button ──HTTP(loopback)──►  MCP server (same RpcApi)  ◄── Claude / Codex agent
```

## Features

- **Decompile** to C# or IL, with engine-accurate syntax coloring and ⌘-click reference navigation.
- **Search** (⌘⇧O palette / ⌘⇧F sidebar) and **Analyze** (call hierarchy: Used By / Uses).
- **Inspector** (metadata) + **resource/text/image/hex** viewers.
- **Debugging** on two backends behind one abstraction:
  - **Mono / Unity** via the Soft-Debugger (SDB).
  - **CoreCLR / .NET** via [netcoredbg](https://github.com/Samsung/netcoredbg) over the Debug Adapter Protocol.
  - Launch or attach, breakpoints, stepping (into/over/out), call stack, and a locals/Variables tree.
  - Hardened so an unresponsive target degrades gracefully instead of freezing the engine.
- **Integrated MCP server** — click **MCP**, start it, and connect your agent. It exposes the engine's
  capabilities 1:1 as MCP tools (`decompile`, `search`, `analyze`, `inspect`, the `debug_*` family, …)
  over a **loopback-only, token-gated** HTTP port, operating on the assemblies you currently have open.

## Building

Requirements: macOS (Apple silicon), the **.NET 10 SDK**, [`xcodegen`](https://github.com/yonaskolb/XcodeGen),
Xcode, and (for the debuggers) `mono` / the fetched `netcoredbg`.

```sh
scripts/build-fixtures.sh       # build the test-fixture assemblies
scripts/get-netcoredbg.sh       # fetch the CoreCLR debug adapter (osx-arm64, gitignored)
scripts/build-engine.sh         # publish the .NET engine to engine/publish/
scripts/build.sh                # build + package the app → dist/dnSpy.app
```

Tests: `dotnet test engine/dnSpyMac.Engine.Tests` (engine) and, after `cd app && xcodegen generate`,
`xcodebuild test -project dnSpy.xcodeproj -scheme dnSpy -destination 'platform=macOS'` (app).

## Acknowledgements

This project stands on the shoulders of:

- **[dnSpy](https://github.com/dnSpy/dnSpy)** (GPLv3) — the original .NET debugger/assembly editor this port reimagines.
- **[dnlib](https://github.com/0xd4d/dnlib)** (MIT) — metadata reading/writing.
- **[ICSharpCode.Decompiler / ILSpy](https://github.com/icsharpcode/ILSpy)** (MIT) — the decompiler.
- **[Mono.Debugger.Soft](https://github.com/mono/mono)** (MIT) — the Mono Soft-Debugger client, vendored under
  `engine/vendor/Mono.Debugger.Soft/` (see its `NOTICE.md` for the local patches).
- **[netcoredbg](https://github.com/Samsung/netcoredbg)** (MIT) — the CoreCLR debug adapter (fetched at build time).
- **[ModelContextProtocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)** (MIT) — the MCP host.

## License

Released under the [MIT License](LICENSE).
