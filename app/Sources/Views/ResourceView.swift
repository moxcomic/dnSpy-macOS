import SwiftUI
import AppKit

/// Loads a resource's metadata + text for the center-pane viewer.
@MainActor
final class ResourceStore: ObservableObject {
    @Published private(set) var result: ResourceResult?
    private let engine: EngineClient
    private var token = 0
    init(engine: EngineClient) { self.engine = engine }

    func load(_ nodeId: String?) {
        token &+= 1; let mine = token
        result = nil
        guard let nodeId else { return }
        Task { let r = await engine.resource(nodeId: nodeId); if mine == token { result = r } }
    }
}

/// Center-pane resource viewer: text inline, image preview, or the hex viewer for binary.
struct ResourceView: View {
    let nodeId: String
    @StateObject private var store: ResourceStore
    @State private var image: NSImage?
    init(nodeId: String, engine: EngineClient = .shared) {
        self.nodeId = nodeId
        _store = StateObject(wrappedValue: ResourceStore(engine: engine))
    }

    var body: some View {
        Group {
            if let r = store.result {
                switch r.contentType {
                case "text":
                    ScrollView { Text(r.text ?? "").font(.system(.body, design: .monospaced))
                        .textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading).padding(10) }
                case "image":
                    if let image { Image(nsImage: image).resizable().scaledToFit().padding() }
                    else { ProgressView().task(id: nodeId) { await loadImage() } }
                default:
                    HexView(nodeId: nodeId)
                }
            } else {
                ProgressView()
            }
        }
        .task(id: nodeId) { image = nil; store.load(nodeId) }   // clear the prior image so image→image reloads
    }

    private func loadImage() async {
        if let (data, _) = await EngineClient.shared.bytes(nodeId: nodeId, offset: 0, length: 8 * 1024 * 1024) {
            image = NSImage(data: data)
        }
    }
}
