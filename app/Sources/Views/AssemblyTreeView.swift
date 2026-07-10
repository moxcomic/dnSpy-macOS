import SwiftUI

struct AssemblyTreeView: View {
    @ObservedObject var store: TreeStore
    @Binding var selection: String?
    var onAnalyze: (TreeNode) -> Void

    var body: some View {
        List(selection: $selection) {
            ForEach(store.roots) { root in
                TreeRow(item: root, store: store, onAnalyze: onAnalyze)
            }
        }
    }
}

private struct TreeRow: View {
    @ObservedObject var item: TreeStore.Item
    let store: TreeStore
    var onAnalyze: (TreeNode) -> Void

    var body: some View {
        Group {
            if item.node.hasChildren {
                DisclosureGroup(isExpanded: Binding(
                    get: { item.expanded },
                    set: { item.expanded = $0; if $0 { Task { await store.expand(item) } } }
                )) {
                    if let children = item.children {
                        ForEach(children) { TreeRow(item: $0, store: store, onAnalyze: onAnalyze) }
                    } else {
                        ProgressView().controlSize(.small)
                    }
                } label: { label }
            } else {
                label.tag(item.node.id)
            }
        }
    }

    private var label: some View {
        Label {
            Text(item.node.label)
        } icon: {
            Image(systemName: icon).foregroundStyle(color)
        }
        .tag(item.node.id)
        .contextMenu { if isAnalyzable { Button("Analyze") { onAnalyze(item.node) } } }
    }

    private var isAnalyzable: Bool {
        ["type", "method", "field", "property", "event"].contains(item.node.kind)
    }

    private var icon: String {
        switch item.node.kind {
        case "assembly": return "shippingbox.fill"
        case "namespace": return "curlybraces"
        case "type": return "c.square.fill"
        case "method": return "m.square.fill"
        case "field": return "f.square.fill"
        case "property": return "p.square.fill"
        case "event": return "e.square.fill"
        case "resfolder": return "folder.fill"
        case "resource": return "doc.fill"
        default: return "questionmark.square"
        }
    }
    private var color: Color {
        switch item.node.kind {
        case "type": return .teal
        case "method": return .purple
        case "field": return .cyan
        case "property": return .green
        case "assembly": return .yellow
        case "resfolder", "resource": return .gray
        default: return .secondary
        }
    }
}
