import Foundation

@MainActor
final class CodeDocument: ObservableObject {
    @Published var text: String = ""
    @Published var loading = false
    private let engine: EngineClient
    init(engine: EngineClient) { self.engine = engine }

    func show(nodeId: String?) async {
        guard let nodeId else { text = ""; return }
        loading = true
        text = await engine.decompile(nodeId: nodeId, language: "csharp")
        loading = false
    }
}
