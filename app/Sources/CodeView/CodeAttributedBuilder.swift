import AppKit

/// Builds a highlighted, reference-annotated NSAttributedString from an engine DecompileResult.
enum CodeAttributedBuilder {
    /// Attribute carrying a ref target nodeId (String) on clickable reference runs.
    static let refAttributeName = NSAttributedString.Key("dnspy.refTarget")

    private static func dyn(_ light: NSColor, _ dark: NSColor) -> NSColor {
        NSColor(name: nil) { $0.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua ? dark : light }
    }
    private static let palette: [String: NSColor] = [
        "keyword":     dyn(NSColor(srgbRed: 0.61, green: 0.14, blue: 0.58, alpha: 1), NSColor(srgbRed: 1.00, green: 0.48, blue: 0.70, alpha: 1)),
        "type":        dyn(NSColor(srgbRed: 0.04, green: 0.42, blue: 0.51, alpha: 1), NSColor(srgbRed: 0.36, green: 0.85, blue: 1.00, alpha: 1)),
        "method":      dyn(NSColor(srgbRed: 0.22, green: 0.50, blue: 0.54, alpha: 1), NSColor(srgbRed: 0.40, green: 0.72, blue: 0.78, alpha: 1)),
        "field":       dyn(NSColor(srgbRed: 0.16, green: 0.44, blue: 0.66, alpha: 1), NSColor(srgbRed: 0.42, green: 0.73, blue: 0.92, alpha: 1)),
        "property":    dyn(NSColor(srgbRed: 0.16, green: 0.44, blue: 0.66, alpha: 1), NSColor(srgbRed: 0.42, green: 0.73, blue: 0.92, alpha: 1)),
        "event":       dyn(NSColor(srgbRed: 0.16, green: 0.44, blue: 0.66, alpha: 1), NSColor(srgbRed: 0.42, green: 0.73, blue: 0.92, alpha: 1)),
        "string":      dyn(NSColor(srgbRed: 0.77, green: 0.10, blue: 0.09, alpha: 1), NSColor(srgbRed: 1.00, green: 0.51, blue: 0.44, alpha: 1)),
        "comment":     dyn(NSColor(srgbRed: 0.36, green: 0.42, blue: 0.47, alpha: 1), NSColor(srgbRed: 0.49, green: 0.54, blue: 0.58, alpha: 1)),
        "number":      dyn(NSColor(srgbRed: 0.11, green: 0.00, blue: 0.81, alpha: 1), NSColor(srgbRed: 0.85, green: 0.79, blue: 0.49, alpha: 1)),
        "il-opcode":   dyn(NSColor(srgbRed: 0.13, green: 0.31, blue: 0.54, alpha: 1), NSColor(srgbRed: 0.55, green: 0.75, blue: 1.00, alpha: 1)),
        "il-directive":dyn(NSColor(srgbRed: 0.61, green: 0.14, blue: 0.58, alpha: 1), NSColor(srgbRed: 1.00, green: 0.48, blue: 0.70, alpha: 1)),
    ]

    static func build(_ result: DecompileResult, font: NSFont) -> NSAttributedString {
        let out = NSMutableAttributedString(string: result.text,
            attributes: [.font: font, .foregroundColor: NSColor.textColor])
        let n = (result.text as NSString).length
        for c in result.colors where c.len > 0 && c.start >= 0 && c.start + c.len <= n {
            if let color = palette[c.kind] {
                out.addAttribute(.foregroundColor, value: color, range: NSRange(location: c.start, length: c.len))
            }
        }
        for r in result.refs where r.len > 0 && r.start >= 0 && r.start + r.len <= n {
            if let target = r.target {
                out.addAttribute(refAttributeName, value: target, range: NSRange(location: r.start, length: r.len))
            }
        }
        return out
    }
}
