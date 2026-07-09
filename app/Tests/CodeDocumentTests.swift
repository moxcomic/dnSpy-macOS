import XCTest
@testable import dnSpy

final class CodeDocumentTests: XCTestCase {
    @MainActor
    func testDecompileSelectedType() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])

        // walk to the PlayerController type node
        let store = TreeStore(engine: engine)
        store.setRoots(engine.assemblies)
        let asm = try XCTUnwrap(store.roots.first); await store.expand(asm)
        let ns = try XCTUnwrap(asm.children?.first { $0.node.label == "Sample.Game" }); await store.expand(ns)
        let type = try XCTUnwrap(ns.children?.first { $0.node.label == "PlayerController" })

        let doc = CodeDocument(engine: engine)
        await doc.show(nodeId: type.node.id)
        XCTAssertTrue(doc.text.contains("class PlayerController"))
    }
}
