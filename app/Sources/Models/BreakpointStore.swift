import Foundation

/// A UI breakpoint row: richer than the wire `Breakpoint` DTO (tracks enable state + the origin type/line).
/// Identity is the stable `localId` (NOT the nullable/mutable engine id) so SwiftUI diffing survives
/// enable/disable and multiple disabled rows.
struct BreakpointRow: Identifiable, Hashable {
    let localId: UUID
    var id: UUID { localId }
    var engineId: Int?        // engine breakpoint id (nil when disabled/unbound)
    let typeNodeId: String
    let requestedLine: Int
    var resolvedLine: Int
    var bound: Bool
    var enabled: Bool
}

/// The app's source of truth for breakpoints. Drives the gutter (per type) and the Breakpoints list.
/// @MainActor is reentrant, so every method re-resolves rows by `localId` AFTER an `await` (never reuses
/// an index captured before a suspension) to stay correct under concurrent UI-driven calls.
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
        // Marker click: a row already sits at this resolved line → clear + remove.
        if let existing = all.first(where: { $0.typeNodeId == typeNodeId && $0.resolvedLine == line }) {
            await clearEngine(existing)
            all.removeAll { $0.localId == existing.localId }   // re-resolve by id after the await
            return
        }
        guard let bp = await engine.setBreakpoint(nodeId: typeNodeId, line: line) else { return }
        // The click may snap onto an existing breakpoint's resolved line → toggle it off (no duplicate).
        if let existing = all.first(where: { $0.typeNodeId == typeNodeId && $0.resolvedLine == bp.resolvedLine }) {
            _ = await engine.clearBreakpoint(id: bp.id)        // drop the just-created duplicate (its own id)
            await clearEngine(existing)
            all.removeAll { $0.localId == existing.localId }
            return
        }
        all.append(BreakpointRow(localId: UUID(), engineId: bp.id, typeNodeId: typeNodeId,
                                 requestedLine: line, resolvedLine: bp.resolvedLine, bound: bp.bound, enabled: true))
    }

    func setEnabled(_ row: BreakpointRow, on: Bool) async {
        // Snapshot current state by stable id (the passed `row` may be stale).
        guard let cur = all.first(where: { $0.localId == row.localId }) else { return }
        if on {
            guard !cur.enabled else { return }   // idempotent: already enabled → no redundant rebind/leak
            guard let bp = await engine.setBreakpoint(nodeId: cur.typeNodeId, line: cur.resolvedLine) else { return }
            guard let i = all.firstIndex(where: { $0.localId == row.localId }) else {
                _ = await engine.clearBreakpoint(id: bp.id); return   // row vanished during the await → no leak
            }
            all[i].engineId = bp.id; all[i].resolvedLine = bp.resolvedLine; all[i].bound = bp.bound; all[i].enabled = true
        } else {
            await clearEngine(cur)
            guard let i = all.firstIndex(where: { $0.localId == row.localId }) else { return }
            all[i].engineId = nil; all[i].bound = false; all[i].enabled = false
        }
    }

    func remove(_ row: BreakpointRow) async {
        guard let cur = all.first(where: { $0.localId == row.localId }) else { return }
        await clearEngine(cur)
        all.removeAll { $0.localId == row.localId }
    }

    /// Engine→app: netcoredbg's real bound state/line arrived (async). Update the row by engine id — move
    /// the gutter marker + flip solid/hollow. No-op if no row carries that id (cleared meanwhile).
    func update(id: Int, resolvedLine: Int, bound: Bool) {
        guard let i = all.firstIndex(where: { $0.engineId == id }) else { return }
        all[i].resolvedLine = resolvedLine
        all[i].bound = bound
    }

    /// Route debug/breakpoint pushes into update(id:). Call once (mirrors DebugStore.subscribe()).
    func subscribe() async {
        await engine.onDebugBreakpoint { [weak self] ev in
            Task { @MainActor in self?.update(id: ev.id, resolvedLine: ev.resolvedLine, bound: ev.bound) }
        }
    }

    private func clearEngine(_ row: BreakpointRow) async {
        if let id = row.engineId { _ = await engine.clearBreakpoint(id: id) }
    }
}
