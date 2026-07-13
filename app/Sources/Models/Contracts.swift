import Foundation

struct AssemblyRef: Codable, Hashable, Identifiable {
    let id: String
    let name: String
    let path: String
}
struct LoadResult: Codable { let assemblies: [AssemblyRef] }

struct TreeNode: Codable, Hashable, Identifiable {
    let id: String
    let kind: String
    let label: String
    let hasChildren: Bool
}
struct ChildrenResult: Codable { let nodes: [TreeNode] }

struct MemberLine: Codable, Hashable { let id: String; let line: Int }
struct ColorRun: Codable, Hashable { let start: Int; let len: Int; let kind: String }
struct RefRun: Codable, Hashable { let start: Int; let len: Int; let target: String?; let name: String }
struct DecompileResult: Codable {
    let language: String
    let text: String
    let members: [MemberLine]
    let colors: [ColorRun]
    let refs: [RefRun]
}

struct SearchResult: Codable, Hashable, Identifiable {
    let nodeId: String
    let kind: String
    let label: String
    let context: String
    // multiple string hits can share a method nodeId, so compose a stable unique id
    var id: String { "\(nodeId)|\(kind)|\(label)|\(context)" }
}
struct SearchResponse: Codable { let results: [SearchResult] }

// An analyze hit (a caller or callee). NodeId reuses the tree scheme (type:/member:) so results
// navigate via the existing selection→decompile→scroll path.
struct AnalyzeResult: Codable, Hashable, Identifiable {
    let nodeId: String
    let kind: String
    let label: String
    let context: String
    var id: String { "\(nodeId)|\(kind)|\(label)|\(context)" }
}
struct AnalyzeResponse: Codable { let results: [AnalyzeResult] }

// The metadata inspector's sectioned property bag. A row with refTarget navigates.
struct InspectRow: Codable, Hashable, Identifiable {
    let label: String
    let value: String
    let refTarget: String?
    var id: String { "\(label)|\(value)|\(refTarget ?? "")" }
}
struct InspectSection: Codable, Hashable, Identifiable {
    let heading: String
    let rows: [InspectRow]
    var id: String { heading }
}
struct InspectResult: Codable { let nodeId, title, subtitle: String; let sections: [InspectSection] }

// A resource's metadata + decoded text (text resources only). Bytes come via `bytes`.
struct ResourceResult: Codable { let name, kind: String; let size: Int; let contentType: String; let text: String? }
struct BytesResult: Codable { let base64: String; let totalSize: Int }

// Debugging (M2a).
struct AttachResult: Codable { let ok: Bool; let error: String? }
struct DebugThread: Codable, Hashable, Identifiable { let id: Int; let name: String }
struct DebugFrame: Codable, Hashable, Identifiable {
    let index: Int; let method: String; let location: String; let nodeId: String?; let line: Int
    var id: Int { index }
    // Tolerant decode: an engine build predating FrameInfo.Line omits `line`; default to the engine's own
    // "unknown line" sentinel (-1) so older-engine frames still decode. Fresh engines always send it.
    enum CodingKeys: String, CodingKey { case index, method, location, nodeId, line }
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        index = try c.decode(Int.self, forKey: .index)
        method = try c.decode(String.self, forKey: .method)
        location = try c.decode(String.self, forKey: .location)
        nodeId = try c.decodeIfPresent(String.self, forKey: .nodeId)
        line = try c.decodeIfPresent(Int.self, forKey: .line) ?? -1
    }
}
struct Breakpoint: Codable, Hashable { let id: Int; let resolvedLine: Int; let bound: Bool }
struct ThreadsResult: Codable { let threads: [DebugThread] }
struct CallStackResult: Codable { let frames: [DebugFrame] }
struct LocalInfo: Codable, Hashable {
    let name: String
    let value: String
    let type: String
    let hasChildren: Bool
    let handle: String
}
struct LocalsResult: Codable { let locals: [LocalInfo] }
enum DebugState: String, Codable { case disconnected, connecting, running, paused, exited }
struct DebugStateEvent: Codable { let state: DebugState; let threadId: Int? }
// Engine→app debug/breakpoint push: netcoredbg's real async bound state + decompiled-mapped line, keyed by
// engine breakpoint id so the app can move the matching gutter marker (M3b-2).
struct BreakpointEvent: Decodable {
    let id: Int
    let resolvedLine: Int
    let bound: Bool
}

// MCP server (integrated MCP feature). Wire shape matches the engine's McpStartResult/McpToolInfo (camelCase).
struct McpToolInfo: Codable, Hashable, Identifiable {
    let name: String
    let description: String
    var id: String { name }
}
struct McpStartResult: Codable {
    let ok: Bool
    let url: String?
    let token: String?
    let tools: [McpToolInfo]
    let error: String?
}
