import AppKit

/// A left gutter drawing a red dot per breakpoint line (filled = bound+enabled, hollow = unbound/disabled)
/// and toggling a breakpoint on click. Lives on the code view's NSScrollView vertical ruler.
final class BreakpointRuler: NSRulerView {
    var breakpointLines: [Int: Bool] = [:] { didSet { needsDisplay = true } }
    var onToggle: (Int) -> Void = { _ in }

    override func drawHashMarksAndLabels(in rect: NSRect) {
        guard let tv = clientView as? NSTextView, let lm = tv.layoutManager, let tc = tv.textContainer else { return }
        NSColor.controlBackgroundColor.setFill(); bounds.fill()
        let inset = tv.textContainerInset.height
        let scrollY = scrollView?.contentView.bounds.origin.y ?? 0
        for (line, bound) in breakpointLines {
            guard let cr = charRange(forLine: line, in: tv) else { continue }
            let g = lm.boundingRect(forGlyphRange: lm.glyphRange(forCharacterRange: cr, actualCharacterRange: nil), in: tc)
            let y = g.midY + inset - scrollY                     // text Y → ruler Y (scroll-adjusted)
            if y < rect.minY - 8 || y > rect.maxY + 8 { continue }
            let d: CGFloat = 9, x = (bounds.width - d) / 2
            let dot = NSBezierPath(ovalIn: NSRect(x: x, y: y - d / 2, width: d, height: d))
            NSColor.systemRed.setStroke(); dot.lineWidth = 1.5; dot.stroke()
            if bound { NSColor.systemRed.setFill(); dot.fill() }
        }
    }

    override func mouseDown(with event: NSEvent) {
        guard let tv = clientView as? NSTextView else { return }
        let p = convert(event.locationInWindow, from: nil)
        let scrollY = scrollView?.contentView.bounds.origin.y ?? 0
        // verify: RefClickTextView passes view coords (inset-inclusive) straight to characterIndexForInsertion(at:),
        // so this "- inset" may be off by textContainerInset.height (~8pt). Confirm click↔line alignment after Task 4 installs the ruler.
        let textY = p.y + scrollY - tv.textContainerInset.height
        let idx = tv.characterIndexForInsertion(at: NSPoint(x: 4, y: textY))
        let line = lineNumber(forCharIndex: idx, in: tv)
        if line >= 1 { onToggle(line) }
    }

    private func charRange(forLine target: Int, in tv: NSTextView) -> NSRange? {
        let ns = tv.string as NSString; var n = 1; var found: NSRange?
        ns.enumerateSubstrings(in: NSRange(location: 0, length: ns.length),
                               options: [.byLines, .substringNotRequired]) { _, r, _, stop in
            if n == target { found = r; stop.pointee = true }; n += 1
        }
        return found
    }
    private func lineNumber(forCharIndex idx: Int, in tv: NSTextView) -> Int {
        let ns = tv.string as NSString; var n = 1; var result = -1
        ns.enumerateSubstrings(in: NSRange(location: 0, length: ns.length),
                               options: [.byLines, .substringNotRequired]) { _, r, _, stop in
            if idx >= r.location && idx <= r.location + r.length { result = n; stop.pointee = true }; n += 1
        }
        return result
    }
}
