import SwiftUI

// Pop-up kit, part 2 of 2 (with PopupTheme.swift): app-neutral, meant to be copied unchanged into other apps.
// A shape is layout only: every colour, material, font and radius comes from `@Environment(\.popupTheme)`.
// Adding a shape = one `PopupShape` case, its `geometry` entry, and one view in `PopupCard` plus its line in `body`.

/// One button. `id` comes back through `onAction`; the first button is the one filled with the level's hue.
struct PopupButton: Equatable, Sendable {
    var id: String
    var title: String
    var short: String  // compact shapes
    var help: String
}

/// A number drawn large next to the text, e.g. "88" "%" "used".
struct PopupBadge: Equatable, Sendable {
    var value: String
    var unit: String
    var caption: String
    var spoken: String { "\(value) \(unit == "%" ? "percent" : unit) \(caption)" }
}

/// What a pop-up says, in any shape.
struct PopupContent: Equatable, Sendable {
    var level: PopupLevel
    var symbol: String  // SF Symbol next to the state word
    var word: String    // state word, e.g. "NEAR LIMIT"
    var title: String
    var detail: String
    var meta: String?
    var badge: PopupBadge?
    var actions: [PopupButton]
}

enum PopupShape: String, CaseIterable, Sendable {
    case hairline, capsule, island

    var name: String { rawValue.capitalized }

    /// `open`: the card's full size; `collapsed`: its compact size until pointed at or clicked (nil = always open);
    /// `inset`: transparent margin (sides and bottom) for a shape that draws its own shadow or changes size.
    struct Geometry: Equatable {
        var open: CGSize
        var collapsed: CGSize?
        var inset: CGFloat = 0
    }

    func geometry(_ content: PopupContent) -> Geometry {
        switch self {
        case .hairline: Geometry(open: CGSize(width: 560, height: 184))
        case .capsule: Geometry(open: CGSize(width: 580, height: 176), collapsed: CGSize(width: 580, height: 56), inset: 28)
        case .island: Geometry(open: CGSize(width: 560, height: 172), collapsed: CGSize(width: 460, height: 40), inset: 28)  // wide enough for the title
        }
    }

    /// The window: the open card plus its inset. The top edge stays put.
    func panelSize(_ content: PopupContent) -> CGSize {
        let g = geometry(content)
        return CGSize(width: g.open.width + 2 * g.inset, height: g.open.height + g.inset)
    }
}

/// A pop-up in `shape`, centred at the top of its panel-sized frame. `expanded` opens a compact shape; `onHover`
/// reports the pointer (ending 0.3 s after it leaves, so a pass across the edge doesn't flicker).
struct PopupView: View {
    let content: PopupContent
    let shape: PopupShape
    var expanded = false
    var onHover: (Bool) -> Void = { _ in }
    let onAction: (String) -> Void

    var body: some View {
        let g = shape.geometry(content)
        PopupCard(c: content, shape: shape, g: g, expanded: expanded || g.collapsed == nil, onHover: onHover, onAction: onAction)
            .frame(width: g.open.width + 2 * g.inset, height: g.open.height + g.inset, alignment: .top)
    }
}

private struct PopupCard: View {
    let c: PopupContent
    let shape: PopupShape
    let g: PopupShape.Geometry
    let expanded: Bool
    let onHover: (Bool) -> Void
    let onAction: (String) -> Void

    @Environment(\.popupTheme) var theme
    @Environment(\.accessibilityReduceMotion) var reduceMotion
    @Environment(\.colorSchemeContrast) var contrast
    @Environment(\.accessibilityReduceTransparency) var reduceTransparency
    @Environment(\.self) var environment  // Island resolves its hue as dark

    var body: some View {
        switch shape {
        case .hairline: hairline
        case .capsule: capsule
        case .island: island
        }
    }

