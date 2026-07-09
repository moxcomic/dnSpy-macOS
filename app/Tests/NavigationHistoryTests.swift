import XCTest
@testable import dnSpy

final class NavigationHistoryTests: XCTestCase {
    @MainActor
    func testBackForward() {
        let h = NavigationHistory()
        h.visit("a"); h.visit("b"); h.visit("c")
        XCTAssertTrue(h.canBack); XCTAssertFalse(h.canForward)
        XCTAssertEqual(h.goBack(), "b")
        XCTAssertEqual(h.goBack(), "a")
        XCTAssertFalse(h.canBack); XCTAssertTrue(h.canForward)
        XCTAssertEqual(h.goForward(), "b")
    }
}
