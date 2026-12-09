import AppKit
import SwiftUI

// Pop-up kit, part 1 of 2 (with PopupStyles.swift): app-neutral, meant to be copied unchanged into other apps.
// A theme is every colour, material, stroke, font and radius the shapes use. Adding a theme = one more `static let`
// below plus its entry in `all`; renders and the contrast test pick it up from `all`.

/// How much a pop-up asks for attention. Picks the signal hue; the shape also shows a symbol and a word, so the
/// level is never carried by colour alone.
enum PopupLevel: CaseIterable, Sendable { case info, warn, critical }

struct PopupTheme: Identifiable, Sendable {
    var id: String
    // Surfaces
    var material: Material              // glass under the ink tint
    var ink: Color                      // tint over the material
    var opaqueSurface: Color            // fill under Increase Contrast / Reduce Transparency
    var contrastBackground: Color       // the solid colour the glass reads as, for contrast checks
    var islandFill: Color
    // Text
    var primaryText: Color
    var secondaryText: Color
    var islandText: Color
    // Edges and shadows
    var stroke: Color                   // Hairline's edge
    var softStroke: Color               // Capsule's edge
    var strokeWidth: CGFloat
    var contrastStrokeWidth: CGFloat
    var shadow: Color
    var islandShadow: Color
    // Signal hues (deep in light mode, bright in dark mode) and the text on a filled signal button
    var good: Color                     // a usage bar with room
    var info: Color
    var warn: Color
    var critical: Color
    var onSignal: Color
    // Buttons
    var softFill: Color                 // non-filled buttons
    var buttonHover: Color
    var plainHover: Color
    // Type (none under 11 pt)
    var title: Font
    var titleStrong: Font
    var titleCompact: Font
    var body: Font
    var meta: Font
    var stateWord: Font
    var compactWord: Font
    var symbol: Font
    var stateSymbol: Font
    var islandSymbol: Font
    var caption: Font
    var badgeLarge: Font
    var badgeLargeOpaque: Font
    var badgeMedium: Font
    var badgeSmall: Font
    var badgeUnit: Font
    var button: Font
    var plainButton: Font
    // Corner radii
    var cardRadius: CGFloat
    var capsuleRadius: CGFloat
    var islandRadius: CGFloat
    var islandRadiusCollapsed: CGFloat
    var controlRadius: CGFloat

    func signal(_ level: PopupLevel) -> Color {
        switch level {
        case .info: info
        case .warn: warn
        case .critical: critical
        }
    }

    /// Every theme: renders and the contrast test loop over this list.
    static let all: [PopupTheme] = [.nativeGlass]

    /// "Native Glass" (MeetAlert's values): an ink-tinted material card, one signal hue per level.
    /// Light contrast is measured on #ECECEC (windowBackgroundColor), dark on the ink colour.
    static let nativeGlass = PopupTheme(
        id: "native-glass",
        material: .regularMaterial,
        ink: dyn(light: rgb(1, 1, 1, 0.45), dark: rgb(0.05, 0.07, 0.13, 0.55)),
        opaqueSurface: Color(nsColor: .windowBackgroundColor),
        contrastBackground: dyn(light: rgb(0.925, 0.925, 0.925), dark: rgb(0.05, 0.07, 0.13)),
        islandFill: .black,
        primaryText: .primary,
        secondaryText: dyn(light: rgb(0, 0, 0, 0.62), dark: rgb(1, 1, 1, 0.6)),  // ≥ 4.5:1, unlike .secondary on #ECECEC
        islandText: .white,
        stroke: Color.secondary.opacity(0.35),
        softStroke: Color.primary.opacity(0.12),
        strokeWidth: 1,
        contrastStrokeWidth: 2,
        shadow: .black.opacity(0.3),
        islandShadow: .black.opacity(0.45),
        good: dyn(light: rgb(0.10, 0.50, 0.22), dark: rgb(0.30, 0.85, 0.45)),        // #1A8038 / #4DD973
        info: dyn(light: rgb(0.00, 0.416, 0.522), dark: rgb(0.24, 0.88, 1.00),         // #006A85 / #3DE1FF
                  hcLight: rgb(0.00, 0.35, 0.44), hcDark: rgb(0.50, 0.92, 1.00)),
        warn: dyn(light: rgb(0.60, 0.36, 0.00), dark: rgb(1.00, 0.70, 0.14),           // #9A5B00 / #FFB224
                  hcLight: rgb(0.48, 0.28, 0.00), hcDark: rgb(1.00, 0.78, 0.39)),
        critical: dyn(light: rgb(0.77, 0.12, 0.09), dark: rgb(1.00, 0.35, 0.31),       // #C41E17 / #FF5A4E
                      hcLight: rgb(0.62, 0.08, 0.06), hcDark: rgb(1.00, 0.54, 0.50)),
        onSignal: dyn(light: .white, dark: rgb(0.05, 0.07, 0.13)),
        softFill: Color.primary.opacity(0.08),
        buttonHover: Color.primary.opacity(0.14),
        plainHover: Color.primary.opacity(0.08),
        title: .system(size: 15, weight: .medium),
        titleStrong: .system(size: 15, weight: .semibold),
        titleCompact: .system(size: 13, weight: .semibold),
        body: .system(size: 13),
        meta: .system(size: 12),
        stateWord: .system(size: 12, weight: .semibold, design: .rounded),
        compactWord: .system(size: 11, weight: .semibold, design: .rounded),
        symbol: .system(size: 15, weight: .semibold),
        stateSymbol: .system(size: 12, weight: .semibold),
        islandSymbol: .system(size: 14, weight: .semibold),
        caption: .system(size: 11, weight: .medium),
        badgeLarge: .system(size: 40, weight: .thin, design: .rounded).monospacedDigit(),
        badgeLargeOpaque: .system(size: 40, weight: .regular, design: .rounded).monospacedDigit(),
        badgeMedium: .system(size: 21, weight: .semibold, design: .rounded).monospacedDigit(),
        badgeSmall: .system(size: 18, weight: .semibold, design: .rounded).monospacedDigit(),
        badgeUnit: .system(size: 11, weight: .medium, design: .rounded),
        button: .system(size: 13, weight: .semibold),
        plainButton: .system(size: 13, weight: .medium),
        cardRadius: 10,
        capsuleRadius: 28,
        islandRadius: 22,
        islandRadiusCollapsed: 20,
        controlRadius: 6)
}

extension EnvironmentValues {
    @Entry var popupTheme: PopupTheme = .nativeGlass
}

/// One dynamic colour from a light/dark pair (plus optional Increase Contrast variants), flipping with the appearance.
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

private func rgb(_ r: CGFloat, _ g: CGFloat, _ b: CGFloat, _ a: CGFloat = 1) -> NSColor {
    NSColor(srgbRed: r, green: g, blue: b, alpha: a)
}
