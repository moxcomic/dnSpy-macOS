import SwiftUI

/// Loads byte data for a nodeId in pages (capped) for the hex viewer.
@MainActor
final class HexStore: ObservableObject {
    @Published private(set) var data = Data()
    @Published private(set) var total = 0
    private let engine: EngineClient
    private let pageSize = 4096
    private let cap = 1024 * 1024   // 1 MB
    private var token = 0
    init(engine: EngineClient) { self.engine = engine }

    func load(_ nodeId: String?) {
        token &+= 1; let mine = token
        data = Data(); total = 0
        guard let nodeId else { return }
        Task {
            var offset = 0
            while true {
                guard let (chunk, tot) = await engine.bytes(nodeId: nodeId, offset: offset, length: pageSize),
                      mine == token else { return }
                if total == 0 { total = tot }
                if chunk.isEmpty { return }
                data.append(chunk)
                offset += chunk.count
                if offset >= min(tot, cap) { return }
            }
        }
    }

    static func hexColumns(_ bytes: [UInt8]) -> String {
        var out = ""
        for k in 0..<16 {
            out += k < bytes.count ? String(format: "%02X ", bytes[k]) : "   "
            if k == 7 { out += " " }
        }
        return out
    }
    static func asciiGutter(_ bytes: [UInt8]) -> String {
        String(bytes.map { (0x20...0x7E).contains($0) ? Character(UnicodeScalar($0)) : "." })
    }
}

/// Classic offset · 16 hex bytes · ASCII rows, lazily rendered.
struct HexView: View {
    let nodeId: String
    @StateObject private var store: HexStore
    init(nodeId: String, engine: EngineClient = .shared) {
        self.nodeId = nodeId
        _store = StateObject(wrappedValue: HexStore(engine: engine))
    }

    var body: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 1) {
                let bytes = [UInt8](store.data)
                ForEach(Array(stride(from: 0, to: bytes.count, by: 16)), id: \.self) { start in
                    let row = Array(bytes[start..<min(start + 16, bytes.count)])
                    Text(String(format: "%08X  ", start) + HexStore.hexColumns(row) + " " + HexStore.asciiGutter(row))
                        .font(.system(.caption, design: .monospaced))
                }
                if store.total > store.data.count {
                    Text("… \(store.total - store.data.count) more bytes (truncated at 1 MB)")
                        .font(.caption).foregroundStyle(.secondary).padding(.top, 4)
                }
            }
            .padding(8).frame(maxWidth: .infinity, alignment: .leading)
        }
        .task(id: nodeId) { store.load(nodeId) }
    }
}
