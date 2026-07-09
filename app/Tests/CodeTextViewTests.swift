import XCTest
import AppKit
@testable import dnSpy

final class CodeTextViewTests: XCTestCase {
    func testRefTargetAtIndex() {
        let text = "class Foo"
        let result = DecompileResult(language: "csharp", text: text, members: [],
            colors: [ColorRun(start: 0, len: 5, kind: "keyword")],
            refs: [RefRun(start: 6, len: 3, target: "type:0:2", name: "Foo")])
        let font = NSFont.monospacedSystemFont(ofSize: 12, weight: .regular)
        let s = CodeAttributedBuilder.build(result, font: font)
        // The ⌘-click hit-test uses the same attribute lookup:
        XCTAssertEqual(s.attribute(CodeAttributedBuilder.refAttributeName, at: 7, effectiveRange: nil) as? String, "type:0:2")
        XCTAssertNil(s.attribute(CodeAttributedBuilder.refAttributeName, at: 0, effectiveRange: nil))
    }
}
