import Foundation

@MainActor
final class CodeDocument: ObservableObject {
    @Published var result: DecompileResult?
    @Published var loading = false
    @Published var scrollTarget: Int?
    private let engine: EngineClient
    init(engine: EngineClient) { self.engine = engine }
    var text: String { result?.text ?? "" }

    func show(nodeId: String?) async {
        guard let nodeId else { result = nil; scrollTarget = nil; return }
        loading = true
        let r = await engine.decompile(nodeId: nodeId, language: "csharp")
        result = r
        scrollTarget = r?.members.first(where: { $0.id == nodeId })?.line
        loading = false
    }
}
