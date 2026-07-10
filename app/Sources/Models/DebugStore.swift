import Foundation

@MainActor
final class DebugStore: ObservableObject {
    @Published var state: DebugState = .disconnected
    @Published var threads: [DebugThread] = []
    @Published var callStack: [DebugFrame] = []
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
            Task {
                let t = await engine.debugThreads(); let cs = await engine.debugCallStack(threadId: tid)
                if state == .paused { threads = t; callStack = cs }   // ignore if we resumed meanwhile
            }
        case .running, .disconnected, .exited:
            threads = []; callStack = []
        case .connecting:
            break
        }
    }

    func attach() async {
        attachError = nil
        let r = await engine.attach(host: host, port: Int(port) ?? 0)
        if let r, !r.ok { attachError = r.error ?? "attach failed" }
    }
    func detach() async { await engine.detach() }
    func pause() async { await engine.pause() }
    func resume() async { await engine.resume() }
}
