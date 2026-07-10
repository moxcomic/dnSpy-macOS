import Foundation

/// A UI breakpoint row: richer than the wire `Breakpoint` DTO (tracks enable state + the origin type/line).
struct BreakpointRow: Identifiable, Hashable {
    let localId: UUID
    var id: Int?              // engine breakpoint id (nil when disabled/unbound)
    let typeNodeId: String
    let requestedLine: Int
    var resolvedLine: Int
    var bound: Bool
    var enabled: Bool
}

/// The app's source of truth for breakpoints. Drives the gutter (per type) and the Breakpoints list.
@MainActor
final class BreakpointStore: ObservableObject {
    @Published private(set) var all: [BreakpointRow] = []
    private let engine: EngineClient
    init(engine: EngineClient) { self.engine = engine }

    func breakpoints(forType typeNodeId: String) -> [BreakpointRow] {
        all.filter { $0.typeNodeId == typeNodeId }
    }

    /// Click a gutter line: remove an existing breakpoint at that resolved line, else set a new one.
    func toggle(typeNodeId: String, line: Int) async {
        if let idx = all.firstIndex(where: { $0.typeNodeId == typeNodeId && $0.resolvedLine == line }) {
            await clearEngine(all[idx]); all.remove(at: idx); return
        }
        guard let bp = await engine.setBreakpoint(nodeId: typeNodeId, line: line) else { return }
        // The click may snap onto an existing breakpoint's resolved line → treat as toggle-off (no dup).
        if let idx = all.firstIndex(where: { $0.typeNodeId == typeNodeId && $0.resolvedLine == bp.resolvedLine }) {
            _ = await engine.clearBreakpoint(id: bp.id)      // drop the just-created duplicate
            await clearEngine(all[idx]); all.remove(at: idx); return
        }
        all.append(BreakpointRow(localId: UUID(), id: bp.id, typeNodeId: typeNodeId,
                                 requestedLine: line, resolvedLine: bp.resolvedLine, bound: bp.bound, enabled: true))
    }

    func setEnabled(_ row: BreakpointRow, on: Bool) async {
        guard let idx = all.firstIndex(where: { $0.localId == row.localId }) else { return }
        if on {
            guard let bp = await engine.setBreakpoint(nodeId: row.typeNodeId, line: row.resolvedLine) else { return }
            all[idx].id = bp.id; all[idx].resolvedLine = bp.resolvedLine; all[idx].bound = bp.bound; all[idx].enabled = true
        } else {
            await clearEngine(all[idx]); all[idx].id = nil; all[idx].bound = false; all[idx].enabled = false
        }
    }

    func remove(_ row: BreakpointRow) async {
        guard let idx = all.firstIndex(where: { $0.localId == row.localId }) else { return }
        await clearEngine(all[idx]); all.remove(at: idx)
    }

    private func clearEngine(_ row: BreakpointRow) async {
        if let id = row.id { _ = await engine.clearBreakpoint(id: id) }
    }
}
