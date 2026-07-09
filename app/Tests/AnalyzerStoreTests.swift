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
}