    var size: CGSize { expanded ? g.open : g.collapsed ?? g.open }
    var opaque: Bool { contrast == .increased || reduceTransparency }
    var openAnimation: Animation? { reduceMotion ? nil : .spring(duration: 0.3) }
    var signal: Color { theme.signal(c.level) }
    /// VoiceOver text for a compact row, e.g. "Near limit, 88 percent used: Work is near its usage limit".
    var spoken: String { "\(c.word.capitalized)\(c.badge.map { ", \($0.spoken)" } ?? ""): \(c.title)" }
}

// MARK: Hairline: a flat card, always open

extension PopupCard {
    var hairline: some View {
        let outline = RoundedRectangle(cornerRadius: theme.cardRadius, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top, spacing: 16) {
                VStack(alignment: .leading, spacing: 0) {
                    stateRow
                    Text(c.title).font(theme.title).lineLimit(2)
                        .padding(.top, 7).padding(.bottom, 3)
                    Text(c.detail).font(theme.body).foregroundStyle(theme.secondaryText).lineLimit(2)
                        .fixedSize(horizontal: false, vertical: true)
                    if let meta = c.meta {
                        Text(meta).font(theme.meta).foregroundStyle(theme.secondaryText).lineLimit(1).padding(.top, 4)
                    }
                }
                Spacer(minLength: 0)
                if let badge = c.badge {
                    VStack(alignment: .trailing, spacing: 3) {
                        Text(badge.value).font(opaque ? theme.badgeLargeOpaque : theme.badgeLarge)
                        Text("\(badge.unit) \(badge.caption)".uppercased()).font(theme.caption).tracking(0.9).foregroundStyle(signal)
                    }
                    .fixedSize()
                    .accessibilityElement(children: .ignore)
                    .accessibilityLabel(badge.spoken)
                }
            }
            Spacer(minLength: 8)
            actions(plain: true).padding(.leading, -8)
        }
        .padding(.horizontal, 20).padding(.top, 16).padding(.bottom, 12)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(surface(outline, edge: theme.stroke))
        .clipShape(outline)
        .modifier(PopupHover(outline: outline, onHover: onHover))
    }
}

// MARK: Capsule: a one-line pill that opens

extension PopupCard {
    var capsule: some View {
        let outline = RoundedRectangle(cornerRadius: theme.capsuleRadius, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 10) {
                HStack(spacing: 8) {
                    Image(systemName: c.symbol).font(theme.symbol)
                    Text(c.word).font(theme.compactWord).tracking(0.9).fixedSize()
                    if let badge = c.badge {
                        HStack(alignment: .firstTextBaseline, spacing: 2) {
                            Text(badge.value).font(theme.badgeMedium)
                            Text(badge.unit).font(theme.badgeUnit)
                        }
                        .fixedSize()
                    }
                }
                .foregroundStyle(signal)
                .accessibilityElement(children: .ignore)
                .accessibilityLabel(spoken)
                Text(c.title).font(theme.titleCompact).lineLimit(1)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .accessibilityHidden(true)
                capsuleButtons
            }
            .frame(height: 56)
            if expanded {
                VStack(alignment: .leading, spacing: 6) {
                    Text(c.detail).font(theme.body).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                    if let meta = c.meta {
                        Text(meta).font(theme.meta).foregroundStyle(theme.secondaryText).lineLimit(1)
                    }
                    if c.actions.count > 1 { actions(skipPrimary: true).padding(.top, 4) }
                }
                .padding(.trailing, 6)
                .padding(.bottom, 14)
                .transition(.opacity)
            }
        }
        .padding(.leading, 18).padding(.trailing, 10)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(surface(outline, edge: theme.softStroke))  // neutral hairline, never the signal hue
        .clipShape(outline)
        .shadow(color: theme.shadow, radius: 14, y: 8)
        .modifier(PopupHover(outline: outline, onHover: onHover))
        .animation(openAnimation, value: expanded)
    }

    /// Top row, both states: the one filled button stays put when the pill opens, so the pointer never loses it.
    /// "…" holds every other button while collapsed and keeps its slot (hidden) when open, where the row takes over.
    private var capsuleButtons: some View {
        HStack(spacing: 6) {
            if let first = c.actions.first {
                Button(first.short) { onAction(first.id) }
                    .buttonStyle(PopupButtonStyle(signal: signal, prominent: true))
                    .help(first.help)
            }
            if c.actions.count > 1 {
                Menu {
                    ForEach(Array(c.actions.dropFirst().enumerated()), id: \.offset) { _, a in
                        Button(a.title) { onAction(a.id) }
                    }
                } label: {
                    Image(systemName: "ellipsis")
                }
                .menuStyle(.button)
                .menuIndicator(.hidden)
                .buttonStyle(PopupButtonStyle(signal: signal))
                .fixedSize()
                .accessibilityLabel("More Actions")
                .help("More actions")
                .opacity(expanded ? 0 : 1)
                .disabled(expanded)
                .accessibilityHidden(expanded)
            }
        }
        .fixedSize()
    }
}

