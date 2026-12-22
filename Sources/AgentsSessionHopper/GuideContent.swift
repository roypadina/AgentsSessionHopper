import AppKit
import SessionHopperCore
import SwiftUI

/// The app's side of the guide kit (GuideState.swift + GuideWindow.swift are vendored and identical everywhere): the
/// adapter, the pages and their pictures. A change users can see updates this file in the same change: a `news` page
/// stamped NEXT (or, for a feature that has one, an updated stamp of NEXT plus a changed line), every `tour` page
/// that describes it, and the CHANGELOG.
@MainActor
enum GuideApp {
    static let name = "AgentsSessionHopper"
    /// The app's site page, else its GitHub releases.
    static let releaseNotes = URL(string: "https://apps.roypadina.synology.me/apps/agents-session-hopper/")!
    /// Marketing version: one source for the app, the CLI and the tests (no bundle under `swift test`).
    static var version: String { HopperInfo.version }
    /// Other windows the guide waits for: Welcome, Setup, the Ko-fi card, the menu-bar window, a sheet (Add, Rename).
    static var isBusy: Bool {
        WelcomeWindow.isShowing || OnboardingWindow.isShowing || SupportPrompt.shared.showing
            || SupportPrompt.shared.popover?.isVisible == true || NSApp.windows.contains { $0.attachedSheet != nil }
    }
    /// Like every other AgentsSessionHopper window: Dock icon while open, brought to the front.
    static func present(_ window: NSWindow) {
        AccessoryWindows.shared.show(window)
    }

    /// A release with Added/Changed entries that deliberately gets no What's New page: set to that version.
    static let reviewedFor = "1.32.5"

    static let tour: [GuidePage] = [
        GuidePage(tour: "menu-bar", introduced: "1.25.0",
                  title: "Find it in the menu bar",
                  text: "Click the icon for the menu-bar window: one row per profile with its usage and what comes next. Right-click the icon for its menu, where AgentsSessionHopper Guide opens this guide again.",
                  picture: "The menu bar icon showing 88%, and the menu-bar window with three profiles and their usage.", art: .menuBar),
        GuidePage(tour: "profiles", introduced: "1.25.0",
                  title: "One profile per Claude account",
                  text: "Each of your own accounts gets its own Claude Code folder, logged in with Claude Code's own login. Run Setup Again… in Settings › General finds or adds them; Settings › Profiles lists them.",
                  picture: "Settings, Profiles: Personal, Work and Team, each with its folder and logged in.", art: .profiles),
        GuidePage(tour: "start", introduced: "1.25.0",
                  title: "Start Claude Code with sessionhopper",
                  text: "Run sessionhopper instead of claude, or let Setup add a shell alias so claude does it. Only sessions started this way can move to another profile.",
                  picture: "A terminal: sessionhopper starts on personal at 42%, and sessionhopper -P work starts on work.", art: .start),
        GuidePage(tour: "confirm", introduced: "1.25.0", updated: "1.26.0",
                  changed: "The question now also appears as a pop-up on your screen.",
                  title: "You confirm every move",
                  text: "Near a profile's limit, 85% by default, a pop-up and the menu-bar window ask whether to continue on a profile with room. Confirm, and the conversation goes on there when the turn ends. Or turn on Move without asking in Settings › Hand-off.",
                  picture: "A card: Work is near its usage limit at 88%, with Move to Personal at turn end, Not now and Hold.", art: .confirm),
        GuidePage(tour: "alert-styles", introduced: "1.26.0", updated: "1.27.0",
                  changed: "Two or more alerts at once now arrive as one group.",
                  title: "Alerts as pop-ups",
                  text: "Alerts appear as a pop-up at the top of the screen; news closes by itself. Point at or click a small one to open it; two or more arrive as one group. Settings › Alerts › Pop-up Style picks a style for each case.",
                  picture: "The defaults: a move or move question as a Handoff, warm-up as an Island, paid usage as a Capsule.", art: .styleLadder),
        GuidePage(tour: "full", introduced: "1.25.0",
                  title: "When a plan is full",
                  text: "Past 97%, by default, the plan counts as full: the session moves on, uses the account's extra usage if you allow it, or ends at its turn end and waits for the reset. Settings › Extra Usage sets which accounts may.",
                  picture: "Settings, Extra Usage: Work allowed at priority 5, and the order of use with three plans, then Work's extra usage.", art: .full),
        GuidePage(tour: "sessions", introduced: "1.25.0",
                  title: "Move, hold or pause by hand",
                  text: "Each profile's row has a menu of its sessions: move one to another profile at turn end, or Hold it. Right-click a row to pause that profile. The ⋯ menu moves all sessions together.",
                  picture: "Work's sessions menu: Move All 2 To, and a session's menu with Move to Personal, Move to Team and Hold.", art: .sessions)
    ]

