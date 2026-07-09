import Foundation

@MainActor
final class TreeStore: ObservableObject {
    final class Item: Identifiable, ObservableObject {
        let node: TreeNode
        var id: String { node.id }
        @Published var children: [Item]?   // nil = not loaded yet
        @Published var expanded = false    // hoisted from the view so it survives mode switches
        init(_ node: TreeNode) { self.node = node }
    }

    @Published var roots: [Item] = []
    private let engine: EngineClient
    init(engine: EngineClient) { self.engine = engine }

    func setRoots(_ assemblies: [AssemblyRef]) {
        roots = assemblies.map { Item(TreeNode(id: $0.id, kind: "assembly", label: $0.name, hasChildren: true)) }
    }

    func expand(_ item: Item) async {
        guard item.children == nil, item.node.hasChildren else { return }
        let kids = await engine.children(of: item.node.id)
        item.children = kids.map(Item.init)
        objectWillChange.send()
    }

    /// Find a loaded tree item by node id (searches only already-expanded branches).
    func find(_ id: String) -> Item? {
        func search(_ items: [Item]) -> Item? {
            for it in items {
                if it.id == id { return it }
                if let kids = it.children, let hit = search(kids) { return hit }
            }
            return nil
        }
        return search(roots)
    }
}
