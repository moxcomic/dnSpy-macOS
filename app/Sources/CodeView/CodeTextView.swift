import SwiftUI
import AppKit

/// Read-only TextKit code view: engine-colored, member-line scroll, and ⌘-click reference navigation.
struct CodeTextView: NSViewRepresentable {
    let result: DecompileResult?
    var scrollToLine: Int?
    var onNavigate: (String) -> Void = { _ in }
    var typeNodeId: String?
    var breakpointLines: [Int: Bool] = [:]
    var onToggleBreakpoint: (Int) -> Void = { _ in }
    var highlightLine: Int?
    private let font = NSFont.monospacedSystemFont(ofSize: 12.5, weight: .regular)

    func makeCoordinator() -> Coordinator { Coordinator(onNavigate: onNavigate) }
    final class Coordinator {
        var onNavigate: (String) -> Void
        var onToggleBreakpoint: (Int) -> Void = { _ in }
        var ruler: BreakpointRuler?
        var scrollObserver: NSObjectProtocol?
        var lastText = "\u{1}"; var lastScroll: Int?
        init(onNavigate: @escaping (String) -> Void) { self.onNavigate = onNavigate }
    }

    func makeNSView(context: Context) -> NSScrollView {
        let scroll = RefClickTextView.scrollable()
        if let tv = scroll.documentView as? RefClickTextView {
            tv.isEditable = false; tv.isSelectable = true
            tv.textContainerInset = NSSize(width: 8, height: 8)
            tv.backgroundColor = .textBackgroundColor
            tv.onNavigate = { [weak coordinator = context.coordinator] in coordinator?.onNavigate($0) }
            apply(to: tv)
            context.coordinator.lastText = result?.text ?? ""
        }
        // Install the breakpoint gutter on the scroll view's vertical ruler.
        context.coordinator.onToggleBreakpoint = onToggleBreakpoint
        scroll.hasVerticalRuler = true
        let ruler = BreakpointRuler(scrollView: scroll, orientation: .verticalRuler)
        ruler.clientView = scroll.documentView
        ruler.ruleThickness = 16
        ruler.onToggle = { [weak coordinator = context.coordinator] line in coordinator?.onToggleBreakpoint(line) }
        scroll.verticalRulerView = ruler
        scroll.rulersVisible = true
        context.coordinator.ruler = ruler
        // Redraw the ruler as the text scrolls.
        scroll.contentView.postsBoundsChangedNotifications = true
        context.coordinator.scrollObserver = NotificationCenter.default.addObserver(
            forName: NSView.boundsDidChangeNotification, object: scroll.contentView, queue: .main) { [weak ruler] _ in
            MainActor.assumeIsolated { ruler?.needsDisplay = true }   // queue is .main, so this always runs on the main actor
        }
        return scroll
    }

    static func dismantleNSView(_ nsView: NSScrollView, coordinator: Coordinator) {
        if let o = coordinator.scrollObserver { NotificationCenter.default.removeObserver(o); coordinator.scrollObserver = nil }
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        guard let tv = scroll.documentView as? RefClickTextView else { return }
        context.coordinator.onNavigate = onNavigate
        tv.onNavigate = { [weak coordinator = context.coordinator] in coordinator?.onNavigate($0) }
        let text = result?.text ?? ""
        if context.coordinator.lastText != text {
            apply(to: tv); context.coordinator.lastText = text; context.coordinator.lastScroll = nil
        }
        if let line = scrollToLine, line != context.coordinator.lastScroll {
            context.coordinator.lastScroll = line
            DispatchQueue.main.async { jump(to: line, in: tv) }
        }
        context.coordinator.onToggleBreakpoint = onToggleBreakpoint
        if context.coordinator.ruler?.breakpointLines != breakpointLines {
            context.coordinator.ruler?.breakpointLines = breakpointLines
        }
        if tv.highlightLine != highlightLine { tv.highlightLine = highlightLine }
    }

    private func apply(to tv: NSTextView) {
        if let result { tv.textStorage?.setAttributedString(CodeAttributedBuilder.build(result, font: font)) }
        else { tv.textStorage?.setAttributedString(NSAttributedString()) }
        tv.font = font
    }

    private func jump(to target: Int, in tv: NSTextView) {
        guard target >= 1 else { return }
        let ns = tv.string as NSString
        var lineNo = 1; var found: NSRange?
        ns.enumerateSubstrings(in: NSRange(location: 0, length: ns.length),
                               options: [.byLines, .substringNotRequired]) { _, range, _, stop in
            if lineNo == target { found = range; stop.pointee = true }; lineNo += 1
        }
        guard let r = found, let lm = tv.layoutManager, let tc = tv.textContainer,
              let clip = tv.enclosingScrollView?.contentView else { return }
        let rect = lm.boundingRect(forGlyphRange: lm.glyphRange(forCharacterRange: r, actualCharacterRange: nil), in: tc)
        clip.scroll(to: NSPoint(x: 0, y: max(0, rect.origin.y + tv.textContainerInset.height - 8)))
        tv.enclosingScrollView?.reflectScrolledClipView(clip)
        tv.setSelectedRange(NSRange(location: r.location, length: 0))
    }
}

/// NSTextView that navigates on ⌘-click of a reference run.
final class RefClickTextView: NSTextView {
    var onNavigate: (String) -> Void = { _ in }
    var highlightLine: Int? { didSet { needsDisplay = true } }

    override func drawBackground(in rect: NSRect) {
        super.drawBackground(in: rect)
        guard let line = highlightLine, let lm = layoutManager, let tc = textContainer else { return }
        let ns = string as NSString; var n = 1; var found: NSRange?
        ns.enumerateSubstrings(in: NSRange(location: 0, length: ns.length),
                               options: [.byLines, .substringNotRequired]) { _, r, _, stop in
            if n == line { found = r; stop.pointee = true }; n += 1
        }
        guard let cr = found else { return }
        var g = lm.boundingRect(forGlyphRange: lm.glyphRange(forCharacterRange: cr, actualCharacterRange: nil), in: tc)
        g.origin.x = 0; g.size.width = bounds.width; g = g.offsetBy(dx: 0, dy: textContainerInset.height)
        NSColor.systemYellow.withAlphaComponent(0.20).setFill(); g.fill()
    }

    static func scrollable() -> NSScrollView {
        let scroll = NSScrollView()
        scroll.hasVerticalScroller = true
        let tv = RefClickTextView(frame: .zero)
        tv.isVerticallyResizable = true; tv.isHorizontallyResizable = false
        tv.autoresizingMask = [.width]
        tv.textContainer?.widthTracksTextView = true
        scroll.documentView = tv
        return scroll
    }

    override func mouseDown(with event: NSEvent) {
        if event.modifierFlags.contains(.command) {
            let point = convert(event.locationInWindow, from: nil)
            let idx = characterIndexForInsertion(at: point)
            if idx >= 0, idx < (string as NSString).length,
               let target = textStorage?.attribute(CodeAttributedBuilder.refAttributeName, at: idx, effectiveRange: nil) as? String {
                onNavigate(target); return
            }
        }
        super.mouseDown(with: event)
    }
}
