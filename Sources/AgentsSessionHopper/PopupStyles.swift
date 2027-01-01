import PadinaDesignSystem
import SwiftUI

// The pop-up shapes, drawn with the design system's colours, type and buttons (`pdTheme`). The package's own notifications have no
// place for two accounts with their usage (Handoff), so the shapes stay here, at their own size.
// Adding a shape = one `PopupShape` case, its `geometry` entry, and one view in `PopupCard` plus its line in `body`.
// Two or more pop-ups at once are one group block (`PopupBlockView`): a header, a row per pop-up, "+N more".

/// How much a pop-up asks for attention: whose turn it is, in the design system's words. Always with a symbol and a word.
enum PopupLevel: CaseIterable, Sendable {
    case info, warn, critical

    var role: PDRole {
        switch self {
        case .info: .news
        case .warn: .turn
        case .critical: .fix
        }
    }
}

/// One button. `id` comes back through `onAction`; the first button is the filled one.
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

/// Handoff's picture: something moving from one account to another, each with its usage, plus optionally every
/// account (e.g. with its reset time when none has room).
struct PopupFlow: Equatable, Sendable {
    struct Account: Equatable, Sendable {
        var name: String
        var caption: String  // under the bar: "from", "to", a reset time
        var percent: Double?  // nil: no bar
        var symbol = "person.fill"
    }

    var subject: String?  // what moves, e.g. the session's folder; drawn large
    var from: Account
    var to: Account
    var verb: String  // under the arrow: "moved", "suggested"
    var verbSymbol = "arrow.right"
    var all: [Account] = []
}

let snoozeChoices: [(id: String, label: String, duration: TimeInterval)] = [
    ("snooze15", "15 minutes", 900), ("snooze60", "1 hour", 3_600), ("snooze240", "4 hours", 14_400),
]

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
    var flow: PopupFlow?  // Handoff only; the other shapes show the text
    var canSnooze = false
    var canCopy = false
    /// "NEAR LIMIT" as it is shown and spoken: "Near limit".
    var state: String { word.prefix(1) + word.dropFirst().lowercased() }
    var close: PopupButton?  // the one button that dismisses without deciding: a group block's ✕ and "Dismiss All" run it; nil = not dismissable
}

enum PopupShape: String, CaseIterable, Sendable {
    case hairline, capsule, island, handoff

    var name: String { rawValue.capitalized }

    /// `open`: the card's full size; `collapsed`: its compact size until pointed at or clicked (nil = always open);
    /// `inset`: transparent margin (sides and bottom) for a shape that draws its own shadow or changes size.
    struct Geometry: Equatable {
        var open: CGSize
        var collapsed: CGSize?
        var inset: CGFloat = 0
    }

    /// The open sizes below fit short texts; a longer one makes its card taller (`extraHeight`), so nothing is cut.
    @MainActor func geometry(_ content: PopupContent) -> Geometry {
        var g = base(content)
        g.open.height += extraHeight(content, width: g.open.width)
        return g
    }

    private func base(_ content: PopupContent) -> Geometry {
        switch self {
        case .hairline: return Geometry(open: CGSize(width: 560, height: 184))
        case .capsule: return Geometry(open: CGSize(width: 680, height: 176), collapsed: CGSize(width: 680, height: 56), inset: 28)
        case .island: return Geometry(open: CGSize(width: 600, height: 172), collapsed: CGSize(width: 600, height: 40), inset: 28)  // wide enough for the source tag and the title
        case .handoff:
            let rows = CGFloat(((content.flow?.all.count ?? 0) + 2) / 3)
            let middle: CGFloat = content.flow != nil ? 68 : content.meta != nil ? 18 : 0
            let grid: CGFloat = rows > 0 ? 10 + rows * 33 + (rows - 1) * 6 : 0
            return Geometry(open: CGSize(width: 460, height: 96 + middle + grid + (content.actions.isEmpty ? 0 : 43)))
        }
    }

    /// The window: the open card plus its inset. The top edge stays put.
    @MainActor func panelSize(_ content: PopupContent) -> CGSize {
        let g = geometry(content)
        return CGSize(width: g.open.width + 2 * g.inset, height: g.open.height + g.inset)
    }
}

