import AppKit

/// Lightweight single-pass C# syntax highlighter for the decompiled code view.
/// Colors are adaptive (light/dark) using the Xcode-inspired palette from the
/// approved appearance mockup. The richer engine-emitted token spans with
/// clickable references remain a later plan; this gives immediate syntax colors.
enum CSharpHighlighter {
    private static func dynamic(_ light: NSColor, _ dark: NSColor) -> NSColor {
        NSColor(name: nil) { appearance in
            appearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua ? dark : light
        }
    }

    private static let keywordColor = dynamic(NSColor(srgbRed: 0.61, green: 0.14, blue: 0.58, alpha: 1),
                                              NSColor(srgbRed: 1.00, green: 0.48, blue: 0.70, alpha: 1))
    private static let typeColor    = dynamic(NSColor(srgbRed: 0.04, green: 0.42, blue: 0.51, alpha: 1),
                                              NSColor(srgbRed: 0.36, green: 0.85, blue: 1.00, alpha: 1))
    private static let methodColor  = dynamic(NSColor(srgbRed: 0.22, green: 0.50, blue: 0.54, alpha: 1),
                                              NSColor(srgbRed: 0.40, green: 0.72, blue: 0.78, alpha: 1))
    private static let stringColor  = dynamic(NSColor(srgbRed: 0.77, green: 0.10, blue: 0.09, alpha: 1),
                                              NSColor(srgbRed: 1.00, green: 0.51, blue: 0.44, alpha: 1))
    private static let commentColor = dynamic(NSColor(srgbRed: 0.36, green: 0.42, blue: 0.47, alpha: 1),
                                              NSColor(srgbRed: 0.49, green: 0.54, blue: 0.58, alpha: 1))
    private static let numberColor  = dynamic(NSColor(srgbRed: 0.11, green: 0.00, blue: 0.81, alpha: 1),
                                              NSColor(srgbRed: 0.85, green: 0.79, blue: 0.49, alpha: 1))

    private static let keywords: Set<String> = [
        "abstract","as","base","bool","break","byte","case","catch","char","checked","class","const",
        "continue","decimal","default","delegate","do","double","else","enum","event","explicit","extern",
        "false","finally","fixed","float","for","foreach","goto","if","implicit","in","int","interface",
        "internal","is","lock","long","namespace","new","null","object","operator","out","override","params",
        "private","protected","public","readonly","ref","return","sbyte","sealed","short","sizeof","stackalloc",
        "static","string","struct","switch","this","throw","true","try","typeof","uint","ulong","unchecked",
        "unsafe","ushort","using","virtual","void","volatile","while","var","async","await","dynamic","nameof",
        "when","where","yield","get","set","add","remove","record","init","required","global","partial",
    ]

    static func attributed(_ text: String, font: NSFont) -> NSAttributedString {
        let s = text as NSString
        let n = s.length
        let out = NSMutableAttributedString(string: text, attributes: [
            .font: font, .foregroundColor: NSColor.textColor,
        ])
        func color(_ c: NSColor, _ loc: Int, _ len: Int) {
            if len > 0 { out.addAttribute(.foregroundColor, value: c, range: NSRange(location: loc, length: len)) }
        }

        var i = 0
        while i < n {
            let ch = s.character(at: i)

            // line comment //…
            if ch == 47, i + 1 < n, s.character(at: i + 1) == 47 {
                var j = i + 2
                while j < n && s.character(at: j) != 10 { j += 1 }
                color(commentColor, i, j - i); i = j; continue
            }
            // block comment /* … */
            if ch == 47, i + 1 < n, s.character(at: i + 1) == 42 {
                var j = i + 2
                while j + 1 < n && !(s.character(at: j) == 42 && s.character(at: j + 1) == 47) { j += 1 }
                j = min(n, j + 2)
                color(commentColor, i, j - i); i = j; continue
            }
            // string "…" / @"…" / $"…"
            let isPrefixed = (ch == 64 || ch == 36) && i + 1 < n && s.character(at: i + 1) == 34
            if ch == 34 || isPrefixed {
                let start = i
                let verbatim = (ch == 64)
                if isPrefixed { i += 1 }          // skip @ or $
                i += 1                             // opening quote
                while i < n {
                    let d = s.character(at: i)
                    if d == 92 && !verbatim { i += 2; continue }   // \ escape
                    if d == 34 { i += 1; break }
                    i += 1
                }
                color(stringColor, start, i - start); continue
            }
            // char literal '…'
            if ch == 39 {
                let start = i; i += 1
                while i < n {
                    let d = s.character(at: i)
                    if d == 92 { i += 2; continue }
                    if d == 39 { i += 1; break }
                    i += 1
                }
                color(stringColor, start, i - start); continue
            }
            // number literal
            if isDigit(ch) {
                let start = i
                while i < n {
                    let cc = s.character(at: i)
                    if isDigit(cc) || cc == 46 || cc == 95 || isHexOrNumericSuffix(cc) { i += 1 } else { break }
                }
                color(numberColor, start, i - start); continue
            }
            // identifier → keyword / type / method
            if isIdentStart(ch) {
                let start = i
                while i < n && isIdentPart(s.character(at: i)) { i += 1 }
                let word = s.substring(with: NSRange(location: start, length: i - start))
                if keywords.contains(word) {
                    color(keywordColor, start, i - start)
                } else if word.first?.isUppercase == true {
                    // PascalCase followed by '(' reads as a method call/decl; otherwise a type
                    color(i < n && s.character(at: i) == 40 ? methodColor : typeColor, start, i - start)
                }
                continue
            }
            i += 1
        }
        return out
    }

    private static func isDigit(_ c: unichar) -> Bool { c >= 48 && c <= 57 }
    private static func isIdentStart(_ c: unichar) -> Bool {
        (c >= 65 && c <= 90) || (c >= 97 && c <= 122) || c == 95
    }
    private static func isIdentPart(_ c: unichar) -> Bool { isIdentStart(c) || isDigit(c) }
    private static func isHexOrNumericSuffix(_ c: unichar) -> Bool {
        // a-f/A-F (hex), x/X, plus f/d/m/l/u suffixes and e/E exponent
        (c >= 97 && c <= 102) || (c >= 65 && c <= 70) || c == 120 || c == 88
    }
}
