import SwiftUI

/// Bottom-drawer debug panel: connection controls + a navigable call stack.
struct DebugPanel: View {
    @ObservedObject var store: DebugStore
    var onNavigate: (String) -> Void
    var onClose: () -> Void
    var onSelectFrame: (DebugFrame) -> Void = { _ in }
    var launchTargets: [AssemblyRef] = []
    @State private var launchPath: String = ""
    @State private var targetKind: String = "mono"

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 6) {
                Circle().fill(color).frame(width: 8, height: 8)
                Text(store.state.rawValue.capitalized).font(.subheadline).frame(width: 92, alignment: .leading)
                TextField("host", text: $store.host).frame(width: 110).textFieldStyle(.roundedBorder)
                TextField("port", text: $store.port).frame(width: 60).textFieldStyle(.roundedBorder)
                if store.state == .disconnected {
                    Button("Attach") { Task { await store.attach() } }
                    if !launchTargets.isEmpty {
                        Picker("", selection: $launchPath) {
                            ForEach(launchTargets) { a in Text(a.name).tag(a.path) }
                        }
                        .frame(maxWidth: 140)
                        .onAppear { if launchPath.isEmpty { launchPath = launchTargets.first?.path ?? "" } }
                        Picker("", selection: $targetKind) {
                            Text("Mono").tag("mono")
                            Text("CoreCLR").tag("coreclr")
                        }
                        .pickerStyle(.segmented).frame(width: 150)
                        Button("Launch") {
                            Task { await store.launch(path: launchPath.isEmpty ? (launchTargets.first?.path ?? "") : launchPath, targetKind: targetKind) }
                        }
                    }
                } else {
                    Button("Detach") { Task { await store.detach() } }
                }
                Button("Pause") { Task { await store.pause() } }.disabled(store.state != .running)
                Button("Resume") { Task { await store.resume() } }.disabled(store.state != .paused)
                Button { Task { await store.step("into") } } label: { Image(systemName: "arrow.down.to.line") }
                    .disabled(store.state != .paused).help("Step Into")
                Button { Task { await store.step("over") } } label: { Image(systemName: "arrow.right.to.line") }
                    .disabled(store.state != .paused).help("Step Over")
                Button { Task { await store.step("out") } } label: { Image(systemName: "arrow.up.to.line") }
                    .disabled(store.state != .paused).help("Step Out")
                Spacer()
                Button { onClose() } label: { Image(systemName: "xmark") }.buttonStyle(.borderless).help("Close")
            }
            .padding(.horizontal, 10).padding(.vertical, 6)
            if let err = store.attachError { Text(err).foregroundStyle(.red).font(.caption).padding(.horizontal, 10) }
            Divider()
            List(store.callStack) { frame in
                HStack {
                    Text("\(frame.index)").foregroundStyle(.secondary).frame(width: 22, alignment: .trailing)
                    Text(frame.method)
                    Text(frame.location).foregroundStyle(.secondary).font(.caption).lineLimit(1)
                    Spacer()
                }
                .contentShape(Rectangle())
                .onTapGesture { if let id = frame.nodeId { onNavigate(id) }; onSelectFrame(frame) }
            }
        }
        .task { await store.subscribe() }
    }

    private var color: Color {
        switch store.state {
        case .paused: return .orange
        case .running: return .green
        case .connecting: return .yellow
        case .exited: return .red
        case .disconnected: return .gray
        }
    }
}
