import SwiftUI

/// Bottom-drawer Breakpoints list: every breakpoint across types, with jump / enable-disable / remove.
struct BreakpointsPanel: View {
    @ObservedObject var store: BreakpointStore
    var onNavigate: (String, Int) -> Void
    var onClose: () -> Void

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text("Breakpoints").font(.subheadline)
                Spacer()
                Button { onClose() } label: { Image(systemName: "xmark") }.buttonStyle(.borderless).help("Close")
            }
            .padding(.horizontal, 10).padding(.vertical, 6)
            Divider()
            if store.all.isEmpty {
                ContentUnavailableView("No breakpoints", systemImage: "circle")
            } else {
                List(store.all) { row in
                    HStack {
                        Circle().fill(row.enabled && row.bound ? Color.red : Color.clear)
                            .overlay(Circle().stroke(Color.red, lineWidth: 1.2)).frame(width: 9, height: 9)
                        Toggle("", isOn: Binding(get: { row.enabled },
                                                 set: { on in Task { await store.setEnabled(row, on: on) } }))
                            .labelsHidden().toggleStyle(.checkbox)
                        Text(label(row)).lineLimit(1)
                        Spacer()
                        Button { Task { await store.remove(row) } } label: { Image(systemName: "trash") }
                            .buttonStyle(.borderless)
                    }
                    .contentShape(Rectangle())
                    .onTapGesture { onNavigate(row.typeNodeId, row.resolvedLine) }
                }
            }
        }
    }

    private func label(_ row: BreakpointRow) -> String {
        // typeNodeId is "type:i:token"; show a compact "…:line" until a friendlier label is available.
        "\(row.typeNodeId)  :\(row.resolvedLine)"
    }
}