    /// What's New pages, one per feature worth showing after an update. The adoption release starts with the
    /// standard page that points existing users at the tour.
    static let news: [GuidePage] = [
        GuidePage(news: "guide", introduced: "1.25.0",
                  title: "New: the AgentsSessionHopper Guide",
                  text: "A short guide walks through profiles, starting sessions, moves and full plans. Open it any time with AgentsSessionHopper Guide in the icon's right-click menu, the ⋯ menu or Settings › General.",
                  picture: "The first page of the AgentsSessionHopper Guide: the menu bar icon and the menu-bar window.", art: .menuBar,
                  guide: "menu-bar"),
        GuidePage(news: "alert-styles", introduced: "1.26.0",
                  title: "New alert styles",
                  text: "Alerts and the question whether to move now appear as AgentsSessionHopper's own pop-up instead of a macOS banner. Handoff shows the session going from one account to another, with each one's usage. Island, Capsule and Hairline are smaller.",
                  picture: "The same move question as a Handoff, from Work at 88% to Personal at 12%, and as an Island, a Capsule and a Hairline.", art: .styleTrio,
                  guide: "alert-styles"),
        GuidePage(news: "alert-style-cases", introduced: "1.26.0",
                  title: "A style for each case",
                  text: "Moves, usage warnings, hit limits and no room are a Handoff; warm-up is an Island and paid usage a Capsule. Change each in Settings › Alerts › Pop-up Style; Preview shows it and Restore Defaults brings these back.",
                  picture: "The defaults next to Settings, Alerts, Pop-up Style: a style and a Preview button for each case.", art: .styleCases,
                  guide: "alert-styles"),
        GuidePage(news: "alert-group", introduced: "1.27.0", updated: "1.31.0",
                  changed: "Dismiss All in the header clears the group; each row has its own X.",
                  title: "Several alerts arrive as one group",
                  text: "Two or more alerts at once arrive as one card, newest first. Click a row to open it in place. Dismiss All in the header clears every alert, and a row's X closes only that one.",
                  picture: "One card headed 3 alerts with Dismiss All: Paid usage, Near limit opened with Work at 88% going to Personal, and Moved.", art: .alertGroup,
                  guide: "alert-styles"),
        GuidePage(news: "idle-guard", introduced: "1.30.0",
                  title: "Idle guard wakes quiet sessions",
                  text: "A session that sits idle with unfinished work gets a short message after 20 minutes. The agent answers with sessionhopper guard done or guard wait. After three checks you get a \"Session may be stuck\" alert. Settings › General sets the time.",
                  picture: "Settings, General, Idle Guard: the Idle guard switch on and Check an idle session after 20 min, next to a terminal where the agent runs sessionhopper guard done.", art: .idleGuard),
        GuidePage(news: "weekly-hold", introduced: "1.31.0",
                  title: "Weekly hold",
                  text: "Turn on Settings › Hand-off › Weekly Hold, and an account at or above its weekly percent is not picked for a move, a new session or a hop until its window resets. The row shows when. A move you choose yourself still goes ahead.",
                  picture: "Settings, Hand-off, Weekly Hold: the switch on and Hold from 90%, above Work's row reading Held: weekly 92% ≥ 90%, resets Tue 01:06.", art: .weeklyHold),
        GuidePage(news: "limit-resets", introduced: "1.31.0",
                  title: "Limit resets on each profile row",
                  text: "A profile's row shows the claude.ai limit resets left on its account and the first use-by date. While one can be used, the row adds a hint to run /limit-reset in Claude Code on that profile. The app never uses a reset itself.",
                  picture: "Work's row: 1 limit reset, use by Dec 20, and Run /limit-reset in Claude Code on this profile.", art: .limitResets),
        GuidePage(news: "fixes", introduced: "1.32.2", updated: "1.32.5", changed: "Lists the fixes in this update",
                  title: "Fixes in this update",
                  text: "A session you hold on an API-key profile is no longer asked to move. A question about a paused profile now says it is paused, not near its usage limit. If the app quits while the support card is open, the card waits two weeks before it comes back.",
                  picture: "Settings, Profiles: Personal, Work and Team, each with its folder and logged in.", art: .profiles)
    ]
}

