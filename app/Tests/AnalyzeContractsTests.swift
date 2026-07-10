import XCTest
@testable import dnSpy

/// The analyze DTOs decode the engine's camelCase JSON wire format.
final class AnalyzeContractsTests: XCTestCase {
    func testDecodeAnalyzeResponse() throws {
        let json = """
        {"results":[{"nodeId":"member:0:100663297","kind":"method","label":"Tick()","context":"Sample.Game.PlayerController"}]}
        """.data(using: .utf8)!
        let decoded = try JSONDecoder().decode(AnalyzeResponse.self, from: json)
        XCTAssertEqual(decoded.results.count, 1)
        let r = decoded.results[0]
        XCTAssertEqual(r.nodeId, "member:0:100663297")
        XCTAssertEqual(r.kind, "method")
        XCTAssertEqual(r.label, "Tick()")
        XCTAssertEqual(r.context, "Sample.Game.PlayerController")
    }
}
