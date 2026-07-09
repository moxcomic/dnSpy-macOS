import SwiftUI

struct AssemblyTreeView: View {
    @ObservedObject var store: TreeStore
    @Binding var selection: String?

    var body: some View {
        List(selection: $selection) {
            ForEach(store.roots) { root in
                TreeRow(item: root, store: store)
            }
        }
    }
}

private struct TreeRow: View {
    @ObservedObject var item: TreeStore.Item
    let store: TreeStore
    @State private var expanded = false

    var body: some View {
        Group {
            if item.node.hasChildren {
                DisclosureGroup(isExpanded: $expanded) {
                    if let children = item.children {
                        ForEach(children) { TreeRow(item: $0, store: store) }
                    } else {
                        ProgressView().controlSize(.small)
                    }
                } label: { label }
                .onChange(of: expanded) { _, now in
                    if now { Task { await store.expand(item) } }
                }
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
        default: return .secondary
        }
    }
}
