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
struct DecompileResult: Codable { let language: String; let text: String; let members: [MemberLine] }
