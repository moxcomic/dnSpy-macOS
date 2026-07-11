import XCTest
@testable import dnSpy

final class BreakpointStoreTests: XCTestCase {
    // Live engine, NO attach needed — setBreakpoint resolves the line via the source-map. Load SampleLib,
    // resolve PlayerController's type nodeId (same path as CodeDocumentTests), then set/clear/enable/remove.
    @MainActor
    func testToggleSetEnableRemove() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])
        let tree = TreeStore(engine: engine); tree.setRoots(engine.assemblies)
        let asm = try XCTUnwrap(tree.roots.first); await tree.expand(asm)
        let ns = try XCTUnwrap(asm.children?.first { $0.node.label == "Sample.Game" }); await tree.expand(ns)
        let type = try XCTUnwrap(ns.children?.first { $0.node.label == "PlayerController" })
        let typeNodeId = type.node.id

        let store = BreakpointStore(engine: engine)
        await store.toggle(typeNodeId: typeNodeId, line: 1)   // line 1 snaps forward to the first executable line
        XCTAssertEqual(store.all.count, 1)
        XCTAssertGreaterThan(store.all[0].resolvedLine, 0)
        XCTAssertTrue(store.all[0].enabled)
        let resolved = store.all[0].resolvedLine

        // A distinct line resolves to a distinct later line — NO false dedup; breakpoints(forType:) sees both.
        await store.toggle(typeNodeId: typeNodeId, line: resolved + 1)
        XCTAssertEqual(store.all.count, 2)
        XCTAssertGreaterThan(store.all[1].resolvedLine, resolved)
        XCTAssertEqual(store.breakpoints(forType: typeNodeId).count, 2)

        // Marker click on a resolved line removes exactly that breakpoint.
        await store.toggle(typeNodeId: typeNodeId, line: resolved)
        XCTAssertEqual(store.all.count, 1)
        await store.toggle(typeNodeId: typeNodeId, line: store.all[0].resolvedLine)
        XCTAssertTrue(store.all.isEmpty)

        // disable keeps the row (engineId nil), enable re-binds (engineId non-nil), remove drops it.
        await store.toggle(typeNodeId: typeNodeId, line: 1)
        await store.setEnabled(store.all[0], on: false)
        XCTAssertFalse(store.all[0].enabled); XCTAssertNil(store.all[0].engineId)
        await store.setEnabled(store.all[0], on: true)
        XCTAssertTrue(store.all[0].enabled); XCTAssertNotNil(store.all[0].engineId)
        await store.remove(store.all[0])
        XCTAssertTrue(store.all.isEmpty)
    }

    // update(id:) on an empty store is a pure no-op (the engine may push for a breakpoint cleared meanwhile).
    // Deterministic — needs no live engine.
    @MainActor
    func testUpdateByIdNoOpOnEmptyStore() {
        let store = BreakpointStore(engine: EngineClient.shared)
        store.update(id: 1, resolvedLine: 9, bound: true)
        XCTAssertTrue(store.all.isEmpty)
    }

    // The debug/breakpoint push path: seed a real row via the live engine (same path as testToggleSetEnableRemove),
    // then update(id:resolvedLine:bound:) by its engine id — assert the marker moves + bound flips, and that a
    // non-matching id leaves the row untouched.
    @MainActor
    func testUpdateByIdMovesRowAndFlipsBound() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])
        let tree = TreeStore(engine: engine); tree.setRoots(engine.assemblies)
        let asm = try XCTUnwrap(tree.roots.first); await tree.expand(asm)
        let ns = try XCTUnwrap(asm.children?.first { $0.node.label == "Sample.Game" }); await tree.expand(ns)
        let type = try XCTUnwrap(ns.children?.first { $0.node.label == "PlayerController" })
        let typeNodeId = type.node.id

        let store = BreakpointStore(engine: engine)
        await store.toggle(typeNodeId: typeNodeId, line: 1)
        XCTAssertEqual(store.all.count, 1)
        let eid = try XCTUnwrap(store.all[0].engineId)
        let before = store.all[0]

        // A non-matching id is a no-op — the row is unchanged.
        store.update(id: eid == 999_999 ? 999_998 : 999_999, resolvedLine: before.resolvedLine + 5, bound: !before.bound)
        XCTAssertEqual(store.all[0].resolvedLine, before.resolvedLine)
        XCTAssertEqual(store.all[0].bound, before.bound)

        // The real push: move the resolved line + flip bound, keyed by the engine id.
        store.update(id: eid, resolvedLine: before.resolvedLine + 5, bound: !before.bound)
        XCTAssertEqual(store.all[0].resolvedLine, before.resolvedLine + 5)
        XCTAssertEqual(store.all[0].bound, !before.bound)
        XCTAssertEqual(store.all[0].engineId, eid)   // identity/id preserved across the update
    }
}