// MARK: Island: a dark tab under the menu bar

extension PopupCard {
    var island: some View {
        let radius = expanded ? theme.islandRadius : theme.islandRadiusCollapsed
        let outline = UnevenRoundedRectangle(topLeadingRadius: 0, bottomLeadingRadius: radius,
                                             bottomTrailingRadius: radius, topTrailingRadius: 0, style: .continuous)
        // SF Symbols tint with the window's appearance, not the view's dark override: resolve the hue as dark.
        var dark = environment
        dark.colorScheme = .dark
        let darkSignal = Color(signal.resolve(in: dark))
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                // Inside Text: a bare Image tints with the window's appearance, not the dark override.
                Text(Image(systemName: c.symbol)).font(theme.islandSymbol)
                Text(c.word).font(theme.stateWord).tracking(0.6).fixedSize()
                if !expanded {  // open, the title has its own line below
                    Text(c.title).font(theme.titleCompact).lineLimit(1)
                        .foregroundStyle(theme.islandText)
                }
                Spacer(minLength: 8)
                if let badge = c.badge {
                    HStack(alignment: .firstTextBaseline, spacing: 2) {
                        Text(badge.value).font(theme.badgeSmall)
                        Text(badge.unit).font(theme.badgeUnit).foregroundStyle(theme.secondaryText)
                    }
                    .fixedSize()
                }
            }
            .foregroundStyle(darkSignal)
            .frame(minHeight: 22)
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(spoken)
            if expanded {
                VStack(alignment: .leading, spacing: 0) {
                    Text(c.title).font(theme.titleStrong).lineLimit(1).padding(.bottom, 3)
                    Text(c.detail).font(theme.body).foregroundStyle(theme.secondaryText).lineLimit(2)
                        .fixedSize(horizontal: false, vertical: true)
                    if let meta = c.meta {
                        Text(meta).font(theme.meta).foregroundStyle(theme.secondaryText).lineLimit(1).padding(.top, 3)
                    }
                    Spacer(minLength: 10)
                    actions(short: true)
                }
                .padding(.top, 6)
                .transition(.opacity)
            }
        }
        .padding(.horizontal, expanded ? 22 : 18)
        .padding(.top, expanded ? 12 : 9)
        .padding(.bottom, expanded ? 16 : 9)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .foregroundStyle(theme.islandText)
        .background(outline.fill(theme.islandFill))
        .clipShape(outline)
        .overlay {
            if contrast == .increased { outline.strokeBorder(theme.islandText, lineWidth: theme.contrastStrokeWidth) }
        }
        .shadow(color: theme.islandShadow, radius: 14, y: 8)
        // Always dark, set in the view (not the window) so offscreen renders match too.
        .environment(\.colorScheme, .dark)
        .modifier(PopupHover(outline: outline, onHover: onHover))
        .animation(openAnimation, value: expanded)
    }
}

// MARK: Shared parts

