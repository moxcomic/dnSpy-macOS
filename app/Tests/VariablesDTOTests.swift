import XCTest
@testable import dnSpy

final class VariablesDTOTests: XCTestCase {
    func testLocalsResultDecodes() throws {
        let json = #"{"locals":[{"name":"o","value":"{Thing}","type":"Thing","hasChildren":true,"handle":"1/0/R2"}]}"#
        let r = try JSONDecoder().decode(LocalsResult.self, from: Data(json.utf8))
        XCTAssertEqual(r.locals.count, 1)
        let l = r.locals[0]
        XCTAssertEqual(l.name, "o"); XCTAssertEqual(l.value, "{Thing}"); XCTAssertEqual(l.type, "Thing")
        XCTAssertTrue(l.hasChildren); XCTAssertEqual(l.handle, "1/0/R2")
    }
}