extension PopupShape {
    /// What the texts need above the lines each card has room for.
    @MainActor private func extraHeight(_ c: PopupContent, width: CGFloat) -> CGFloat {
        func over(_ text: String?, _ font: Font, _ width: CGFloat, lines: Int) -> CGFloat {
            guard let text else { return 0 }
            let room = Array(repeating: "X", count: lines).joined(separator: "\n")
            return max(0, PopupMeasure.height(Text(text).font(font), width: width) - PopupMeasure.height(Text(room).font(font), width: width))
        }
        switch self {
        case .hairline:
            let w = width - 40 - (c.badge == nil ? 0 : 90)
            return over(c.title, PDType.font(15, .bold), w, lines: 2) + over(c.detail, PDType.font(13), w, lines: 2) + over(c.meta, PDType.meta, w, lines: 1)
        case .capsule:  // the title has the 56 pt top row, room for two lines
            return over(c.detail, PDType.font(13), width - 34, lines: 2) + over(c.meta, PDType.meta, width - 34, lines: 1)
        case .island:
            let w = width - 44
            return over(c.title, PDType.font(15, .bold), w, lines: 1) + over(c.detail, PDType.font(13), w, lines: 2) + over(c.meta, PDType.meta, w, lines: 1)
        case .handoff:
            let w = width - 30
            let title = c.flow?.subject == nil ? 0 : max(0, PopupMeasure.height(HandoffHeader(content: c), width: w)
                - PopupMeasure.height(HandoffHeader(content: c, titled: false), width: w))
            // A tile's name has about 140 pt: two tiles and the arrow between them.
            let name = c.flow.map { f in max(over(f.from.name, PDType.heading, 140, lines: 1), over(f.to.name, PDType.heading, 140, lines: 1)) } ?? 0
            return title + name + over(c.flow?.subject ?? c.title, PDType.font(15, .bold), w, lines: 1) + over(c.detail, PDType.meta, w, lines: 2)
                + (c.flow == nil ? over(c.meta, PDType.meta, w, lines: 1) : 0)
        }
    }
}

/// The height a view takes at `width`, as SwiftUI lays it out: nothing is drawn.
@MainActor enum PopupMeasure {
    static func height(_ view: some View, width: CGFloat) -> CGFloat {
        NSHostingController(rootView: view).sizeThatFits(in: CGSize(width: width, height: 10_000)).height.rounded(.up)
    }
}

/// Handoff's first line: the app, the state and, when the folders are the headline, the title (under them when too long).
private struct HandoffHeader: View {
    let content: PopupContent
    var titled = true
    @Environment(\.pdTheme) private var theme

    var body: some View {
        let source = HStack(spacing: 5) {
            PopupSourceTag()
            PopupSourceTag.dot(12)
            PDPill(content.state, symbol: content.symbol, role: content.level.role, filled: true).fixedSize()
        }
        .fixedSize()
        if titled, content.flow?.subject != nil {
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 6) {
                    source
                    title("· \(content.title)").fixedSize()
                }
                VStack(alignment: .leading, spacing: 4) {
                    source
                    title(content.title).fixedSize(horizontal: false, vertical: true)
                }
            }
        } else {
            source
        }
    }

    private func title(_ text: String) -> some View { Text(text).font(PDType.meta).foregroundStyle(theme.secondaryInk) }
}

/// A pop-up in `shape`, centred at the top of its panel-sized frame. `expanded` opens a compact shape; `onHover`
/// reports the pointer (ending 0.3 s after it leaves, so a pass across the edge doesn't flicker).
struct PopupView: View {
    let content: PopupContent
    let shape: PopupShape
    var expanded = false
    var showCopied = false  // offscreen examples
    var onHover: (Bool) -> Void = { _ in }
    let onAction: (String) -> Void
    @Environment(\.pdTheme) private var theme

    var body: some View {
        let g = shape.geometry(content)
        PopupCard(c: content, shape: shape, g: g, expanded: expanded || g.collapsed == nil, onHover: onHover, onAction: onAction, showCopied: showCopied)
            .foregroundStyle(theme.ink)
            .frame(width: g.open.width + 2 * g.inset, height: g.open.height + g.inset, alignment: .top)
    }
}

struct PopupCard: View {
    let c: PopupContent
    let shape: PopupShape
    let g: PopupShape.Geometry
    let expanded: Bool
    let onHover: (Bool) -> Void
    let onAction: (String) -> Void
    /// A row of a group block: no surface of its own; `toggle` nil = the row can't close (Always expanded).
    var row: BlockRow?
    var showCopied = false
    @State private var copied: UUID?

    struct BlockRow { var toggle: (() -> Void)? }

    @Environment(\.pdTheme) var theme
    @Environment(\.accessibilityReduceMotion) var reduceMotion

