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
}
