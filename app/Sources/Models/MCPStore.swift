import Foundation

/// Drives the integrated MCP server from the app: start/stop over the stdio RPC, and hold the running url/token/
/// tools for the panel. `state(from:)` is a pure decision function so it is unit-testable without an engine.
@MainActor
final class MCPStore: ObservableObject {
    enum State: Equatable {
        case stopped
        case starting
        case running(url: String, token: String, tools: [McpToolInfo])
        case failed(String)
    }

    @Published var state: State = .stopped
    private let engine: EngineClient
    init(engine: EngineClient) { self.engine = engine }

    /// Reflect the engine's current MCP state (call on connect, so the panel is correct if it was already up).
    func refresh() async {
        guard let r = await engine.mcpStatus() else { return }
        state = Self.state(from: r)
    }

    func start() {
        state = .starting
        Task {
            guard let r = await engine.mcpStart() else { state = .failed("engine not connected"); return }
            state = Self.state(from: r)
        }
    }

    func stop() {
        Task { _ = await engine.mcpStop(); state = .stopped }
    }

    /// Pure: map a wire result to a UI state. ok+url+token → running; error → failed; otherwise → stopped.
    static func state(from r: McpStartResult) -> State {
        if r.ok, let url = r.url, let token = r.token {
            return .running(url: url, token: token, tools: r.tools)
        }
        if let e = r.error { return .failed(e) }
        return .stopped
    }
}
