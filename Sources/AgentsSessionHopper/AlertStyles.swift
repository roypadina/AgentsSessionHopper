import AppKit
import SessionHopperCore
import SwiftUI

/// The three pop-up looks (Settings › Alerts › Pop-up Style, one per kind of alert). Same PopupTheme colours and
/// buttons in each; only the shape and type change. Capsule and Island stay compact until pointed at or clicked;
/// critical pop-ups always show the full card.
extension AlertContent {
    private var opaque: Bool { contrast == .increased || reduceTransparency }
    private var openAnimation: Animation? { reduceMotion ? nil : .spring(duration: 0.3) }
    /// VoiceOver text for the compact row, e.g. "Near limit, 88 percent: Work is near its usage limit".
    private var spoken: String {
        "\(item.word.capitalized)\(item.numeral.map { ", \($0) percent" } ?? ""): \(item.title)"
    }

    // MARK: Hairline

    var hairlineCard: some View {
        let shape = RoundedRectangle(cornerRadius: 10, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top, spacing: 16) {
                VStack(alignment: .leading, spacing: 0) {
                    stateRow()
                    Text(item.title).font(.system(size: 15, weight: .medium)).lineLimit(2)
                        .padding(.top, 7).padding(.bottom, 3)
                    Text(item.detail).font(.system(size: 13)).foregroundStyle(.secondary).lineLimit(2)
                        .fixedSize(horizontal: false, vertical: true)
                    if let meta = item.meta {
                        Text(meta).font(PopupTheme.meta).foregroundStyle(.secondary).lineLimit(1).padding(.top, 4)
                    }
                }
                Spacer(minLength: 0)
                if let numeral = item.numeral {
                    VStack(alignment: .trailing, spacing: 3) {
                        Text(numeral).font(.system(size: 40, weight: opaque ? .regular : .thin, design: .rounded).monospacedDigit())
                        Text("% USED").font(.system(size: 11, weight: .medium)).tracking(0.9).foregroundStyle(item.tone.signal)
                    }
                    .fixedSize()
                    .accessibilityElement(children: .ignore)
                    .accessibilityLabel("\(numeral) percent used")
                }
            }
            Spacer(minLength: 8)
            actions(plain: true).padding(.leading, -8)
        }
        .padding(.horizontal, 20).padding(.top, 16).padding(.bottom, 12)
        .frame(width: state.style.expanded.width, height: state.style.expanded.height, alignment: .topLeading)
        .background(surface(shape, edge: Color.secondary.opacity(0.35)))
        .clipShape(shape)
        .modifier(HoverOpen(state: state, hovering: $hovering, generation: $hoverGeneration, shape: shape))
    }

    // MARK: Capsule

    var capsuleCard: some View {
        let expanded = isExpanded
        let size = expanded ? state.style.expanded : state.style.collapsed!
        let shape = RoundedRectangle(cornerRadius: 28, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 10) {
                HStack(spacing: 8) {
                    Image(systemName: item.symbol).font(.system(size: 15, weight: .semibold))
                    Text(item.word).font(.system(size: 11, weight: .semibold, design: .rounded)).tracking(0.9).fixedSize()
                    if let numeral = item.numeral {
                        HStack(alignment: .firstTextBaseline, spacing: 2) {
                            Text(numeral).font(.system(size: 21, weight: .semibold, design: .rounded).monospacedDigit())
                            Text("%").font(.system(size: 11, weight: .medium, design: .rounded))
                        }
                        .fixedSize()
                    }
                }
                .foregroundStyle(item.tone.signal)
                .accessibilityElement(children: .ignore)
                .accessibilityLabel(spoken)
                Text(item.title).font(.system(size: 13, weight: .semibold)).lineLimit(1)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .accessibilityHidden(true)
                topButtons(expanded: expanded)
            }
            .frame(height: 56)
            if expanded {
                VStack(alignment: .leading, spacing: 6) {
                    Text(item.detail).font(.system(size: 13)).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                    if let meta = item.meta {
                        Text(meta).font(PopupTheme.meta).foregroundStyle(.secondary).lineLimit(1)
                    }
                    if item.actions.count > 1 { actions(skipPrimary: true).padding(.top, 4) }
                }
                .padding(.trailing, 6)
                .padding(.bottom, 14)
                .transition(.opacity)
            }
        }
        .padding(.leading, 18).padding(.trailing, 10)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(surface(shape, edge: Color.primary.opacity(0.12)))  // neutral hairline, never the signal hue
        .clipShape(shape)
        .shadow(color: .black.opacity(0.3), radius: 14, y: 8)
        .modifier(HoverOpen(state: state, hovering: $hovering, generation: $hoverGeneration, shape: shape))
        .animation(openAnimation, value: expanded)
    }

    /// Capsule top row, both states: the one filled button stays put when the pill opens, so the pointer never loses
    /// it. "…" holds every other button while collapsed and keeps its slot (hidden) when open, where the row takes over.
    private func topButtons(expanded: Bool) -> some View {
        HStack(spacing: 6) {
            if let first = item.actions.first {
                Button(first.short) { onAction(first.role) }
                    .buttonStyle(SignalButtonStyle(signal: item.tone.signal, prominent: true))
                    .help(first.help)
            }
            if item.actions.count > 1 {
                Menu {
                    ForEach(Array(item.actions.dropFirst().enumerated()), id: \.offset) { _, a in
                        Button(a.title) { onAction(a.role) }
                    }
                } label: {
                    Image(systemName: "ellipsis")
                }
                .menuStyle(.button)
                .menuIndicator(.hidden)
                .buttonStyle(SignalButtonStyle(signal: item.tone.signal))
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

    // MARK: Island

    var islandCard: some View {
        let expanded = isExpanded
        let size = expanded ? state.style.expanded : state.style.collapsed!
        let radius: CGFloat = expanded ? 22 : 20
        let shape = UnevenRoundedRectangle(topLeadingRadius: 0, bottomLeadingRadius: radius,
                                           bottomTrailingRadius: radius, topTrailingRadius: 0, style: .continuous)
        // SF Symbols tint with the window's appearance, not the view's dark override: resolve the hue as dark.
        var dark = environment
        dark.colorScheme = .dark
        let signal = Color(item.tone.signal.resolve(in: dark))
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                // Inside Text: a bare Image tints with the window's appearance, not the dark override.
                Text(Image(systemName: item.symbol)).font(.system(size: 14, weight: .semibold))
                Text(item.word).font(.system(size: 12, weight: .semibold, design: .rounded)).tracking(0.6).fixedSize()
                if !expanded {  // open, the title has its own line below
                    Text(item.title).font(.system(size: 13, weight: .semibold)).lineLimit(1)
                        .foregroundStyle(.white)
                }
                Spacer(minLength: 8)
                if let numeral = item.numeral {
                    HStack(alignment: .firstTextBaseline, spacing: 2) {
                        Text(numeral).font(.system(size: 18, weight: .semibold, design: .rounded).monospacedDigit())
                        Text("%").font(.system(size: 11, weight: .medium, design: .rounded)).foregroundStyle(.secondary)
                    }
                    .fixedSize()
                }
            }
            .foregroundStyle(signal)
            .frame(minHeight: 22)
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(spoken)
            if expanded {
                VStack(alignment: .leading, spacing: 0) {
                    Text(item.title).font(.system(size: 15, weight: .semibold)).lineLimit(1).padding(.bottom, 3)
                    Text(item.detail).font(.system(size: 13)).foregroundStyle(.secondary).lineLimit(2)
                        .fixedSize(horizontal: false, vertical: true)
                    if let meta = item.meta {
                        Text(meta).font(PopupTheme.meta).foregroundStyle(.secondary).lineLimit(1).padding(.top, 3)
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
        .background(shape.fill(Color.black))
        .clipShape(shape)
        .overlay {
            if contrast == .increased { shape.strokeBorder(Color.white, lineWidth: 2) }
        }
        .shadow(color: .black.opacity(0.45), radius: 14, y: 8)
        // Always dark, set in the view (not panel.appearance) so offscreen renders match too.
        .environment(\.colorScheme, .dark)
        .modifier(HoverOpen(state: state, hovering: $hovering, generation: $hoverGeneration, shape: shape))
        .animation(openAnimation, value: expanded)
    }

    // MARK: Shared

    /// Glass surface (PopupTheme.ink over material); opaque with a 2 pt edge under Increase Contrast or Reduce Transparency.
    private func surface<S: InsettableShape>(_ shape: S, edge: Color) -> some View {
        ZStack {
            if opaque {
                shape.fill(Color(nsColor: .windowBackgroundColor))
            } else {
                shape.fill(.regularMaterial)
                shape.fill(PopupTheme.ink)
            }
        }
        .overlay(shape.strokeBorder(opaque ? AnyShapeStyle(.primary) : AnyShapeStyle(edge), lineWidth: opaque ? 2 : PopupTheme.strokeWidth))
    }
}

/// Hover opens a compact panel and brings it to the front of the stack; it ends 0.3 s after the pointer leaves, so a
/// pass across the edge doesn't flicker it.
private struct HoverOpen<S: Shape>: ViewModifier {
    let state: PanelState
    @Binding var hovering: Bool
    @Binding var generation: Int
    let shape: S

    func body(content: Content) -> some View {
        content
            .contentShape(shape)
            .onHover { inside in
                generation += 1
                if inside {
                    hovering = true
                    state.raise()
                } else {
                    let mine = generation
                    Task { @MainActor in
                        try? await Task.sleep(for: .milliseconds(300))
                        if generation == mine { hovering = false }
                    }
                }
            }
    }
}
