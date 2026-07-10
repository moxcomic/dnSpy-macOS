import Foundation

/// One node in the Variables tree. A class (reference identity) so its expansion state + lazily-fetched
/// children survive re-renders; identified by a stable UUID (the wire `handle` can be empty for the
/// array-overflow trailer and is only unique within a pause). The wire `LocalInfo` stays a value struct.
/// Plain (not @MainActor) — all its mutations happen inside the @MainActor VariablesStore, and SwiftUI
/// observes on the main actor, so it needs no isolation of its own.
final class VariableNode: ObservableObject, Identifiable {
    let id = UUID()
    let name: String
    let value: String
    let type: String
    let hasChildren: Bool
    let handle: String
    @Published var children: [VariableNode]? = nil   // nil = not yet loaded (or leaf)
    @Published var isExpanded = false
    @Published var isLoading = false

    init(_ i: LocalInfo) {
        name = i.name; value = i.value; type = i.type; hasChildren = i.hasChildren; handle = i.handle
    }
}

/// Drives the Variables tree for the selected paused frame. Rebuilt each pause (SDB values die on
/// resume). Reentrancy-safe: a generation token, bumped on every entry point and re-checked after each
/// await, drops a stale refresh/expand from a superseded pause instead of clobbering the current tree.
@MainActor
final class VariablesStore: ObservableObject {
    @Published var frames: [DebugFrame] = []       // for the frame picker
    @Published var selectedFrameIndex = 0
    @Published var roots: [VariableNode] = []
    private(set) var threadId: Int?
    private var generation = 0
    private let engine: EngineClient

    init(engine: EngineClient) { self.engine = engine }

    func refresh(threadId tid: Int) async {
        generation += 1; let g = generation
        threadId = tid
        let fs = await engine.debugCallStack(threadId: tid)
        if g != generation { return }
        frames = fs; selectedFrameIndex = 0
        let ls = await engine.locals(threadId: tid, frameIndex: 0)
        if g != generation { return }
        roots = ls.map(VariableNode.init)
    }

    func selectFrame(_ index: Int) async {
        guard let tid = threadId else { return }
        generation += 1; let g = generation
        selectedFrameIndex = index
        let ls = await engine.locals(threadId: tid, frameIndex: index)
        if g != generation { return }
        roots = ls.map(VariableNode.init)
    }

    func expand(_ node: VariableNode) async {
        guard node.children == nil, !node.isLoading else { return }
        node.isLoading = true
        let kids = await engine.expandValue(handle: node.handle)
        node.isLoading = false
        node.children = kids.map(VariableNode.init)
    }

    func clear() {
        generation += 1
        frames = []; roots = []; threadId = nil; selectedFrameIndex = 0
    }
}
