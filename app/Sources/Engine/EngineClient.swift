import Foundation

@MainActor
final class EngineClient: ObservableObject {
    enum State: Equatable { case idle, connecting, connected, failed(String) }
    @Published var state: State = .idle
    @Published var assemblies: [AssemblyRef] = []

    static let shared = EngineClient()

    private var process: Process?
    private var conn: JSONRPCConnection?

    /// Resolves the engine binary. In a packaged .app it lives in Resources/engine; in dev, in engine/publish.
    private func engineURL() -> URL? {
        if let bundled = Bundle.main.resourceURL?
            .appendingPathComponent("engine/dnSpyMac.Engine"), FileManager.default.isExecutableFile(atPath: bundled.path) {
            return bundled
        }
        // dev fallback: <repo>/engine/publish/dnSpyMac.Engine relative to the built product
        let dev = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("engine/publish/dnSpyMac.Engine")
        return FileManager.default.isExecutableFile(atPath: dev.path) ? dev : nil
    }

    func start() async {
        state = .connecting
        guard let url = engineURL() else { state = .failed("engine binary not found"); return }
        let proc = Process()
        proc.executableURL = url
        let toEngine = Pipe(); let fromEngine = Pipe()
        proc.standardInput = toEngine
        proc.standardOutput = fromEngine
        do {
            try proc.run()
        } catch {
            state = .failed("failed to launch engine: \(error.localizedDescription)"); return
        }
        self.process = proc
        let c = JSONRPCConnection(input: toEngine.fileHandleForWriting, output: fromEngine.fileHandleForReading)
        self.conn = c
        do {
            let pong = try await c.invoke("health/ping", as: String.self)
            state = pong == "ok" ? .connected : .failed("unexpected ping: \(pong)")
        } catch {
            state = .failed(error.localizedDescription)
        }
    }

    func load(paths: [String]) async {
        guard let c = conn else { return }
        do {
            let result = try await c.invoke("workspace/load", params: [paths], as: LoadResult.self)
            assemblies = result.assemblies
        } catch { state = .failed(error.localizedDescription) }
    }

    func children(of nodeId: String) async -> [TreeNode] {
        guard let c = conn else { return [] }
        return (try? await c.invoke("tree/children", params: [nodeId], as: ChildrenResult.self))?.nodes ?? []
    }

    func decompile(nodeId: String, language: String = "csharp") async -> DecompileResult? {
        guard let c = conn else { return nil }
        return try? await c.invoke("decompile", params: [nodeId, language], as: DecompileResult.self)
    }

    func search(query: String, kinds: [String]? = nil, limit: Int = 100) async -> [SearchResult] {
        guard let c = conn, !query.isEmpty else { return [] }
        let kindsParam: Any = kinds ?? NSNull()
        return (try? await c.invoke("search", params: [query, kindsParam, limit], as: SearchResponse.self))?.results ?? []
    }

    /// Returns nil when the RPC fails (vs. an empty array for a genuine no-results answer), so the
    /// analyzer can show an error and allow retry instead of caching a false "no results".
    func analyze(nodeId: String, relation: String) async -> [AnalyzeResult]? {
        guard let c = conn else { return nil }
        return (try? await c.invoke("analyze", params: [nodeId, relation], as: AnalyzeResponse.self))?.results
    }

    func inspect(nodeId: String) async -> InspectResult? {
        guard let c = conn else { return nil }
        return try? await c.invoke("inspect", params: [nodeId], as: InspectResult.self)
    }

    func resource(nodeId: String) async -> ResourceResult? {
        guard let c = conn else { return nil }
        return try? await c.invoke("resource", params: [nodeId], as: ResourceResult.self)
    }

    /// Returns a byte slice + the total size, or nil on RPC/decoding failure.
    func bytes(nodeId: String, offset: Int, length: Int) async -> (data: Data, total: Int)? {
        guard let c = conn else { return nil }
        guard let r = try? await c.invoke("bytes", params: [nodeId, offset, length], as: BytesResult.self),
              let d = Data(base64Encoded: r.base64) else { return nil }
        return (d, r.totalSize)
    }

