import SwiftUI

/// Bottom drawer showing the used-by/uses call hierarchy. Member leaves navigate via `onNavigate`.
struct AnalyzerPanel: View {
    @ObservedObject var store: AnalyzerStore
    var onNavigate: (String) -> Void

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Image(systemName: "point.3.filled.connected.trianglepath.dotted")
                Text("Analyzer").font(.headline)
                Spacer()
                Button { store.clear() } label: { Image(systemName: "trash") }
                    .buttonStyle(.borderless).help("Clear")
                Button { store.isPresented = false } label: { Image(systemName: "xmark") }
                    .buttonStyle(.borderless).help("Close")
            }
            .padding(.horizontal, 10).padding(.vertical, 6)
            Divider()
            List {
                ForEach(store.roots) { root in
                    AnalyzerRow(node: root, store: store, onNavigate: onNavigate)
                }
            }
            .listStyle(.sidebar)
        }
        .frame(maxWidth: .infinity)
    }
}

private struct AnalyzerRow: View {
    @ObservedObject var node: AnalyzerNode
    let store: AnalyzerStore
    var onNavigate: (String) -> Void

    var body: some View {
        if node.role == .relation {
            DisclosureGroup(isExpanded: Binding(get: { node.expanded }, set: { _ in store.toggleExpand(node) })) {
                if let children = node.children {
                    if children.isEmpty {
                        Text("No results").foregroundStyle(.secondary).font(.caption)
                    } else {
                        ForEach(children) { AnalyzerRow(node: $0, store: store, onNavigate: onNavigate) }
                    }
                } else if node.isLoading {
                    ProgressView().controlSize(.small)
                } else if let err = node.errorText {
                    Text(err).foregroundStyle(.red).font(.caption)
                }
            } label: { relationLabel }
        } else {
            DisclosureGroup(isExpanded: Binding(get: { node.expanded }, set: { node.expanded = $0 })) {
                if let children = node.children {
                    ForEach(children) { AnalyzerRow(node: $0, store: store, onNavigate: onNavigate) }
                }
            } label: { memberLabel }
        }
    }

    private var relationLabel: some View {
        HStack {
            Text(node.label).font(.subheadline).foregroundStyle(.secondary)
            if let n = node.children?.count { Text("(\(n))").font(.caption).foregroundStyle(.secondary) }
        }
    }

    private var memberLabel: some View {
        HStack {
            Image(systemName: icon(node.memberKind)).foregroundStyle(color(node.memberKind)).frame(width: 16)
            Text(node.label)
            if !node.context.isEmpty {
                Text(node.context).foregroundStyle(.secondary).font(.caption).lineLimit(1)
            }
            Spacer()
        }
        .contentShape(Rectangle())
        .onTapGesture { if let id = node.memberNodeId { onNavigate(id) } }
        .contextMenu {
            if store.roots.contains(where: { $0.id == node.id }) {
                Button("Remove") { store.removeRoot(node) }
            }
        }
    }

    private func icon(_ k: String?) -> String {
        ["type": "c.square.fill", "method": "m.square.fill", "field": "f.square.fill",
         "property": "p.square.fill", "event": "e.square.fill"][k ?? ""] ?? "questionmark.square"
    }
    private func color(_ k: String?) -> Color {
        ["type": .teal, "method": .purple, "field": .cyan, "property": .green][k ?? ""] ?? .secondary
    }
}