/// One picture per page; a What's New page adds its case here and its view in `GuidePicture`.
enum GuideArt: CaseIterable { case menuBar, profiles, start, confirm, full, sessions, styleTrio, styleLadder, styleCases, alertGroup, idleGuard, weeklyHold, limitResets }

/// One page's picture: drawn copies of the app's views with made-up, fixed data (the real rows need a state directory),
/// inert, fits 512 × 250.
struct GuidePicture: View {
    let art: GuideArt

    /// The card's prompt, as `SuggestionCard.headline` words it (GuideContentTests checks it).
    static let prompt = "Work is near its usage limit (88%). Continue this conversation on Personal?"

    var body: some View {
        switch art {
        case .menuBar:
            VStack(spacing: 6) {
                HStack(spacing: 14) {
                    Spacer()
                    Image(systemName: "wifi")
                    HStack(spacing: 3) {
                        Image(nsImage: MenuBarLabel.glyph)
                        Text("88%").monospacedDigit()
                    }
                    .padding(.horizontal, 6).padding(.vertical, 2)
                    .background(RoundedRectangle(cornerRadius: 4).fill(.primary.opacity(0.15)))
                    Text("Mon 9:41")
                }
                .font(.system(size: 13))
                .padding(.horizontal, 12)
                .frame(width: 400, height: 24)
                .background(.bar)
                MockPanel(rows: MockRow.three).padding(.leading, 40)
            }
        case .profiles:
            MockBox(width: 440) {
                ForEach(MockProfile.all, id: \.name) { p in
                    HStack {
                        VStack(alignment: .leading, spacing: 1) {
                            Text(p.label).bold()
                            Text("\(p.name) · \(p.dir)").font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Label("Logged in", systemImage: "checkmark.circle.fill").labelStyle(.titleAndIcon).font(.caption).foregroundStyle(.green)
                        MockPopUp("Default (1)")
                    }
                    .padding(.vertical, 4)
                    if p.name != MockProfile.all.last?.name { Divider() }
                }
            }
        case .start:
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    ForEach([Color.red, .yellow, .green], id: \.self) { Circle().fill($0.opacity(0.8)).frame(width: 10, height: 10) }
                }
                .padding(.bottom, 6)
                Text("~/Code/app $ sessionhopper")
                Text("[sessionhopper] ").foregroundStyle(.gray) + Text("starting on personal (42%)")
                Text(" ")
                Text("~/Code/api $ sessionhopper -P work")
                Text("[sessionhopper] ").foregroundStyle(.gray) + Text("starting on work (31%)")
            }
            .font(.system(size: 13, design: .monospaced))
            .foregroundStyle(.white)
            .padding(14)
            .frame(width: 440, alignment: .leading)
            .background(RoundedRectangle(cornerRadius: 10).fill(Color(white: 0.12)))
            .environment(\.colorScheme, .dark)
        case .confirm:
            VStack(alignment: .leading, spacing: 12) {
                VStack(alignment: .leading, spacing: 8) {
                    Text(Self.prompt).fixedSize(horizontal: false, vertical: true)
                    Text("~/Code/app · working").font(.caption).foregroundStyle(.secondary)
                    HStack {
                        Button("Move to Personal at turn end") {}.buttonStyle(.borderedProminent)
                        Button("Not now") {}
                        Button("Hold") {}
                    }
                    .controlSize(.small)
                }
                .padding(10)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(RoundedRectangle(cornerRadius: 8).fill(Color.orange.opacity(0.12)))
                MockRow.three[1]
            }
            .padding(14)
            .frame(width: PopoverView.width)
            .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 10))
            .allowsHitTesting(false)
        case .full:
            HStack(alignment: .top, spacing: 14) {
                MockBox(width: 250, header: "Extra Usage") {
                    ForEach([("Personal", "Not allowed"), ("Work", "Allowed, priority 5"), ("Team", "Not allowed")], id: \.0) { name, value in
                        HStack { Text(name); Spacer(); MockPopUp(value) }.padding(.vertical, 2)
                    }
                }
                MockBox(width: 200, header: "Order of Use") {
                    ForEach(Array([("Personal", "plan"), ("Work", "plan"), ("Team", "plan"), ("Work", "extra usage")].enumerated()), id: \.offset) { i, u in
                        HStack { Text("\(i + 1). \(u.0)"); Spacer(); Text(u.1).foregroundStyle(.secondary) }.padding(.vertical, 2)
                    }
                }
            }
        case .sessions:
            ZStack(alignment: .topLeading) {
                MockPanel(rows: [MockRow.three[1]])
                HStack(alignment: .top, spacing: 2) {
                    MockMenu(items: ["Move All 2 To ›", "-", "~/Code/app · working · 1a2b3c4d ›", "~/Code/api · idle · 3c4d5e6f ›"], selected: 2)
                    MockMenu(items: ["Move to Personal (42%)", "Move to Team (12%)", "-", "Hold"], selected: nil).padding(.top, 38)
                }
                .padding(.leading, 40).padding(.top, 84)
            }
            .frame(width: 480, height: 240, alignment: .topLeading)
        case .styleTrio:  // the same question: Handoff large, then the three smaller looks as they first appear
            HStack(alignment: .top, spacing: 18) {
                Self.labeled("Handoff", "The session, from one account to another") {
                    Self.popup(Popups.sample(.usageWarning), .handoff, scale: 0.47)
                }
                VStack(alignment: .leading, spacing: 10) {
                    ForEach([(AlertStyle.island, "a dark tab", 0.46), (.capsule, "a pill that opens", 0.37), (.hairline, "a flat card", 0.38)],
                            id: \.0) { style, line, scale in
                        Self.labeled(PopupStyleSection.name(style), line) { Self.popup(Popups.sample(.usageWarning), style, scale: scale) }
                    }
                }
            }
        case .alertGroup:
            Self.group
        case .idleGuard:  // a drawn copy of Settings › General › Idle Guard (the real one reads the config), and the agent's answer
            VStack(spacing: 14) {
                MockBox(width: 440, header: "Idle Guard") {
                    HStack { Text("Idle guard"); Spacer(); MockSwitch() }
                    Divider()
                    HStack { Text("Check an idle session after 20 min"); Spacer(); MockStepper() }
                }
                VStack(alignment: .leading, spacing: 4) {
                    Text("$ sessionhopper guard done \"tests pass\"")
                    Text("$ sessionhopper guard wait \"your OK to deploy\"")
                }
                .font(.system(size: 12, design: .monospaced))
                .foregroundStyle(.white)
                .padding(10)
                .frame(width: 440, alignment: .leading)
                .background(RoundedRectangle(cornerRadius: 8).fill(Color(white: 0.12)))
                .environment(\.colorScheme, .dark)
            }
            .allowsHitTesting(false)
        case .weeklyHold:  // a drawn copy of Settings › Hand-off › Weekly Hold, and the held profile row
            VStack(spacing: 12) {
                MockBox(width: 440, header: "Weekly Hold") {
                    HStack { Text("Hold accounts at a weekly limit"); Spacer(); MockSwitch() }
                    Divider()
                    HStack { Text("Hold from").padding(.leading, 16); Spacer(); Text("90%").monospacedDigit(); MockStepper() }
                }
                MockPanel(rows: [MockRow(name: "Work", symbol: "exclamationmark.triangle.fill", color: .orange, pct: 92, window: "7d",
                                         next: "Held: weekly 92% ≥ 90% · resets Tue 01:06", sessions: 0)], title: false)
            }
            .allowsHitTesting(false)
        case .limitResets:
            MockPanel(rows: [MockRow(name: "Work", symbol: "checkmark.circle.fill", color: .green, pct: 42, window: "5h",
                                     next: "Lasts until reset at 18:00 (~3H)", sessions: 1,
                                     resets: "1 limit reset · use by Dec 20", hint: "Run /limit-reset in Claude Code on this profile")])
        case .styleLadder:
            Self.rows(Self.ladder.map { ($0.0, PopupStyleSection.name($0.1.defaultStyle), $0.1.defaultStyle, Popups.sample($0.1)) })
        case .styleCases:
            HStack(alignment: .center, spacing: 12) {
                VStack(alignment: .leading, spacing: 10) {
                    ForEach([("Handoff · moves, limits", AlertKind.usageWarning), ("Island · warm-up", .warmup),
                             ("Capsule · paid usage", .paid)], id: \.0) { caption, kind in
                        VStack(alignment: .leading, spacing: 4) {
                            Text(caption).font(.caption2.weight(.semibold)).foregroundStyle(.secondary).lineLimit(1)
                            Self.popup(Popups.sample(kind), kind.defaultStyle, scale: 0.27)
                        }
                    }
                }
                .frame(width: 160, alignment: .leading)
                Form { PopupStyleSection(config: HopperConfig()) }
                    .formStyle(.grouped)
                    .scrollContentBackground(.hidden)
                    .scrollDisabled(true)
                    .frame(width: SettingsView.width, height: 470)
                    .scaleEffect(0.44, anchor: .topLeading)
                    .frame(width: SettingsView.width * 0.44, height: 470 * 0.44, alignment: .topLeading)
            }
        }
    }

    /// The real group block (newest first: paid, near limit clicked open, moved), scaled to fit, inert.
    @MainActor static var group: some View {
        let model = BlockModel()
        model.rows = [AlertKind.paid, .usageWarning, .switched].map { kind in
            PopupBlockRow(id: kind.rawValue, content: Popups.sample(kind).content)
        }
        model.state.toggle(model.rows[1])
        let scale: CGFloat = 0.62
        return AlertBlockContent(model: model) { _, _ in }
            .disabled(true)
            .frame(width: PopupBlockLayout.width, height: model.height)
            .scaleEffect(scale, anchor: .topLeading)
            .frame(width: PopupBlockLayout.width * scale, height: model.height * scale, alignment: .topLeading)
    }

    /// The defaults in three steps: the cases each covers and the kind whose sample shows it.
    static let ladder: [(String, AlertKind)] = [("Moves, warnings, limits, no room", .usageWarning), ("Warm-up", .warmup), ("Paid usage", .paid)]

    /// Name and line on the left, the real pop-up on the right, one row per style.
    private static func rows(_ rows: [(String, String, AlertStyle, PopupItem)]) -> some View {
        Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 16) {
            ForEach(rows, id: \.2) { name, line, style, item in
                GridRow {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(name).font(.callout.weight(.semibold))
                        Text(line).font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    }
                    .frame(width: 150, alignment: .leading)
                    // about 300 pt wide each, so the picture keeps a margin inside its 512 pt box
                    popup(item, style, scale: style == .island ? 0.64 : style == .capsule ? 0.51 : style == .handoff ? 0.45 : 0.53)
                }
            }
        }
    }

    /// A style's name and short line above its picture.
    private static func labeled(_ name: String, _ line: String, @ViewBuilder _ picture: () -> some View) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            (Text(name).font(.callout.weight(.semibold)) + Text("  \(line)").font(.caption).foregroundStyle(.secondary)).lineLimit(1)
            picture()
        }
    }

    /// A real pop-up as it first appears (compact styles collapsed unless critical), transparent inset cropped,
    /// scaled down, inert.
    static func popup(_ item: PopupItem, _ style: AlertStyle, scale: CGFloat) -> some View {
        let g = style.shape.geometry(item.content)
        let size = item.pinnedOpen ? g.open : g.collapsed ?? g.open
        return AlertContent(state: PanelState(item: item, style: style), onAction: { _ in })
            .disabled(true)
            .frame(width: size.width, height: size.height, alignment: .top)
            .scaleEffect(scale, anchor: .topLeading)
            .frame(width: size.width * scale, height: size.height * scale, alignment: .topLeading)
    }
}