    var body: some View {
        surface.task(id: copied) {
            guard copied != nil else { return }
            do { try await Task.sleep(for: .seconds(2)) } catch { return }
            copied = nil
        }
    }

    @ViewBuilder private var surface: some View {
        if let row {
            blockRow(row.toggle)
        } else {
            switch shape {
            case .hairline: hairline
            case .capsule: capsule
            case .island: island
            case .handoff: handoff
            }
        }
    }

    var isCopied: Bool { showCopied || copied != nil }

    func copyForAgent() {
        onAction(AgentCopy.id)
        copied = UUID()
    }

    var size: CGSize { expanded ? g.open : g.collapsed ?? g.open }
    var openAnimation: Animation? { reduceMotion ? nil : .spring(duration: 0.3) }
    var signal: Color { theme.tone(c.level.role).ink }
    /// VoiceOver text for a compact row, e.g. "Near limit, 88 percent used: Work is near its usage limit".
    var spoken: String { "\(c.state)\(c.badge.map { ", \($0.spoken)" } ?? ""): \(c.title)" }
}

// MARK: Hairline: a flat card, always open

extension PopupCard {
    var hairline: some View {
        let outline = RoundedRectangle(cornerRadius: PDRadius.notice, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top, spacing: 16) {
                VStack(alignment: .leading, spacing: 0) {
                    sourceRow
                    Text(c.title).font(PDType.font(15, .bold)).fixedSize(horizontal: false, vertical: true)
                        .padding(.top, 7).padding(.bottom, 3)
                    Text(c.detail).font(PDType.font(13)).foregroundStyle(theme.secondaryInk)
                        .fixedSize(horizontal: false, vertical: true)
                    if let meta = c.meta {
                        Text(meta).font(PDType.meta).foregroundStyle(theme.secondaryInk).fixedSize(horizontal: false, vertical: true).padding(.top, 4)
                    }
                }
                Spacer(minLength: 0)
                if let badge = c.badge {
                    VStack(alignment: .trailing, spacing: 3) {
                        Text(badge.value).font(PDType.font(36, .heavy)).monospacedDigit().foregroundStyle(theme.ink)
                        Text("\(badge.unit) \(badge.caption)").font(PDType.meta.weight(.bold)).foregroundStyle(signal)
                    }
                    .fixedSize()
                    .accessibilityElement(children: .ignore)
                    .accessibilityLabel(badge.spoken)
                }
            }
            Spacer(minLength: 8)
            ViewThatFits(in: .horizontal) {  // a long profile name: the short words, never a cut button
                actions().fixedSize(horizontal: true, vertical: false)
                actions(short: true)
            }
        }
        .padding(.horizontal, 20).padding(.top, 16).padding(.bottom, 12)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(PopupSurface(outline: outline))
        .clipShape(outline)
        .modifier(PopupHover(outline: outline, onHover: onHover))
    }
}

// MARK: Capsule: a one-line pill that opens

