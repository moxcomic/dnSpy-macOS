import Foundation

/// The paused location that drives the source highlight + auto-navigate.
struct ExecutionLocation: Equatable { let nodeId: String; let line: Int }

@MainActor
final class DebugStore: ObservableObject {
    @Published var state: DebugState = .disconnected
    @Published var threads: [DebugThread] = []
    @Published var callStack: [DebugFrame] = []
    @Published var currentExecution: ExecutionLocation?
    /// The thread that owns the current pause — the step buttons act on it. Non-published: the buttons
    /// gate on `state`, not this.
    private(set) var pausedThreadId: Int?
    @Published var attachError: String?
    @Published var host = "127.0.0.1"
    @Published var port = "56000"

    private let engine: EngineClient
    private var subscribed = false
    init(engine: EngineClient) { self.engine = engine }

    func subscribe() async {
        guard !subscribed else { return }
        subscribed = true
        await engine.onDebugState { [weak self] ev in
            Task { @MainActor in self?.apply(ev) }
        }
    }

    private func apply(_ ev: DebugStateEvent) {
        state = ev.state
        switch ev.state {
        case .paused:
            let tid = ev.threadId ?? 1
            pausedThreadId = tid
            Task {
                let t = await engine.debugThreads(); let cs = await engine.debugCallStack(threadId: tid)
                if state == .paused {                                  // ignore if we resumed meanwhile
                    threads = t; callStack = cs
                    if let top = cs.first, let nid = top.nodeId {
                        currentExecution = ExecutionLocation(nodeId: nid, line: top.line)
                    } else {
                        currentExecution = nil   // unmapped/empty top frame → no stale highlight (matters on paused→paused, e.g. Step)
                    }
                }
            }
        case .running, .disconnected, .exited:
            threads = []; callStack = []; currentExecution = nil; pausedThreadId = nil
        case .connecting:
            break
        }
    }

    func attach() async {
        attachError = nil
        let r = await engine.attach(host: host, port: Int(port) ?? 0)
        if let r, !r.ok { attachError = r.error ?? "attach failed" }
    }
    func launch(path: String, targetKind: String) async {
        attachError = nil
        let r = await engine.launch(path: path, targetKind: targetKind)
        if let r, !r.ok { attachError = r.error ?? "launch failed" }
    }
    func detach() async { await engine.detach() }
    func pause() async { await engine.pause() }
    func resume() async { await engine.resume() }
    func step(_ kind: String) async {
        guard let tid = pausedThreadId else { return }
        _ = await engine.step(threadId: tid, kind: kind)
    }
}
