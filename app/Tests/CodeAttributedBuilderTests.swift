import XCTest
import AppKit
@testable import dnSpy

final class CodeAttributedBuilderTests: XCTestCase {
    func testColorsAndRefsApplied() {
        // "class Foo" — color the keyword, make "Foo" a ref.
        let text = "class Foo"
        let result = DecompileResult(
            language: "csharp", text: text,
            members: [],
            colors: [ColorRun(start: 0, len: 5, kind: "keyword")],
            refs: [RefRun(start: 6, len: 3, target: "type:0:33554434", name: "Foo")])
        let font = NSFont.monospacedSystemFont(ofSize: 12, weight: .regular)
        let s = CodeAttributedBuilder.build(result, font: font)

        let kwColor = s.attribute(.foregroundColor, at: 0, effectiveRange: nil) as? NSColor
        XCTAssertNotEqual(kwColor, NSColor.textColor)
        let target = s.attribute(CodeAttributedBuilder.refAttributeName, at: 6, effectiveRange: nil) as? String
        XCTAssertEqual(target, "type:0:33554434")
    }
}