extension PopupCard {
    var stateRow: some View {
        HStack(spacing: 5) {
            Image(systemName: c.symbol).font(theme.stateSymbol)
            Text(c.word).font(theme.stateWord).tracking(0.6)
        }
        .foregroundStyle(signal)
    }

    /// `skipPrimary`: Capsule keeps its filled button in the top row instead.
    func actions(plain: Bool = false, short: Bool = false, skipPrimary: Bool = false) -> some View {
        HStack(spacing: 8) {
            ForEach(Array(c.actions.enumerated()), id: \.offset) { i, a in
                if !(skipPrimary && i == 0) {
                    Button(short ? a.short : a.title) { onAction(a.id) }
                        .buttonStyle(PopupButtonStyle(signal: signal, prominent: i == 0, plain: plain))
                        .help(a.help)
                }
            }
            Spacer(minLength: 0)
        }
    }

    /// Glass surface (ink over material); opaque with a thicker edge under Increase Contrast or Reduce Transparency.
    func surface<S: InsettableShape>(_ outline: S, edge: Color) -> some View {
        ZStack {
            if opaque {
                outline.fill(theme.opaqueSurface)
            } else {
                outline.fill(theme.material)
                outline.fill(theme.ink)
            }
        }
        .overlay(outline.strokeBorder(opaque ? theme.primaryText : edge, lineWidth: opaque ? theme.contrastStrokeWidth : theme.strokeWidth))
    }
}

private struct PopupHover<S: Shape>: ViewModifier {
    let outline: S
    let onHover: (Bool) -> Void
    @State private var generation = 0

    func body(content: Content) -> some View {
        content
            .contentShape(outline)
            .onHover { inside in
                generation += 1
                if inside { return onHover(true) }
                let mine = generation
                Task { @MainActor in
                    try? await Task.sleep(for: .milliseconds(300))
                    if generation == mine { onHover(false) }
                }
            }
    }
}

/// One button look for every shape: hover highlight, press shrink. `prominent` fills with the level's hue (exactly
/// one per pop-up); the rest have a soft fill and no outline (an edge only under Increase Contrast). Custom on
/// purpose: a pop-up app is rarely active and the panel is not key until clicked, so system `.borderedProminent`
/// buttons would render gray and lose the hue.
struct PopupButtonStyle: ButtonStyle {
    var signal: Color
    var prominent = false
    var plain = false  // flat text buttons; the prominent one a filled rounded rectangle

    func makeBody(configuration: Configuration) -> some View {
        ButtonBody(cfg: configuration, signal: signal, prominent: prominent, plain: plain)
    }

    private struct ButtonBody: View {
        let cfg: Configuration
        let signal: Color
        let prominent: Bool
        let plain: Bool
        @State private var hover = false
        @Environment(\.colorSchemeContrast) private var contrast
        @Environment(\.popupTheme) private var theme

        var body: some View {
            let outline = plain ? AnyShape(RoundedRectangle(cornerRadius: theme.controlRadius, style: .continuous)) : AnyShape(Capsule())
            let rest = plain ? theme.plainHover.opacity(hover ? 1 : 0) : hover ? theme.buttonHover : theme.softFill
            cfg.label
                .font(plain && !prominent ? theme.plainButton : theme.button)
                .lineLimit(1)
                .padding(.horizontal, plain ? (prominent ? 12 : 8) : 14)
                .frame(height: plain ? 28 : 32)
                .foregroundStyle(prominent ? theme.onSignal : theme.primaryText)
                .background(outline.fill(prominent ? signal : rest))
                .overlay(outline.stroke(contrast == .increased && !prominent ? theme.primaryText : .clear, lineWidth: 1.5))
                // Hover never brightens the filled button: white on a lighter fill fell to ~4.1:1.
                .opacity(prominent && hover ? 0.92 : 1)
                .scaleEffect(cfg.isPressed ? 0.97 : 1)
                .animation(.easeOut(duration: 0.12), value: hover)
                .contentShape(outline)
                .onHover { hover = $0 }
        }
    }
}