extension PopupCard {
    var capsule: some View {
        let outline = RoundedRectangle(cornerRadius: PDRadius.capsule, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            ViewThatFits(in: .horizontal) {  // the name goes first when a long title would be squeezed
                capsuleRow(iconOnly: false)
                capsuleRow(iconOnly: true)
            }
            .frame(height: 56)
            if expanded {
                VStack(alignment: .leading, spacing: 6) {
                    Text(c.detail).font(PDType.font(13)).fixedSize(horizontal: false, vertical: true)
                    if let meta = c.meta {
                        Text(meta).font(PDType.meta).foregroundStyle(theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
                    }
                    if c.actions.count > 1 || c.canSnooze || c.canCopy { actions(skipPrimary: true).padding(.top, 4) }
                }
                .padding(.trailing, 6)
                .padding(.bottom, 14)
                .transition(.opacity)
            }
        }
        .padding(.leading, 18).padding(.trailing, 10)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(PopupSurface(outline: outline))
        .clipShape(outline)
        .shadow(color: theme.shadow, radius: 14, y: 8)
        .modifier(PopupHover(outline: outline, onHover: onHover))
        .animation(openAnimation, value: expanded)
    }

    @ViewBuilder private func capsuleRow(iconOnly: Bool) -> some View {
        HStack(spacing: 10) {
            PopupSourceTag(iconOnly: iconOnly)
            PopupSourceTag.divider(22)
            HStack(spacing: 8) {
                statePill
                badgeText(20)
            }
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(spoken)
            Text(c.title).font(PDType.heading).lineLimit(2)
                .frame(maxWidth: .infinity, alignment: .leading)
                .accessibilityHidden(true)
            capsuleButtons
        }
    }

    /// Top row, both states: the one filled button stays put when the pill opens, so the pointer never loses it.
    /// "…" holds every other button while collapsed and keeps its slot (hidden) when open, where the row takes over.
    private var capsuleButtons: some View {
        HStack(spacing: 6) {
            if let first = c.actions.first {
                Button(first.short) { onAction(first.id) }
                    .pdButton(.filled, tip: first.help)
            }
            if c.actions.count > 1 || c.canSnooze {
                Menu {
                    ForEach(Array(c.actions.dropFirst().enumerated()), id: \.offset) { _, a in
                        Button(a.title) { onAction(a.id) }
                    }
                    if c.canSnooze { snoozeMenu }
                    if c.canCopy { AgentCopyMenuItem(copied: isCopied, action: copyForAgent) }
                } label: {
                    Image(systemName: isCopied ? "checkmark" : "ellipsis").frame(width: 14)
                }
                .menuStyle(.button)
                .menuIndicator(.hidden)
                .pdButton(tip: "More actions")
                .fixedSize()
                .accessibilityLabel(isCopied ? "Copied" : "More Actions")
                .opacity(expanded ? 0 : 1)
                .disabled(expanded)
                .accessibilityHidden(expanded)
            }
        }
        .fixedSize()
    }
}

// MARK: Island: a small tab under the menu bar

extension PopupCard {
    var island: some View {
        let radius = PDRadius.island
        let outline = UnevenRoundedRectangle(topLeadingRadius: 0, bottomLeadingRadius: radius,
                                             bottomTrailingRadius: radius, topTrailingRadius: 0, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            ViewThatFits(in: .horizontal) {
                islandRow(iconOnly: false)
                islandRow(iconOnly: true)
            }
            .frame(minHeight: 22)
            .accessibilityElement(children: .ignore)
            .accessibilityLabel("\(PopupSourceTag.name), \(spoken)")
            if expanded {
                VStack(alignment: .leading, spacing: 0) {
                    Text(c.title).font(PDType.font(15, .bold)).fixedSize(horizontal: false, vertical: true).padding(.bottom, 3)
                    Text(c.detail).font(PDType.font(13)).foregroundStyle(theme.secondaryInk)
                        .fixedSize(horizontal: false, vertical: true)
                    if let meta = c.meta {
                        Text(meta).font(PDType.meta).foregroundStyle(theme.secondaryInk).fixedSize(horizontal: false, vertical: true).padding(.top, 3)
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
        .background(PopupSurface(outline: outline, hero: true))
        .clipShape(outline)
        .shadow(color: theme.shadow, radius: 14, y: 8)
        .modifier(PopupHover(outline: outline, onHover: onHover))
        .animation(openAnimation, value: expanded)
    }
}

extension PopupCard {
    @ViewBuilder fileprivate func islandRow(iconOnly: Bool) -> some View {
        HStack(spacing: 8) {
            PopupSourceTag(iconOnly: iconOnly)
            PopupSourceTag.dot(13)
            statePill
            if !expanded {  // open, the title has its own line below
                Text(c.title).font(PDType.heading).lineLimit(1)
                    .foregroundStyle(theme.ink)
            }
            Spacer(minLength: 8)
            badgeText(17)
        }
    }
}

// MARK: Handoff: the session, from one account to the other

extension PopupCard {
    var handoff: some View {
        let outline = RoundedRectangle(cornerRadius: PDRadius.notice, style: .continuous)
        let flow = c.flow
        return VStack(alignment: .leading, spacing: 0) {
            HandoffHeader(content: c)
            Text(flow?.subject ?? c.title).font(PDType.font(15, .bold)).fixedSize(horizontal: false, vertical: true)
                .padding(.top, 6).padding(.bottom, 2)
            Text(c.detail).font(PDType.meta).foregroundStyle(theme.secondaryInk)
                .fixedSize(horizontal: false, vertical: true)
            if let flow {
                HStack(spacing: 8) {
                    tile(flow.from)
                    VStack(spacing: 1) {
                        Image(systemName: flow.verbSymbol).font(.system(size: 15, weight: .semibold))
                        Text(flow.verb).font(PDType.small)
                    }
                    .foregroundStyle(theme.secondaryInk)
                    .fixedSize()
                    tile(flow.to)
                }
                .padding(.top, 10)
                if !flow.all.isEmpty {
                    LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 6), count: 3), spacing: 6) {
                        ForEach(Array(flow.all.enumerated()), id: \.offset) { _, a in miniTile(a) }
                    }
                    .padding(.top, 10)
                }
            } else if let meta = c.meta {
                Text(meta).font(PDType.meta).foregroundStyle(theme.secondaryInk).fixedSize(horizontal: false, vertical: true).padding(.top, 4)
            }
            Spacer(minLength: 0)
            if !c.actions.isEmpty { actions(short: true) }
        }
        .padding(.horizontal, 15).padding(.top, 12).padding(.bottom, 12)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(PopupSurface(outline: outline))
        .clipShape(outline)
        .modifier(PopupHover(outline: outline, onHover: onHover))
    }

    func tile(_ a: PopupFlow.Account) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 5) {
                Image(systemName: a.symbol).font(.system(size: 12, weight: .semibold)).foregroundStyle(a.percent == nil ? signal : theme.secondaryInk)
                Text(a.name).font(PDType.heading).lineLimit(2).fixedSize(horizontal: false, vertical: true)
            }
            .frame(minHeight: 16)
            usageBar(a.percent)
            HStack {
                Text(a.caption).lineLimit(1)
                Spacer(minLength: 4)
                if let p = a.percent { Text(p >= 100 ? "at limit" : "\(Int(p.rounded()))% used").fixedSize() }
            }
            .font(PDType.small).foregroundStyle(theme.secondaryInk)
        }
        .padding(.horizontal, 9).padding(.vertical, 7)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: PDRadius.quote, style: .continuous).fill(theme.soft).strokeBorder(theme.stroke))
        .accessibilityElement(children: .combine)
    }

    private func miniLine(_ name: String, _ caption: String) -> some View {
        HStack {
            Text(name).lineLimit(1)
            Spacer(minLength: 4)
            Text(caption).foregroundStyle(theme.secondaryInk).fixedSize()
        }
    }

    private func miniTile(_ a: PopupFlow.Account) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            ViewThatFits(in: .horizontal) {  // "(~2H)" goes before the name does
                miniLine(a.name, a.caption)
                miniLine(a.name, a.caption.components(separatedBy: " (")[0])
            }
            .font(PDType.small)
            usageBar(a.percent)
        }
        .padding(.horizontal, 7).padding(.vertical, 5)
        .background(RoundedRectangle(cornerRadius: PDRadius.quote, style: .continuous).fill(theme.soft).strokeBorder(theme.stroke))
        .accessibilityElement(children: .combine)
        .accessibilityValue(a.percent.map { "\(Int($0.rounded())) percent used" } ?? "")
    }

    @ViewBuilder private func usageBar(_ percent: Double?) -> some View {
        if let p = percent {
            UsageBar(percent: p, role: p >= 95 ? .fix : p >= 80 ? .turn : .ready, height: 5)
        } else {
            Spacer().frame(height: 5)
        }
    }
}

