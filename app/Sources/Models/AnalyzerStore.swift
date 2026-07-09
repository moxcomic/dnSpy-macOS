import Foundation
import CoreGraphics

/// One node in the analyzer hierarchy. The tree alternates member → relation → member …:
///  - a `.member` node's children are its relation branches (built eagerly at creation)
///  - a `.relation` node's children are the analyze results (fetched lazily on first expand)
@MainActor
final class AnalyzerNode: Identifiable, ObservableObject {
    enum Role { case member, relation }
    let id = UUID()
    let role: Role
    let label: String
    let context: String            // "" for relation rows
    let memberKind: String?        // member: method/field/type/property/event
    let memberNodeId: String?      // member: its own nodeId; relation: the parent member's nodeId (analyze target)
    let relation: String?          // relation: "usedBy"/"uses"
    @Published var children: [AnalyzerNode]?   // nil = expandable, not yet loaded
    @Published var expanded = false
    @Published var isLoading = false
    @Published var errorText: String?

    private init(role: Role, label: String, context: String, memberKind: String?,
                 memberNodeId: String?, relation: String?, children: [AnalyzerNode]?) {
        self.role = role; self.label = label; self.context = context
        self.memberKind = memberKind; self.memberNodeId = memberNodeId
        self.relation = relation; self.children = children
    }

    /// A member node with its relation branches. Fields get Used By only (a field calls nothing).
    static func member(nodeId: String, kind: String, label: String, context: String) -> AnalyzerNode {
        var branches = [relationNode("usedBy", of: nodeId, label: "Used By")]
        if kind != "field" { branches.append(relationNode("uses", of: nodeId, label: "Uses")) }
        return AnalyzerNode(role: .member, label: label, context: context, memberKind: kind,
                            memberNodeId: nodeId, relation: nil, children: branches)
    }

    private static func relationNode(_ relation: String, of memberNodeId: String, label: String) -> AnalyzerNode {
        AnalyzerNode(role: .relation, label: label, context: "", memberKind: nil,
                     memberNodeId: memberNodeId, relation: relation, children: nil)
    }
}

/// Owns the bottom analyzer panel: the analyzed roots + lazy expansion via the engine.
@MainActor
final class AnalyzerStore: ObservableObject {
    @Published var roots: [AnalyzerNode] = []
    @Published var isPresented = false
    @Published var panelHeight: CGFloat = 240

    private let engine: EngineClient
    init(engine: EngineClient) { self.engine = engine }

    /// Add a member as a new analyzed root and reveal the panel.
    func analyze(nodeId: String, label: String, kind: String) {
        let root = AnalyzerNode.member(nodeId: nodeId, kind: kind, label: label, context: "")
        root.expanded = true                       // show its Used By / Uses branches immediately
        roots.append(root)
        isPresented = true
    }

    /// Toggle a node; a relation node lazily fetches its results on first expand.
    func toggleExpand(_ node: AnalyzerNode) {
        node.expanded.toggle()
        guard node.expanded, node.role == .relation, node.children == nil, !node.isLoading,
              let target = node.memberNodeId, let relation = node.relation else { return }
        node.isLoading = true
        node.errorText = nil
        Task {
            if let results = await engine.analyze(nodeId: target, relation: relation) {
                node.children = results.map {
                    AnalyzerNode.member(nodeId: $0.nodeId, kind: $0.kind, label: $0.label, context: $0.context)
                }
            } else {
                // RPC failed — leave children == nil so collapsing and re-expanding retries.
                node.errorText = "Analysis failed — collapse and expand to retry"
            }
            node.isLoading = false
        }
    }

    func removeRoot(_ node: AnalyzerNode) { roots.removeAll { $0.id == node.id } }
    func clear() { roots.removeAll(); isPresented = false }
}