    func attach(host: String, port: Int) async -> AttachResult? {
        guard let c = conn else { return nil }
        return try? await c.invoke("debug/attach", params: [host, port], as: AttachResult.self)
    }
    func launch(path: String, targetKind: String) async -> AttachResult? {
        guard let c = conn else { return nil }
        return try? await c.invoke("debug/launch", params: [path, targetKind], as: AttachResult.self)
    }
    func detach() async { _ = try? await conn?.invoke("debug/detach", params: [], as: Bool.self) }
    func pause() async { _ = try? await conn?.invoke("debug/pause", params: [], as: Bool.self) }
    func resume() async { _ = try? await conn?.invoke("debug/resume", params: [], as: Bool.self) }

    func step(threadId: Int, kind: String) async -> Bool {
        (try? await conn?.invoke("debug/step", params: [threadId, kind], as: Bool.self)) ?? false
    }

    func debugThreads() async -> [DebugThread] {
        guard let c = conn else { return [] }
        return (try? await c.invoke("debug/threads", params: [], as: ThreadsResult.self))?.threads ?? []
    }
    func debugCallStack(threadId: Int) async -> [DebugFrame] {
        guard let c = conn else { return [] }
        return (try? await c.invoke("debug/callStack", params: [threadId], as: CallStackResult.self))?.frames ?? []
    }
    func locals(threadId: Int, frameIndex: Int) async -> [LocalInfo] {
        guard let c = conn else { return [] }
        return (try? await c.invoke("debug/locals", params: [threadId, frameIndex], as: LocalsResult.self))?.locals ?? []
    }
    func expandValue(handle: String) async -> [LocalInfo] {
        guard let c = conn else { return [] }
        return (try? await c.invoke("debug/expandValue", params: [handle], as: LocalsResult.self))?.locals ?? []
    }

    func setBreakpoint(nodeId: String, line: Int) async -> Breakpoint? {
        guard let c = conn else { return nil }
        return try? await c.invoke("debug/setBreakpoint", params: [nodeId, line], as: Breakpoint.self)
    }
    func clearBreakpoint(id: Int) async -> Bool {
        (try? await conn?.invoke("debug/clearBreakpoint", params: [id], as: Bool.self)) ?? false
    }

    /// Subscribe to engine→app debug/state notifications.
    func onDebugState(_ handler: @escaping @Sendable (DebugStateEvent) -> Void) async {
        await conn?.register("debug/state") { msg in
            let raw: Any? = (msg["params"] as? [Any])?.first ?? msg["params"]
            if let raw, let data = try? JSONSerialization.data(withJSONObject: raw),
               let ev = try? JSONDecoder().decode(DebugStateEvent.self, from: data) { handler(ev) }
        }
    }

    /// Subscribe to engine→app debug/breakpoint notifications (async bound-state/line updates).
    func onDebugBreakpoint(_ handler: @escaping @Sendable (BreakpointEvent) -> Void) async {
        await conn?.register("debug/breakpoint") { msg in
            let raw: Any? = (msg["params"] as? [Any])?.first ?? msg["params"]
            if let raw, let data = try? JSONSerialization.data(withJSONObject: raw),
               let ev = try? JSONDecoder().decode(BreakpointEvent.self, from: data) { handler(ev) }
        }
    }

    func mcpStart(port: Int = 0) async -> McpStartResult? {
        guard let c = conn else { return nil }
        return try? await c.invoke("mcp/start", params: [port], as: McpStartResult.self)
    }
    func mcpStop() async -> Bool {
        (try? await conn?.invoke("mcp/stop", params: [], as: Bool.self)) ?? false
    }
    func mcpStatus() async -> McpStartResult? {
        guard let c = conn else { return nil }
        return try? await c.invoke("mcp/status", params: [], as: McpStartResult.self)
    }
}