// MARK: Group block: several pop-ups as one card

/// One row of a group block. `urgent` rows start open.
struct PopupBlockRow: Identifiable, Equatable {
    var id: String
    var content: PopupContent
    var urgent = false
}

/// Which rows of a group block are open: a click opens one row and closes the one opened before (an accordion).
/// Urgent rows, and every row under `always`, start open and close only on their own click.
@MainActor @Observable final class PopupBlockState {
    var always = false { didSet { if always != oldValue { onChange() } } }
    private(set) var expanded: String? { didSet { if expanded != oldValue { onChange() } } }
    private(set) var collapsed: Set<String> = [] { didSet { if collapsed != oldValue { onChange() } } }
    /// The block's height may have changed.
    @ObservationIgnored var onChange: () -> Void = {}

    func startsOpen(_ row: PopupBlockRow) -> Bool { always || row.urgent }
    /// Always expanded: every row open (its rows have no chevron, so none may be closed).
    func isOpen(_ row: PopupBlockRow) -> Bool { always || (row.urgent ? !collapsed.contains(row.id) : expanded == row.id) }

    func toggle(_ row: PopupBlockRow) {
        if startsOpen(row) { collapsed.formSymmetricDifference([row.id]) } else { expanded = expanded == row.id ? nil : row.id }
    }

    /// Rows that left the block forget their state.
    func keep(_ ids: Set<String>) {
        if let e = expanded, !ids.contains(e) { expanded = nil }
        collapsed.formIntersection(ids)
    }
}

