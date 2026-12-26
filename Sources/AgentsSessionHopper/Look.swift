import PadinaDesignSystem
import SwiftUI

/// What the design system (PadinaDesignSystem) has no part for: this app's accent and the usage bar. Colours, type, buttons and cards
/// come from the package.
enum Look {
    /// The shared look with the violet of the app's icon.
    static let theme = PDTheme(accent: PDAccent(light: 0x5A3DBE, dark: 0xC4B5FB))

    /// Words that say something worked, wants a look, or is wrong.
    static let good = theme.tone(.ready).ink, warn = theme.tone(.turn).ink, bad = theme.tone(.fix).ink
}

extension View {
    /// The root of an app window or sheet: rounded type for the system's own controls, the accent, the package's background and system
    /// tooltips. Rounded wins over a font's own design, so commands and prompts say `.fontDesign(nil)`.
    func windowLook() -> some View {
        fontDesign(.rounded).tint(Look.theme.accent)
            .scrollContentBackground(.hidden).background(Look.theme.window)
            .environment(\.pdTheme, Look.theme).environment(\.pdFloats, .system)
    }
}

/// Usage as a bar. The colour only repeats what the words next to it say.
struct UsageBar: View {
    let percent: Double
    let role: PDRole
    var height: CGFloat = 6
    @Environment(\.pdTheme) private var theme

    var body: some View {
        GeometryReader { geo in
            Capsule().fill(theme.stroke)
                .overlay(alignment: .leading) {
                    Capsule().fill(theme.tone(role).circle)
                        .overlay(Capsule().strokeBorder(theme.ink.opacity(0.35), lineWidth: 0.5))
                        .frame(width: max(height, geo.size.width * min(max(percent, 0), 100) / 100))
                        .opacity(percent > 0 ? 1 : 0)
                }
        }
        .frame(height: height)
        .accessibilityHidden(true)
    }
}
