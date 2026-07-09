import SwiftUI

/// Centered quick-open palette: type to fuzzy-search types/members/strings, Enter/click to navigate.
struct QuickOpenView: View {
    @ObservedObject var store: SearchStore
    var onPick: (String) -> Void
    var onClose: () -> Void
    @State private var selectedIndex = 0
    @FocusState private var focused: Bool

    var body: some View {
        VStack(spacing: 0) {
            TextField("Open quickly…", text: $store.query)
                .textFieldStyle(.plain).font(.title3).padding(12).focused($focused)
                .onSubmit(pick)
            Divider()
            List(Array(store.results.enumerated()), id: \.element.id, selection: $selectedIndex) { idx, r in
                HStack {
                    Image(systemName: icon(r.kind)).foregroundStyle(color(r.kind)).frame(width: 18)
                    Text(r.label); Text(r.context).foregroundStyle(.secondary).font(.caption).lineLimit(1)
                    Spacer()
                }
                .tag(idx)
                .contentShape(Rectangle())
                .onTapGesture { selectedIndex = idx; pick() }
            }
            .frame(height: 320)
        }
        .frame(width: 560)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 12))
        .onAppear { focused = true }
        .onChange(of: store.results.count) { _, _ in selectedIndex = 0 }
        .onExitCommand(perform: onClose)
    }

    private func pick() {
        guard store.results.indices.contains(selectedIndex) else { return }
        onPick(store.results[selectedIndex].nodeId); onClose()
    }
    private func icon(_ k: String) -> String {
        ["type": "c.square.fill", "method": "m.square.fill", "field": "f.square.fill",
         "property": "p.square.fill", "event": "e.square.fill", "string": "textformat"][k] ?? "questionmark"
    }
    private func color(_ k: String) -> Color {
        ["type": .teal, "method": .purple, "field": .cyan, "property": .green, "string": .orange][k] ?? .secondary
    }
}