/// The block's geometry: one card, its top edge fixed, only its height changes. A row is as high as its text needs
/// (`PopupMeasure`), so nothing is cut and nothing is left empty.
@MainActor
enum PopupBlockLayout {
    static let width: CGFloat = 480
    static let header: CGFloat = 40
    static let row: CGFloat = 56  // a row's least: its buttons stay centred in this
    static let more: CGFloat = 44
    static let divider: CGFloat = 1
    static let maxRows = 5
    static let margin: CGFloat = 12
    static let foot: CGFloat = 6  // under the last row's card
    /// Lines of the title and of the text under it in a closed row.
    static let closedLines = 2

    static func rowHeight(_ c: PopupContent, open: Bool) -> CGFloat { open ? size(c).open : size(c).closed }

    /// Opening the row shows something a closed one doesn't: more parts, or text the closed one cuts. No: no chevron.
    static func hasMore(_ c: PopupContent) -> Bool { size(c).more }

    private struct RowSize { let content: PopupContent, more: Bool, closed: CGFloat, open: CGFloat }
    private static var sizes: [RowSize] = []

    /// Each row is laid out once: the heights are asked for many times in one redraw.
    private static func size(_ c: PopupContent) -> RowSize {
        if let known = sizes.first(where: { $0.content == c }) { return known }
        func measure(open: Bool, toggle: Bool) -> CGFloat {
            PopupMeasure.height(PopupCard(c: c, row: open, toggle: toggle ? {} : nil), width: width)
        }
        let more = c.flow != nil || c.meta != nil || c.actions.count > 1 || measure(open: true, toggle: false) > measure(open: false, toggle: false)
        let new = RowSize(content: c, more: more, closed: measure(open: false, toggle: more), open: measure(open: true, toggle: more))
        sizes = sizes.suffix(31) + [new]
        return new
    }

    /// Rows shown (the rest go under "+N more"): at most `maxRows`, and only as many as fit `room` with every one
    /// open, so opening a row never pushes another out. The first always shows.
    static func shown(_ rows: [PopupContent], room: CGFloat) -> Int {
        var count = min(rows.count, maxRows)
        while count > 1, height(rows.map { ($0, true) }, shown: count) > room { count -= 1 }
        return count
    }

    /// The card's height with the first `shown` rows (open or not) and "+N more" when rows are left out.
    static func height(_ rows: [(PopupContent, Bool)], shown: Int) -> CGFloat {
        header + rows.prefix(shown).reduce(0) { $0 + divider + rowHeight($1.0, open: $1.1) } + (shown < rows.count ? divider + more : foot)
    }

    /// Centred at the top of `visible`, the top edge `margin` under it whatever the height; the height capped to fit.
    static func frame(height: CGFloat, in visible: CGRect) -> CGRect {
        let h = min(height, visible.height - 2 * margin)
        return CGRect(x: visible.midX - width / 2, y: visible.maxY - margin - h, width: width, height: h)
    }
}

/// Several pop-ups as one card: a header ("3 alerts"), a row per pop-up (newest first), each on its own card, then
/// "+N more" with one button. Rows open in place on a click; hover never changes the size or position of anything.
/// `onAction`: the row's id (nil for "+N more") and the button's id.
struct PopupBlockView: View {
    let title: String
    let rows: [PopupBlockRow]
    let more: PopupButton
    let block: PopupBlockState
    var room: CGFloat = .greatestFiniteMagnitude
    var onHover: (Bool) -> Void = { _ in }
    let onAction: (String?, String) -> Void

