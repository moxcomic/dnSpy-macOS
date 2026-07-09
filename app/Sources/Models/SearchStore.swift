import Foundation

/// Debounced search state shared by the quick-open palette and the sidebar Search mode.
@MainActor
final class SearchStore: ObservableObject {
    @Published var query = "" { didSet { schedule() } }
    @Published var kinds: Set<String> = []   // empty = all
    @Published private(set) var results: [SearchResult] = []
    private let engine: EngineClient
    private var debounce: Task<Void, Never>?
    init(engine: EngineClient) { self.engine = engine }

    func rerun() { schedule() }

    private func schedule() {
        debounce?.cancel()
        let q = query
        let k = kinds.isEmpty ? nil : Array(kinds)
        guard !q.isEmpty else { results = []; return }
        debounce = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 150_000_000)
            if Task.isCancelled { return }
            let r = await self?.engine.search(query: q, kinds: k, limit: 100) ?? []
            if !Task.isCancelled { self?.results = r }
        }
    }
}
