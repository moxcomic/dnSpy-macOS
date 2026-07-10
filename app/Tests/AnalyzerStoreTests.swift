import XCTest
@testable import dnSpy

final class AnalyzerStoreTests: XCTestCase {
    @MainActor
    func testAnalyzeAddsRootAndPresents() {
        let store = AnalyzerStore(engine: EngineClient.shared)
        XCTAssertFalse(store.isPresented)
        store.analyze(nodeId: "member:0:1", label: "Move()", kind: "method")
        XCTAssertTrue(store.isPresented)
        XCTAssertEqual(store.roots.count, 1)
        let root = store.roots[0]
        XCTAssertTrue(root.expanded)                       // branches visible immediately
        XCTAssertEqual(root.children?.count, 2)            // a method shows Used By + Uses
        XCTAssertEqual(root.children?.first?.relation, "usedBy")
        XCTAssertEqual(root.children?.last?.relation, "uses")
    }

    @MainActor
    func testFieldRootHasUsedByOnly() {
        let store = AnalyzerStore(engine: EngineClient.shared)
        store.analyze(nodeId: "member:0:2", label: "_moveSpeed", kind: "field")
        let root = store.roots[0]
        XCTAssertEqual(root.children?.count, 1)            // a field calls nothing → Used By only
        XCTAssertEqual(root.children?.first?.relation, "usedBy")
    }

    @MainActor
    func testClearRemovesRootsAndHides() {
        let store = AnalyzerStore(engine: EngineClient.shared)
        store.analyze(nodeId: "member:0:1", label: "Move()", kind: "method")
        store.clear()
        XCTAssertTrue(store.roots.isEmpty)
        XCTAssertFalse(store.isPresented)
    }

    // Through the live engine: analyzing Move()'s Used By yields its caller Tick().
    @MainActor
    func testStoreLoadsCallersOnExpandThroughEngine() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])

        let hits = await engine.search(query: "Move", kinds: ["method"], limit: 50)
        let move = try XCTUnwrap(hits.first { $0.label == "Move()" })

        let store = AnalyzerStore(engine: engine)
        store.analyze(nodeId: move.nodeId, label: "Move()", kind: "method")
        let usedBy = try XCTUnwrap(store.roots.first?.children?.first { $0.relation == "usedBy" })
        store.toggleExpand(usedBy)                          // fires the async fetch

        for _ in 0..<100 where usedBy.children == nil { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertTrue(usedBy.children?.contains { $0.label == "Tick()" } ?? false,
                      "expected Tick() among Move()'s callers after expanding Used By")
    }
}