    @Environment(\.pdTheme) private var theme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let outline = RoundedRectangle(cornerRadius: PDRadius.island, style: .continuous)
        let shown = PopupBlockLayout.shown(rows.map(\.content), room: room)
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 6) {
                HStack(spacing: 6) {
                    PopupSourceTag().accessibilityHidden(true)  // the block's label names the app
                    PopupSourceTag.dot(13)
                    Image(systemName: "rectangle.stack").font(.system(size: 12, weight: .semibold)).foregroundStyle(theme.secondaryInk)
                        .accessibilityHidden(true)
                    Text(title).font(PDType.heading).fixedSize()
                }
                .accessibilityElement(children: .combine)
                .accessibilityAddTraits(.isHeader)
                Spacer(minLength: 4)
                Button("Dismiss All") { Self.dismissAll(rows, onAction) }
                    .pdButton(small: true, tip: "Dismiss every alert")
            }
            .padding(.leading, 15).padding(.trailing, 12)
            .frame(height: PopupBlockLayout.header)
            ForEach(rows.prefix(shown)) { row in
                let open = block.isOpen(row)
                PopupCard(c: row.content, row: open, toggle: block.always || !PopupBlockLayout.hasMore(row.content) ? nil : { block.toggle(row) },
                          onAction: { onAction(row.id, $0) })
                    .frame(height: PopupBlockLayout.rowHeight(row.content, open: open), alignment: .top)
                    .clipped()
                    .background(Color.clear.pdCard().padding(.horizontal, 8).padding(.vertical, 1.5))
                    .padding(.top, PopupBlockLayout.divider)
            }
            if shown < rows.count {
                HStack {
                    Text("+\(rows.count - shown) more").font(PDType.font(13)).foregroundStyle(theme.secondaryInk)
                    Spacer()
                    Button(more.title) { onAction(nil, more.id) }
                        .pdButton(tip: more.help)
                }
                .padding(.horizontal, 15)
                .padding(.top, PopupBlockLayout.divider)
                .frame(height: PopupBlockLayout.more)
            }
        }
        .foregroundStyle(theme.ink)
        .frame(width: PopupBlockLayout.width)
        .frame(maxHeight: .infinity, alignment: .top)  // the window's height: the card's edge follows it
        .background(PopupSurface(outline: outline, hero: true))
        .clipShape(outline)
        .modifier(PopupHover(outline: outline, onHover: onHover))
        .animation(reduceMotion ? nil : .easeOut(duration: 0.2), value: rows.map(block.isOpen))
        .accessibilityElement(children: .contain)
        .accessibilityLabel("\(PopupSourceTag.name), \(title)")
    }

    /// "Dismiss All": every row's close button (rows under "+N more" too); a row with no `close` is left alone.
    static func dismissAll(_ rows: [PopupBlockRow], _ onAction: (String?, String) -> Void) {
        for row in rows { if let close = row.content.close { onAction(row.id, close.id) } }
    }
}

/// A plain card, or the header's gradient (`hero`), with a soft edge: 2 pt of ink under Increase Contrast.
private struct PopupSurface<S: InsettableShape>: View {
    let outline: S
    var hero = false
    @Environment(\.pdTheme) private var theme
    @Environment(\.colorSchemeContrast) private var contrast

    var body: some View {
        let strong = contrast == .increased
        outline.fill(hero ? AnyShapeStyle(theme.hero) : AnyShapeStyle(theme.surface))
            .overlay(outline.strokeBorder(strong ? theme.ink : theme.stroke, lineWidth: strong ? 2 : 1))
    }
}

extension PopupCard {
    /// A row of the group block, `open` or not.
    init(c: PopupContent, row open: Bool, toggle: (() -> Void)? = nil, onAction: @escaping (String) -> Void = { _ in }) {
        self.init(c: c, shape: .handoff, g: .init(open: .zero), expanded: open, onHover: { _ in }, onAction: onAction,
                  row: .init(toggle: toggle))
    }

