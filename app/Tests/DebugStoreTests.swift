import XCTest
@testable import dnSpy

final class DebugStoreTests: XCTestCase {
    // Through the live engine (fake session via the "fake" host): attach → running, pause → paused + stack.
    @MainActor
    func testAttachPauseThroughFakeEngine() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }

        let store = DebugStore(engine: engine)
        await store.subscribe()
        store.host = "fake"; store.port = "0"   // "fake" host → deterministic FakeDebugSession in the engine
        await store.attach()
        for _ in 0..<100 where store.state != .running { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertEqual(store.state, .running)
        XCTAssertNil(store.pausedThreadId)
        XCTAssertNil(store.currentExecution)   // running → no execution location

        await store.pause()
        for _ in 0..<100 where store.callStack.isEmpty { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertEqual(store.state, .paused)
        XCTAssertEqual(store.pausedThreadId, 1)   // fake Suspend pauses at tid 1
        XCTAssertTrue(store.callStack.contains { $0.method == "Move" })
        // The fake's frames have token 0 → unresolvable nodeId → the guard/else keeps currentExecution nil.
        XCTAssertNil(store.currentExecution)

        await store.resume()
        for _ in 0..<100 where store.state != .running { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertNil(store.currentExecution)   // resume clears it
        XCTAssertNil(store.pausedThreadId)   // resume clears the paused thread id
    }

    @MainActor
    func testLaunchBadPathSurfacesError() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        let store = DebugStore(engine: engine)
        await store.launch(path: "/nonexistent/does-not-exist.exe", targetKind: "mono")
        XCTAssertNotNil(store.attachError)   // engine returns Ok=false for a missing file — no mono spawn
    }

    @MainActor
    func testLaunchCoreClrBadPathSurfacesError() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        let store = DebugStore(engine: engine)
        await store.launch(path: "/nonexistent/does-not-exist.dll", targetKind: "coreclr")
        XCTAssertNotNil(store.attachError)   // coreclr branch reached; missing file → Ok=false, no netcoredbg spawn
    }
}
