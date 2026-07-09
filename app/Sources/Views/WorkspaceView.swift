import SwiftUI
import UniformTypeIdentifiers

struct WorkspaceView: View {
    @EnvironmentObject var engine: EngineClient
    @StateObject private var store: TreeStore
    @State private var selection: String?
    @StateObject private var code = CodeDocument(engine: EngineClient.shared)

    init() { _store = StateObject(wrappedValue: TreeStore(engine: EngineClient.shared)) }

    var body: some View {
        NavigationSplitView {
            AssemblyTreeView(store: store, selection: $selection)
                .navigationSplitViewColumnWidth(min: 220, ideal: 260)
                .overlay { if store.roots.isEmpty { dropHint } }
        } content: {
            Group {
                if code.text.isEmpty {
                    ContentUnavailableView("Select a type", systemImage: "curlybraces")
                } else {
                    CodeTextView(text: code.text)
                }
            }
            .navigationSplitViewColumnWidth(min: 400, ideal: 640)
            .overlay(alignment: .top) { if code.loading { ProgressView().controlSize(.small).padding(6) } }
        } detail: {
            InspectorPlaceholder()
        }
        .toolbar { ToolbarItem(placement: .status) { connectionBadge } }
        .task { await engine.start() }
        .onChange(of: engine.assemblies) { _, a in store.setRoots(a) }
        .onChange(of: selection) { _, id in Task { await code.show(nodeId: id) } }
        .onDrop(of: [.fileURL], isTargeted: nil) { providers in
            loadDropped(providers); return true
        }
    }

    private var dropHint: some View {
        ContentUnavailableView("Drop a .NET assembly", systemImage: "arrow.down.doc",
            description: Text("Drag a .dll or .exe here, or use ⌘O"))
    }

    private func loadDropped(_ providers: [NSItemProvider]) {
        for p in providers {
            _ = p.loadObject(ofClass: URL.self) { url, _ in
                guard let url else { return }
                Task { await engine.load(paths: [url.path]) }
            }
        }
    }

    @ViewBuilder private var connectionBadge: some View {
        switch engine.state {
        case .connected: Label("Engine ready", systemImage: "bolt.fill").foregroundStyle(.green)
        case .connecting, .idle: Label("Connecting…", systemImage: "bolt").foregroundStyle(.secondary)
        case .failed(let m): Label(m, systemImage: "bolt.slash").foregroundStyle(.red)
        }
    }
}

struct InspectorPlaceholder: View {
    var body: some View {
        VStack(alignment: .leading) { Text("Inspector").font(.headline) }
            .frame(maxWidth: .infinity, maxHeight: .infinity).padding()
    }
}