    /// A block row: the state and title, under them what moves where (or the detail), then the first button and, when
    /// there is more, a chevron. Open, the whole detail takes that line's place, with meta, accounts and the other
    /// buttons under it. The buttons stay at the top, so the pointer never loses them.
    func blockRow(_ toggle: (() -> Void)?) -> some View {
        // A question: its folders and from → to; an alert (whose title already says the move): its detail.
        let summary = c.flow.flatMap { f in f.subject.map { "\($0) · \(f.from.name) → \(f.to.name)" } } ?? c.detail
        let text = expanded ? c.detail : summary
        let lines = expanded ? nil : PopupBlockLayout.closedLines
        let line = HStack(alignment: .top, spacing: 10) {
            VStack(alignment: .leading, spacing: 3) {
                HStack(alignment: .top, spacing: 6) {
                    statePill.fixedSize()
                    Text(c.title).font(PDType.heading).lineLimit(lines).fixedSize(horizontal: false, vertical: true)
                }
                Text(text).font(PDType.meta).foregroundStyle(theme.secondaryInk).lineLimit(lines)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(.vertical, 9)
            .frame(maxWidth: .infinity, minHeight: PopupBlockLayout.row, alignment: .leading)
            if toggle != nil {
                Image(systemName: "chevron.down").font(.system(size: 12, weight: .semibold)).foregroundStyle(theme.secondaryInk)
                    .rotationEffect(.degrees(expanded ? 180 : 0))
                    .frame(height: PopupBlockLayout.row)
            }
        }
        .contentShape(Rectangle())
        return VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top, spacing: 10) {
                if let toggle {
                    Button(action: toggle) { line }
                        .buttonStyle(.plain)
                        .accessibilityElement(children: .ignore)
                        .accessibilityLabel("\(spoken). \(text)")
                        .accessibilityValue(expanded ? "Expanded" : "Collapsed")
                        .pdTip(expanded ? "Click to collapse" : "Click to expand")
                } else {
                    line.accessibilityElement(children: .ignore).accessibilityLabel("\(spoken). \(text)")
                }
                HStack(spacing: 10) {
                    if let first = c.actions.first {
                        Button(first.short) { onAction(first.id) }
                            .pdButton(.tinted, tip: first.help)  // one row is not the whole card: nothing is filled
                            .fixedSize()
                    }
                    if c.canSnooze { snoozeMenu }
                    if c.canCopy, c.actions.count < 2, expanded || toggle == nil { copyButton }  // else beside the other buttons of the open row
                    if let close = c.close {  // beside the first button, open or closed, with the title in its VoiceOver label
                        Button { onAction(close.id) } label: {
                            Image(systemName: "xmark").font(.system(size: 11, weight: .bold)).foregroundStyle(theme.secondaryInk)
                                .frame(width: 26, height: 26).contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .pdTip(close.help)
                        .accessibilityLabel("Dismiss \(c.title)")
                    }
                }
                .frame(height: PopupBlockLayout.row)
            }
            if expanded, c.meta != nil || c.flow != nil || c.actions.count > 1 {
                VStack(alignment: .leading, spacing: 0) {
                    if let meta = c.meta {
                        Text(meta).font(PDType.meta).foregroundStyle(theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
                    }
                    if let flow = c.flow {
                        HStack(spacing: 8) {
                            tile(flow.from)
                            VStack(spacing: 1) {
                                Image(systemName: flow.verbSymbol).font(.system(size: 15, weight: .semibold))
                                Text(flow.verb).font(PDType.small)
                            }
                            .foregroundStyle(theme.secondaryInk)
                            .fixedSize()
                            tile(flow.to)
                        }
                        .padding(.top, 8)
                    }
                    if c.actions.count > 1 {
                        actions(short: true, skipPrimary: true).padding(.top, 10)
                    }
                }
                .padding(.trailing, 6)
                .padding(.bottom, 12)
                .transition(.opacity)
            }
        }
        .padding(.leading, 20).padding(.trailing, 14)
        .frame(maxWidth: .infinity, alignment: .topLeading)
        .fixedSize(horizontal: false, vertical: true)
        .contentShape(Rectangle())
    }
}

// MARK: Shared parts

extension PopupCard {
    /// The first row of Hairline and Handoff: the source tag, then the state.
    var sourceRow: some View {
        HStack(spacing: 5) {
            PopupSourceTag()
            PopupSourceTag.dot(12)
            statePill
        }
    }

    /// The state in its symbol and word, filled in its role's colour.
    var statePill: some View { PDPill(c.state, symbol: c.symbol, role: c.level.role, filled: true).fixedSize() }

    /// The usage number in a compact row: "88%".
    @ViewBuilder func badgeText(_ size: CGFloat) -> some View {
        if let badge = c.badge {
            HStack(alignment: .firstTextBaseline, spacing: 1) {
                Text(badge.value).font(PDType.font(size, .heavy)).monospacedDigit()
                Text(badge.unit).font(PDType.small.weight(.bold))
            }
            .foregroundStyle(signal)
            .fixedSize()
        }
    }

    /// `skipPrimary`: Capsule keeps its filled button in the top row instead.
    func actions(short: Bool = false, skipPrimary: Bool = false) -> some View {
        HStack(spacing: PDSpace.gap) {
            ForEach(Array(c.actions.enumerated()), id: \.offset) { i, a in
                if !(skipPrimary && i == 0) {
                    Button(short ? a.short : a.title) { onAction(a.id) }
                        .pdButton(i == 0 ? .filled : .quiet, tip: a.help)
                }
            }
            if c.canSnooze, row == nil { snoozeMenu }
            if c.canCopy { copyButton }
            Spacer(minLength: 0)
        }
    }

    var copyButton: some View {
        Button(action: copyForAgent) {
            Image(systemName: AgentCopy.symbol(isCopied)).frame(width: 14)
        }
        .pdButton(.quiet, tip: isCopied ? "Copied" : AgentCopy.tip)
        .fixedSize()
        .accessibilityLabel(AgentCopy.title(isCopied))
    }

    var snoozeMenu: some View {
        Menu("Snooze") {
            ForEach(snoozeChoices, id: \.id) { choice in Button(choice.label) { onAction(choice.id) } }
        }
        .menuStyle(.borderlessButton)
        .fixedSize()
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
