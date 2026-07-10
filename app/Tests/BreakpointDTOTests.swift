import XCTest
@testable import dnSpy

final class BreakpointDTOTests: XCTestCase {
    func testDebugFrameDecodesLine() throws {
        let json = #"{"index":0,"method":"Work","location":"Debuggee!Work +IL_0000","nodeId":"member:0:100663297","line":6}"#
        let f = try JSONDecoder().decode(DebugFrame.self, from: Data(json.utf8))
        XCTAssertEqual(f.line, 6)
        XCTAssertEqual(f.method, "Work")
    }
    func testBreakpointDecodes() throws {
        let json = #"{"id":1,"resolvedLine":6,"bound":true}"#
        let b = try JSONDecoder().decode(Breakpoint.self, from: Data(json.utf8))
        XCTAssertEqual(b.id, 1); XCTAssertEqual(b.resolvedLine, 6); XCTAssertTrue(b.bound)
    }
    // Pins the tolerant decoder: an absent `line` (older engine JSON) defaults to the -1 "unmapped" sentinel.
    func testDebugFrameDefaultsMissingLineToMinusOne() throws {
        let json = #"{"index":0,"method":"X","location":"L","nodeId":null}"#
        let f = try JSONDecoder().decode(DebugFrame.self, from: Data(json.utf8))
        XCTAssertEqual(f.line, -1)
    }
}
