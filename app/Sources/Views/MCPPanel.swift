import SwiftUI
import AppKit   // NSPasteboard

/// The MCP control popover: start/stop the integrated server and, when running, show everything the user hands to
/// their agent — the URL, ready-to-paste connect commands, the tool catalog, and a usage prompt. The three string
/// composers are static + pure so they are unit-testable (a later task).
struct MCPPanel: View {
    @ObservedObject var store: MCPStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("MCP Server").font(.headline)
                Spacer()
                switch store.state {
                case .running: Button("Stop") { store.stop() }
                case .starting: ProgressView().controlSize(.small)
                default: Button("Start") { store.start() }
                }
            }
            switch store.state {
            case .running(let url, let token, let tools):
                copyRow("Endpoint", url)
                copyRow("Claude Code", MCPPanel.claudeCommand(url: url, token: token))
                copyRow("Codex config", MCPPanel.codexConfig(url: url, token: token))
                copyRow("Usage prompt", MCPPanel.usagePrompt(url: url))
                Divider()
                Text("Tools (\(tools.count))").font(.subheadline).bold()
                ScrollView {
                    VStack(alignment: .leading, spacing: 4) {
                        ForEach(tools) { t in
                            VStack(alignment: .leading, spacing: 1) {
                                Text(t.name).font(.system(.callout, design: .monospaced))
                                Text(t.description).font(.caption).foregroundStyle(.secondary)
                            }
                        }
                    }
                }.frame(maxHeight: 200)
            case .failed(let msg):
                Text(msg).foregroundStyle(.red).font(.callout)
            case .starting:
                Text("Starting…").foregroundStyle(.secondary)
            case .stopped:
                Text("The server is off. Start it to expose dnSpy to a Claude or Codex agent on a local port.")
                    .font(.callout).foregroundStyle(.secondary)
            }
        }
        .padding(16)
        .frame(width: 460)
    }

    private func copyRow(_ label: String, _ value: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            HStack {
                Text(label).font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(value, forType: .string)
                } label: { Image(systemName: "doc.on.doc") }.buttonStyle(.borderless)
            }
            Text(value).font(.system(.caption, design: .monospaced)).textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - Pure composers (unit-tested later)

    static func claudeCommand(url: String, token: String) -> String {
        "claude mcp add --transport http dnspy \(url) --header \"Authorization: Bearer \(token)\""
    }

    static func codexConfig(url: String, token: String) -> String {
        """
        [mcp_servers.dnspy]
        url = "\(url)"
        http_headers = { Authorization = "Bearer \(token)" }
        """
    }

    static func usagePrompt(url: String) -> String {
        """
        You are connected to dnSpy-macOS via MCP at \(url). It exposes the .NET assemblies currently open in dnSpy \
        for decompilation, search, analysis, and debugging. Node IDs use the scheme asm:<i> / ns:… / type:… / \
        member:…; list a node's children with tree_children, or find things with search. Typical workflow: search \
        a type or method → decompile it (language "csharp" or "il") → analyze (relation "usedBy"/"uses") to trace \
        call relationships → inspect for metadata. To debug: debug_launch(path, targetKind "mono"|"coreclr") or \
        debug_attach(host, port), debug_setBreakpoint(nodeId, line), then poll debug_threads / debug_callStack / \
        debug_locals. All tools act on the live dnSpy session, so changes show up in the app.
        """
    }
}
