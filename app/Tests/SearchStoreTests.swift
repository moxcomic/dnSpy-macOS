import XCTest
@testable import dnSpy

/// Tests for `EngineClient.search` and the debounced `SearchStore` against the
/// search-capable packaged engine.
final class SearchStoreTests: XCTestCase {
    @MainActor
    func testEngineSearchFindsMoveMethod() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])

        // Empty query short-circuits to [] without any RPC (deterministic guard).
        let empty = await engine.search(query: "")
        XCTAssertTrue(empty.isEmpty)

        // The search-capable engine finds SampleLib's `Move()` method.
        let results = await engine.search(query: "Move", kinds: nil, limit: 50)
        XCTAssertTrue(results.contains { $0.kind == "method" && $0.label == "Move()" },
                      "expected a method result labeled Move()")
    }

    @MainActor
    func testSearchStorePublishesResultsAfterDebounce() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])

        let store = SearchStore(engine: engine)
        XCTAssertTrue(store.results.isEmpty)

        // Setting a non-empty query schedules a debounced search; after the 150ms
        // debounce window the store publishes the engine's hits to `results`.
        store.query = "Move"
        try await Task.sleep(nanoseconds: 500_000_000)
        XCTAssertTrue(store.results.contains { $0.kind == "method" && $0.label == "Move()" },
                      "expected store.results to contain the Move() method after debounce")

        // Clearing the query synchronously empties results (guard path, deterministic).
        store.query = ""
        XCTAssertTrue(store.results.isEmpty)
    }
}
