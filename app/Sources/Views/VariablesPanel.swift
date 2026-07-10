import SwiftUI

/// Bottom-drawer Variables tree: a frame picker + a lazily-expandable locals tree for the paused frame.
struct VariablesPanel: View {
    @ObservedObject var store: VariablesStore
    var onClose: () -> Void

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 6) {
                Text("Variables").font(.subheadline)
                if !store.frames.isEmpty {
                    Picker("", selection: $store.selectedFrameIndex) {
                        ForEach(store.frames) { f in Text("\(f.index): \(f.method)").tag(f.index) }
                    }
                    .pickerStyle(.menu).frame(maxWidth: 220)
                    .onChange(of: store.selectedFrameIndex) { _, i in Task { await store.selectFrame(i) } }
                }
                Spacer()
                Button { onClose() } label: { Image(systemName: "xmark") }.buttonStyle(.borderless).help("Close")
            }
            .padding(.horizontal, 10).padding(.vertical, 6)
            Divider()
            if store.roots.isEmpty {
                ContentUnavailableView(store.threadId == nil ? "Not paused" : "No locals",
                                       systemImage: "list.bullet.indent")
            } else {
                List(store.roots) { root in
                    VariableRowView(node: root) { n in Task { await store.expand(n) } }
                }
            }
        }
    }
}

/// One tree row — recursive: an expandable node is a DisclosureGroup that fetches its children the first
/// time it opens; a leaf is a plain row. `name : value` with a monospaced value.
struct VariableRowView: View {
    @ObservedObject var node: VariableNode
    let onExpand: (VariableNode) -> Void

    var body: some View {
        if node.hasChildren {
            DisclosureGroup(isExpanded: $node.isExpanded) {
                ForEach(node.children ?? []) { child in
                    VariableRowView(node: child, onExpand: onExpand)
                }
            } label: { rowLabel }
            .onChange(of: node.isExpanded) { _, exp in if exp && node.children == nil { onExpand(node) } }
        } else {
            rowLabel
        }
    }

    private var rowLabel: some View {
        HStack(spacing: 6) {
            Text(node.name)
            Text(node.value).font(.system(.body, design: .monospaced)).foregroundStyle(.secondary).lineLimit(1)
            Spacer()
            if node.isLoading { ProgressView().controlSize(.small) }
        }
        .contentShape(Rectangle())
    }
}
