import Foundation

@MainActor
final class CodeDocument: ObservableObject {
    @Published var result: DecompileResult?
    @Published var loading = false
    @Published var scrollTarget: Int?
    @Published var language = "csharp"
    private var currentNodeId: String?
    private let engine: EngineClient
    init(engine: EngineClient) { self.engine = engine }
    var text: String { result?.text ?? "" }

    func show(nodeId: String?) async {
        currentNodeId = nodeId
        guard let nodeId else { result = nil; scrollTarget = nil; return }
        loading = true
        let r = await engine.decompile(nodeId: nodeId, language: language)
        result = r
        scrollTarget = r?.members.first(where: { $0.id == nodeId })?.line
        loading = false
    }

    func setLanguage(_ lang: String) async {
        guard lang != language else { return }
        language = lang
        await show(nodeId: currentNodeId)
    }
}