/// Made-up profiles for the pictures: never the user's own.
private struct MockProfile {
    let label: String, name: String, dir: String
    static let all = [MockProfile(label: "Personal", name: "personal", dir: "~/.claude"),
                      MockProfile(label: "Work", name: "work", dir: "~/.claude-work"),
                      MockProfile(label: "Team", name: "team", dir: "~/.claude-team")]
}

/// A copy of `ProfileRow`'s layout with fixed values (the real row reads the state directory and the clock).
private struct MockRow: View {
    let name: String, symbol: String, color: Color, pct: Double, window: String, next: String, sessions: Int
    var resets: String?, hint: String?

    static let three = [
        MockRow(name: "Personal", symbol: "checkmark.circle.fill", color: .green, pct: 42, window: "5h", next: "Lasts until reset at 18:00 (~3H)", sessions: 1),
        MockRow(name: "Work", symbol: "exclamationmark.triangle.fill", color: .orange, pct: 88, window: "5h", next: "At this pace: full ≈ 16:40", sessions: 2),
        MockRow(name: "Team", symbol: "checkmark.circle.fill", color: .green, pct: 12, window: "7d", next: "Ready", sessions: 0)
    ]

    var body: some View {
        HStack(alignment: .top, spacing: 8) {
            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 8) {
                    Image(systemName: symbol).foregroundStyle(color).frame(width: 14)
                    Text(name).lineLimit(1).frame(width: ProfileRow.nameWidth, alignment: .leading)
                    Gauge(value: pct, in: 0...100) { EmptyView() }.gaugeStyle(.linearCapacity).tint(color)
                    Text("\(window) \(Int(pct))%").monospacedDigit().foregroundStyle(.secondary).frame(width: ProfileRow.usageWidth, alignment: .trailing)
                }
                Text(next).font(.caption).foregroundStyle(.secondary).padding(.leading, 22)
                if let resets {
                    Label(resets, systemImage: "arrow.counterclockwise").font(.caption).foregroundStyle(.secondary).padding(.leading, 22)
                }
                if let hint { Text(hint).font(.caption).foregroundStyle(.secondary).padding(.leading, 44) }
            }
            HStack(spacing: 2) {
                Text("\(sessions) session\(sessions == 1 ? "" : "s")")
                Image(systemName: "chevron.down").font(.caption2)
            }
            .frame(width: 84, alignment: .trailing)
            .opacity(sessions == 0 ? 0 : 1)
        }
    }
}

