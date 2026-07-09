import XCTest
@testable import dnSpy

final class TreeStoreTests: XCTestCase {
    @MainActor
    func testLoadAndExpandToType() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }

        let fixture = Self.fixturePath()
        await engine.load(paths: [fixture])
        XCTAssertEqual(engine.assemblies.first?.name, "SampleLib")

        let store = TreeStore(engine: engine)
        store.setRoots(engine.assemblies)
        let asm = try XCTUnwrap(store.roots.first)
        await store.expand(asm)
        let ns = try XCTUnwrap(asm.children?.first { $0.node.label == "Sample.Game" })
        await store.expand(ns)
        XCTAssertTrue(ns.children?.contains { $0.node.label == "PlayerController" } ?? false)
    }

    static func fixturePath() -> String {
        URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("fixtures/SampleLib/bin/Release/net10.0/SampleLib.dll").path
    }
}
