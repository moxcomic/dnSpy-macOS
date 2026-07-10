import Foundation

/// Loads the metadata inspector for the current selection.
@MainActor
final class InspectorStore: ObservableObject {
    @Published var result: InspectResult?
    private let engine: EngineClient
    private var token = 0
    init(engine: EngineClient) { self.engine = engine }

    func load(_ nodeId: String?) {
        token &+= 1
        let mine = token
        guard let nodeId else { result = nil; return }
        Task {
            let r = await engine.inspect(nodeId: nodeId)
            if mine == token { result = r }   // ignore a superseded load
        }
    }
}