/// A copy of the menu-bar window's header and rows.
private struct MockPanel: View {
    let rows: [MockRow]
    var title = true

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            if title { HStack(spacing: 8) {
                Text("AgentsSessionHopper").font(.headline)
                Spacer()
                Image(systemName: "arrow.clockwise")
                Image(systemName: "gearshape")
                Image(systemName: "ellipsis.circle")
            } }
            VStack(alignment: .leading, spacing: 10) {
                ForEach(rows, id: \.name) { $0 }
            }
        }
        .padding(14)
        .frame(width: PopoverView.width)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
    }
}

/// A grouped Settings section.
private struct MockBox<Content: View>: View {
    let width: CGFloat
    var header: String?
    @ViewBuilder let content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if let header { Text(header).font(.headline) }
            VStack(alignment: .leading, spacing: 4) { content }
                .padding(10)
                .background(.background.secondary, in: RoundedRectangle(cornerRadius: 8))
                .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(.separator))
        }
        .frame(width: width)
    }
}

/// An enabled macOS switch, drawn on (the real one greys out in an inactive render window).
private struct MockSwitch: View {
    var body: some View {
        Capsule().fill(Color.accentColor).frame(width: 38, height: 22)
            .overlay(alignment: .trailing) { Circle().fill(.white).frame(width: 18, height: 18).padding(2).shadow(radius: 0.5) }
    }
}

