import XCTest
@testable import dnSpy

final class VariablesStoreTests: XCTestCase {
    // Live engine, fake session: attach the deterministic FakeDebugSession, then read + expand its canned
    // locals tree (x=5, s="hi", o={Sample.Thing} with a bar=7 child) through VariablesStore.
    @MainActor
    func testRefreshExpandClear() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        _ = await engine.attach(host: "fake", port: 0)   // → FakeDebugSession (canned locals for thread 1, frame 0)

        let store = VariablesStore(engine: engine)
        await store.refresh(threadId: 1)
        XCTAssertEqual(store.roots.count, 3)
        XCTAssertEqual(store.roots[0].name, "x"); XCTAssertEqual(store.roots[0].value, "5"); XCTAssertFalse(store.roots[0].hasChildren)
        XCTAssertEqual(store.roots[2].name, "o"); XCTAssertTrue(store.roots[2].hasChildren)

        await store.expand(store.roots[2])
        XCTAssertEqual(store.roots[2].children?.count, 1)
        XCTAssertEqual(store.roots[2].children?[0].name, "bar")
        XCTAssertEqual(store.roots[2].children?[0].value, "7")

        store.clear()
        XCTAssertTrue(store.roots.isEmpty)
        XCTAssertNil(store.threadId)
    }
}
