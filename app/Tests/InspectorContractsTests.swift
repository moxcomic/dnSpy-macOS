import XCTest
@testable import dnSpy

final class InspectorContractsTests: XCTestCase {
    func testDecodeInspectResult() throws {
        let json = """
        {"nodeId":"type:0:33554434","title":"PlayerController","subtitle":"Sample.Game",
         "sections":[{"heading":"Type","rows":[
           {"label":"Full Name","value":"Sample.Game.PlayerController","refTarget":null},
           {"label":"Base Type","value":"System.Object","refTarget":"type:0:1"}]}]}
        """.data(using: .utf8)!
        let r = try JSONDecoder().decode(InspectResult.self, from: json)
        XCTAssertEqual(r.title, "PlayerController")
        XCTAssertEqual(r.sections.first?.heading, "Type")
        XCTAssertEqual(r.sections.first?.rows.first?.label, "Full Name")
        XCTAssertEqual(r.sections.first?.rows.last?.refTarget, "type:0:1")
    }

    func testDecodeResourceAndBytes() throws {
        let rr = try JSONDecoder().decode(ResourceResult.self, from:
            #"{"name":"greeting.txt","kind":"Embedded","size":14,"contentType":"text","text":"hello-resource"}"#.data(using: .utf8)!)
        XCTAssertEqual(rr.contentType, "text")
        XCTAssertEqual(rr.text, "hello-resource")
        let br = try JSONDecoder().decode(BytesResult.self, from:
            #"{"base64":"aGVsbG8=","totalSize":14}"#.data(using: .utf8)!)
        XCTAssertEqual(br.totalSize, 14)
        XCTAssertEqual(Data(base64Encoded: br.base64), "hello".data(using: .utf8))
    }

    // Through the live engine: inspecting PlayerController yields a Full Name row.
    @MainActor
    func testInspectorStoreLoadsTypeSections() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])

        let hits = await engine.search(query: "PlayerController", kinds: ["type"], limit: 50)
        let type = try XCTUnwrap(hits.first { $0.label == "PlayerController" })

        let store = InspectorStore(engine: engine)
        store.load(type.nodeId)
        for _ in 0..<100 where store.result == nil { try await Task.sleep(nanoseconds: 20_000_000) }
        let rows = store.result?.sections.flatMap(\.rows) ?? []
        XCTAssertTrue(rows.contains { $0.label == "Full Name" && $0.value == "Sample.Game.PlayerController" })
    }

    // HexStore fetches resource bytes through the live engine and formats rows.
    @MainActor
    func testHexStoreLoadsResourceBytes() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])
        let asm = engine.assemblies.first!.id

        let folder = await engine.children(of: asm).first { $0.kind == "resfolder" }!
        let res = await engine.children(of: folder.id).first { $0.label == "greeting.txt" }!

        let store = HexStore(engine: engine)
        store.load(res.id)
        for _ in 0..<100 where store.total == 0 { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertEqual(store.total, 14)
        XCTAssertEqual(HexStore.asciiGutter(Array("hello".utf8)), "hello")
        XCTAssertEqual(HexStore.hexColumns([0x68, 0x69]).hasPrefix("68 69"), true)
    }

    // ResourceStore classifies a text vs binary resource through the live engine.
    @MainActor
    func testResourceStoreClassifies() async throws {
        let engine = EngineClient.shared
        await engine.start()
        guard case .connected = engine.state else { return XCTFail("no engine") }
        await engine.load(paths: [TreeStoreTests.fixturePath()])
        let asm = engine.assemblies.first!.id
        let folder = await engine.children(of: asm).first { $0.kind == "resfolder" }!
        let kids = await engine.children(of: folder.id)

        let textStore = ResourceStore(engine: engine)
        textStore.load(kids.first { $0.label == "greeting.txt" }!.id)
        for _ in 0..<100 where textStore.result == nil { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertEqual(textStore.result?.contentType, "text")
        XCTAssertEqual(textStore.result?.text, "hello-resource")

        let binStore = ResourceStore(engine: engine)
        binStore.load(kids.first { $0.label == "blob.bin" }!.id)
        for _ in 0..<100 where binStore.result == nil { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertEqual(binStore.result?.contentType, "binary")
    }
}