/// A macOS stepper: two small arrows in one rounded box.
private struct MockStepper: View {
    var body: some View {
        VStack(spacing: 1) {
            Image(systemName: "chevron.up"); Image(systemName: "chevron.down")
        }
        .font(.system(size: 8, weight: .bold))
        .padding(.horizontal, 6).padding(.vertical, 3)
        .background(.background, in: RoundedRectangle(cornerRadius: 5))
        .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(.separator))
    }
}

/// A pop-up button's look, without one.
private struct MockPopUp: View {
    let title: String
    init(_ title: String) { self.title = title }

    var body: some View {
        HStack(spacing: 4) {
            Text(title)
            Image(systemName: "chevron.up.chevron.down").font(.caption2)
        }
        .padding(.horizontal, 7).padding(.vertical, 2)
        .background(.background, in: RoundedRectangle(cornerRadius: 5))
        .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(.separator))
    }
}

/// An open menu; "-" is a separator.
private struct MockMenu: View {
    let items: [String]
    let selected: Int?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(items.enumerated()), id: \.offset) { i, item in
                if item == "-" {
                    Divider().padding(.vertical, 4)
                } else {
                    Text(item)
                        .foregroundStyle(i == selected ? .white : .primary)
                        .padding(.horizontal, 8).padding(.vertical, 3)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .background(RoundedRectangle(cornerRadius: 4).fill(i == selected ? Color.accentColor : .clear))
                }
            }
        }
        .font(.system(size: 13))
        .padding(5)
        .fixedSize()
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 7))
        .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(.separator))
        .shadow(radius: 6, y: 2)
    }
}
