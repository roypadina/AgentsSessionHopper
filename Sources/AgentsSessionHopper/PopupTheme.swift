import AppKit
import SwiftUI

/// One dynamic colour from a light/dark pair (plus optional Increase Contrast variants), so every Color below
/// flips with the appearance on its own.
private func dyn(light: NSColor, dark: NSColor, hcLight: NSColor? = nil, hcDark: NSColor? = nil) -> Color {
    Color(nsColor: NSColor(name: nil) {
        switch $0.bestMatch(from: [.aqua, .darkAqua, .accessibilityHighContrastAqua, .accessibilityHighContrastDarkAqua]) {
        case .darkAqua: dark
        case .accessibilityHighContrastAqua: hcLight ?? light
        case .accessibilityHighContrastDarkAqua: hcDark ?? dark
        default: light
        }
    })
}

/// Pop-up look ("Native Glass", the same values as MeetAlert's alert panel): one signal hue per tone over an ink
/// base. Light contrast is measured on #ECECEC (windowBackgroundColor, the Increase Contrast fill).
enum PopupTheme {
    /// Panel base tint over .regularMaterial.
    static let ink = dyn(light: NSColor(red: 1.00, green: 1.00, blue: 1.00, alpha: 0.45),
                         dark: NSColor(red: 0.05, green: 0.07, blue: 0.13, alpha: 0.55))

    /// Signal hues. Dark variants are bright (on dark ink), light variants deep (on near-white). Text on a signal fill uses `onSignal`.
    static let info = dyn(light: NSColor(red: 0.00, green: 0.416, blue: 0.522, alpha: 1), // #006A85  5.2:1 on #ECECEC
                          dark: NSColor(red: 0.24, green: 0.88, blue: 1.00, alpha: 1),     // #3DE1FF 12.4:1 on ink
                          hcLight: NSColor(red: 0.00, green: 0.35, blue: 0.44, alpha: 1),
                          hcDark: NSColor(red: 0.50, green: 0.92, blue: 1.00, alpha: 1))
    static let warn = dyn(light: NSColor(red: 0.60, green: 0.36, blue: 0.00, alpha: 1),  // #9A5B00  4.6:1 on #ECECEC
                          dark: NSColor(red: 1.00, green: 0.70, blue: 0.14, alpha: 1),     // #FFB224 10.1:1 on ink
                          hcLight: NSColor(red: 0.48, green: 0.28, blue: 0.00, alpha: 1),
                          hcDark: NSColor(red: 1.00, green: 0.78, blue: 0.39, alpha: 1))
    static let critical = dyn(light: NSColor(red: 0.77, green: 0.12, blue: 0.09, alpha: 1),  // #C41E17  5.0:1 on #ECECEC
                              dark: NSColor(red: 1.00, green: 0.35, blue: 0.31, alpha: 1),   // #FF5A4E  5.5:1 on ink
                              hcLight: NSColor(red: 0.62, green: 0.08, blue: 0.06, alpha: 1),
                              hcDark: NSColor(red: 1.00, green: 0.54, blue: 0.50, alpha: 1))
    /// Ink text on the bright dark-mode fills (≥6.5:1), white on the deep light-mode fills (≥4.9:1).
    static let onSignal = dyn(light: .white, dark: NSColor(red: 0.05, green: 0.07, blue: 0.13, alpha: 1))

    static let strokeWidth: CGFloat = 1   // hairline edge (2 under Increase Contrast)

    static let meta = Font.system(size: 12, weight: .regular)
    static let state = Font.system(size: 12, weight: .semibold, design: .rounded)
    static let button = Font.system(size: 13, weight: .semibold)
}
