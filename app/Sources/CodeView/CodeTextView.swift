import SwiftUI
import AppKit

/// Read-only TextKit 2 code view with lightweight C# syntax highlighting.
/// (Engine-emitted token spans with clickable references remain a later plan.)
struct CodeTextView: NSViewRepresentable {
    let text: String
    private let font = NSFont.monospacedSystemFont(ofSize: 12.5, weight: .regular)

    func makeNSView(context: Context) -> NSScrollView {
        let scroll = NSTextView.scrollableTextView()
        guard let textView = scroll.documentView as? NSTextView else { return scroll }
        textView.isEditable = false
        textView.isSelectable = true
        textView.textContainerInset = NSSize(width: 8, height: 8)
        textView.backgroundColor = .textBackgroundColor
        apply(text, to: textView)
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        guard let textView = scroll.documentView as? NSTextView else { return }
        if textView.string != text { apply(text, to: textView) }
    }

    private func apply(_ text: String, to textView: NSTextView) {
        textView.textStorage?.setAttributedString(CSharpHighlighter.attributed(text, font: font))
        textView.font = font
    }
}
