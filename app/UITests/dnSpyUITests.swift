import XCTest

/// Placeholder UI-test target.
///
/// `project.yml` declares a `dnSpyUITests` (`bundle.ui-testing`) target whose
/// `sources` path is `UITests`. xcodegen validates that source directories
/// exist, so this file gives the target a real source so the project can be
/// generated and built. UI tests are added in a later milestone.
final class dnSpyUITests: XCTestCase {
    func testPlaceholder() throws {
        XCTAssertTrue(true)
    }
}
