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
