import SwiftUI
import AppKit

/// Read-only TextKit 2 code view with lightweight C# syntax highlighting and
/// scroll-to-line for member navigation. (Engine-emitted token spans with
/// clickable references remain a later plan.)
struct CodeTextView: NSViewRepresentable {
    let text: String
    var scrollToLine: Int? = nil
    private let font = NSFont.monospacedSystemFont(ofSize: 12.5, weight: .regular)

    func makeCoordinator() -> Coordinator { Coordinator() }
    final class Coordinator { var lastText = ""; var lastScroll: Int? }

    func makeNSView(context: Context) -> NSScrollView {
        let scroll = NSTextView.scrollableTextView()
        guard let tv = scroll.documentView as? NSTextView else { return scroll }
        tv.isEditable = false
        tv.isSelectable = true
        tv.textContainerInset = NSSize(width: 8, height: 8)
        tv.backgroundColor = .textBackgroundColor
        apply(text, to: tv)
        context.coordinator.lastText = text
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        guard let tv = scroll.documentView as? NSTextView else { return }
        if context.coordinator.lastText != text {
            apply(text, to: tv)
            context.coordinator.lastText = text
            context.coordinator.lastScroll = nil
        }
        if let line = scrollToLine, line != context.coordinator.lastScroll {
            context.coordinator.lastScroll = line
            // Defer so layout is settled (esp. right after setting new text).
            DispatchQueue.main.async { jump(to: line, in: tv) }
        }
    }

    private func apply(_ text: String, to tv: NSTextView) {
        tv.textStorage?.setAttributedString(CSharpHighlighter.attributed(text, font: font))
        tv.font = font
    }

    private func jump(to target: Int, in tv: NSTextView) {
        guard target >= 1 else { return }
        let ns = tv.string as NSString
        var lineNo = 1
        var found: NSRange?
        ns.enumerateSubstrings(in: NSRange(location: 0, length: ns.length),
                               options: [.byLines, .substringNotRequired]) { _, range, _, stop in
            if lineNo == target { found = range; stop.pointee = true }
            lineNo += 1
        }
        guard let r = found, let lm = tv.layoutManager, let tc = tv.textContainer,
              let clip = tv.enclosingScrollView?.contentView else { return }
        let glyphRange = lm.glyphRange(forCharacterRange: r, actualCharacterRange: nil)
        let rect = lm.boundingRect(forGlyphRange: glyphRange, in: tc)
        // Put the target line near the top of the viewport.
        let y = max(0, rect.origin.y + tv.textContainerInset.height - 8)
        clip.scroll(to: NSPoint(x: 0, y: y))
        tv.enclosingScrollView?.reflectScrolledClipView(clip)
        tv.setSelectedRange(NSRange(location: r.location, length: 0))
    }
}
