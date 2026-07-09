import Foundation

@MainActor
final class NavigationHistory: ObservableObject {
    @Published private(set) var canBack = false
    @Published private(set) var canForward = false
    private var back: [String] = []
    private var forward: [String] = []
    private var current: String?

    func visit(_ nodeId: String) {
        guard nodeId != current else { return }
        if let c = current { back.append(c) }
        current = nodeId; forward.removeAll(); refresh()
    }
    func goBack() -> String? {
        guard let prev = back.popLast() else { return nil }
        if let c = current { forward.append(c) }
        current = prev; refresh(); return prev
    }
    func goForward() -> String? {
        guard let next = forward.popLast() else { return nil }
        if let c = current { back.append(c) }
        current = next; refresh(); return next
    }
    private func refresh() { canBack = !back.isEmpty; canForward = !forward.isEmpty }
}
