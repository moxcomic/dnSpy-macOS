import Foundation

@MainActor
final class CodeDocument: ObservableObject {
    @Published var text: String = ""
    @Published var loading = false
    /// 1-based line to scroll to for the currently selected member (nil = top).
    @Published var scrollTarget: Int?
    private let engine: EngineClient
    init(engine: EngineClient) { self.engine = engine }

    func show(nodeId: String?) async {
        guard let nodeId else { text = ""; scrollTarget = nil; return }
        loading = true
        let result = await engine.decompile(nodeId: nodeId, language: "csharp")
        text = result?.text ?? ""
        // The engine decompiles the whole declaring type and returns a member→line map;
        // find the line for the node that was actually selected.
        scrollTarget = result?.members.first(where: { $0.id == nodeId })?.line
        loading = false
    }
}
