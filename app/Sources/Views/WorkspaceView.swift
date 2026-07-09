import SwiftUI

struct WorkspaceView: View {
    @EnvironmentObject var engine: EngineClient

    var body: some View {
        NavigationSplitView {
            List { Text("Assembly Explorer").font(.caption).foregroundStyle(.secondary) }
                .navigationSplitViewColumnWidth(min: 220, ideal: 260)
                .navigationTitle("Explorer")
        } content: {
            ContentUnavailableView("Select a member", systemImage: "curlybraces")
                .navigationSplitViewColumnWidth(min: 400, ideal: 640)
        } detail: {
            InspectorPlaceholder()
        }
        .toolbar {
            ToolbarItem(placement: .status) { connectionBadge }
        }
        .task { await engine.start() }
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
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .padding()
    }
}
