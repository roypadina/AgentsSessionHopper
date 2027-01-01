import AppKit
import SessionHopperCore
import PadinaDesignSystem
import SwiftUI

/// The app's side of the guide kit (GuideState.swift + GuideWindow.swift are vendored and identical everywhere): the
/// adapter, the pages and their pictures. A change users can see updates this file in the same change: a `news` page
/// stamped NEXT (or, for a feature that has one, an updated stamp of NEXT plus a changed line), every `tour` page
/// that describes it, and the CHANGELOG.
@MainActor
enum GuideApp {
    static let name = "AgentsSessionHopper"
    /// The shared look with the app's accent: the guide window's colours.
    static let theme = Look.theme
    /// The app's site page, else its GitHub releases.
    static let releaseNotes = URL(string: "https://apps.roypadina.synology.me/apps/agents-session-hopper/")!
    /// Marketing version: one source for the app, the CLI and the tests (no bundle under `swift test`).
    static var version: String { HopperInfo.version }
    /// Other windows the guide waits for: Welcome, Setup, the Ko-fi card, the menu-bar window, a sheet (Add, Rename).
    static var isBusy: Bool {
        Updates.isPresenting || WelcomeWindow.isShowing || OnboardingWindow.isShowing || SupportPrompt.shared.showing
            || SupportPrompt.shared.popover?.isVisible == true || NSApp.windows.contains { $0.attachedSheet != nil }
    }
    /// Like every other AgentsSessionHopper window: Dock icon while open, brought to the front.
    static func present(_ window: NSWindow) {
        AccessoryWindows.shared.show(window)
    }

    /// A release with Added/Changed entries that deliberately gets no What's New page: set to that version.
    static let reviewedFor = "1.35.0"

    static let tour: [GuidePage] = [
        GuidePage(tour: "menu-bar", introduced: "1.25.0",
                  title: "Find it in the menu bar",
                  text: "Click the icon for the menu-bar window: one row per profile with its usage and what comes next. Right-click the icon for its menu, where AgentsSessionHopper Guide opens this guide again.",
                  picture: "The menu bar icon showing 88%, and the menu-bar window with three profiles and their usage.", art: .menuBar),
        GuidePage(tour: "profiles", introduced: "1.25.0",
                  title: "One profile per Claude account",
                  text: "Each of your own accounts gets its own Claude Code folder, logged in with Claude Code's own login. Run Setup Again… in Settings › General finds or adds them; Settings › Profiles lists them.",
                  picture: "Settings, Profiles: Personal, Work and Team, each with its folder and logged in.", art: .profiles),
        GuidePage(tour: "profile-file", introduced: "1.35.0",
                  title: "Take your profiles with you",
                  text: "In Settings › Profiles, choose Export… and save the list. On the other computer, choose Import from File… and review the preview. Existing settings and paid extra usage are opt-in. Sign in to each account that needs it.",
                  picture: "An import preview that adds Work in a new folder and leaves Personal as it is.", art: .profileFile),
        GuidePage(tour: "start", introduced: "1.25.0",
                  title: "Start Claude Code with sessionhopper",
                  text: "Run sessionhopper instead of claude, or let Setup add a shell alias so claude does it. Only sessions started this way can move to another profile.",
                  picture: "A terminal: sessionhopper starts on personal at 42%, and sessionhopper -P work starts on work.", art: .start),
        GuidePage(tour: "confirm", introduced: "1.25.0", updated: "1.26.0",
                  changed: "The question now also appears as a pop-up on your screen.",
                  title: "You are asked before a move",
                  text: "Near a profile's limit, 85% by default, a pop-up asks whether to go on with another profile. Confirm, and it moves when the turn ends. Settings › Hand-off can turn the question off. The VS Code side panel moves by itself at a limit.",
                  picture: "A card: Work is near its usage limit at 88%, with Move to Personal at turn end, Not now and Hold.", art: .confirm),
        GuidePage(tour: "alert-styles", introduced: "1.26.0", updated: "1.36.0",
                  changed: "Drag pop-ups to move them, or choose Snooze.",
                  title: "Alerts as pop-ups",
                  text: "Point at or click a small alert to open it. Drag any alert to move it, or choose Snooze to see it later if it still applies. Settings › Alerts › Pop-up Style picks a style for each case.",
                  picture: "The defaults: a move or move question as a Handoff, warm-up as an Island, paid usage as a Capsule.", art: .styleLadder),
        GuidePage(tour: "notification-history", introduced: "NEXT",
                  title: "Revisit your notifications",
                  text: "Open Notification History (⌘Y) from the icon’s right-click menu or the ⋯ menu. Open a row to see what happened. You can still answer a move question that is open. Set how long to keep history in Settings › General.",
                  picture: "Notification History: an open move question with its steps and buttons, and a move below it.", art: .notificationHistory),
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
        GuidePage(news: "look", introduced: "1.33.0",
                  title: "A new look",
                  text: "The menu-bar window has a card for each profile and a ring of their states in the header. Pop-ups keep their shapes in the new colours, and Island is no longer black. Settings has its pages in a sidebar.",
                  picture: "The menu-bar window in light and in dark, side by side: a ring in the header and a card each for Personal, Work and Team.", art: .look,
                  guide: "menu-bar"),
        GuidePage(news: "profile-file", introduced: "1.35.0",
                  title: "Export and import your profiles",
                  text: "Settings › Profiles can save a profile list to a file and preview it on another computer. The file leaves out sign-ins and keys. Use Undo Import to restore the previous settings while they still match the import.",
                  picture: "An import preview that adds Work in a new folder and leaves Personal as it is.", art: .profileFile,
                  guide: "profile-file"),
        GuidePage(news: "update-choice", introduced: "1.36.0",
                  title: "Updates and alerts on your terms",
                  text: "Choose when to hear about new versions in Settings › About. Drag alerts to move them or choose Snooze to see them later if they still apply.",
                  picture: "The Updates settings with Once a week selected and an update ready.", art: .updates, guide: "alert-styles"),
        GuidePage(news: "copy-for-agent", introduced: "NEXT",
                  title: "Copy for Agent",
                  text: "Choose Copy for Agent on a move question or an alert that needs attention. Paste the prompt into an agent session you already have open. The prompt includes read-only commands for checking what happened.",
                  picture: "A move question with the Copy for Agent button beside Snooze.", art: .copyForAgent, guide: "alert-styles"),
        GuidePage(news: "notification-history", introduced: "NEXT",
                  title: "Notification History",
                  text: "Revisit move questions, alerts and update notices in Notification History. See when they appeared, whether you snoozed them and how they ended. From an open question’s row, choose the same answer as on the pop-up.",
                  picture: "Notification History: an open move question with its steps and buttons, and a move below it.", art: .notificationHistory,
                  guide: "notification-history"),
        GuidePage(news: "fixes", introduced: "1.32.2", updated: "1.35.0", changed: "Lists the fixes in this update",
                  title: "Fixes in this update",
                  text: "A report or a request you typed but did not send is back when you open its window again, also after a quit, an update or a crash. The menu-bar window cuts a long profile name only when its row has no free room.",
                  picture: "Settings, Profiles: Personal, Work and Team, each with its folder and logged in.", art: .profiles)
    ]
}

/// One picture per page; a What's New page adds its case here and its view in `GuidePicture`.
enum GuideArt: CaseIterable { case menuBar, profiles, profileFile, start, confirm, full, sessions, styleTrio, styleLadder, styleCases, alertGroup, idleGuard, weeklyHold, limitResets, look, updates, copyForAgent, notificationHistory }

/// One page's picture: drawn copies of the app's views with made-up, fixed data (the real rows need a state directory),
/// inert, fits 512 × 250.
struct GuidePicture: View {
    let art: GuideArt

    /// The card's prompt, as `SuggestionCard.headline` words it (GuideContentTests checks it).
    static let prompt = "Work is near its usage limit (88%). Continue this conversation on Personal?"

    var body: some View {
        switch art {
        case .notificationHistory: HistoryGuidePicture()
        case .copyForAgent:
            Self.popup(Self.copyExample, .handoff, scale: 0.90, interactiveAppearance: true)
        case .updates: UpdateSettingsRows.example.frame(width: 474).environment(\.pdTheme, GuideApp.theme)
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
                MockPanel(rows: MockRow.three)
                    .fixedSize().scaleEffect(0.84, anchor: .top)
                    .frame(width: 400, height: 212, alignment: .top)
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
                        Label("Logged in", systemImage: "checkmark.circle.fill").labelStyle(.titleAndIcon).font(.caption).foregroundStyle(Look.good)
                        MockPopUp("Default (1)")
                    }
                    .padding(.vertical, 4)
                    if p.name != MockProfile.all.last?.name { Divider() }
                }
            }
        case .profileFile:
            PDSetupSheet("Import Profiles") {
                PDGroup("Adds") { PDBlock { Text("Add 'work' in a new folder at ~/.claude-work.") } }
                PDGroup("Stays") { PDBlock { Text("'personal' stays as it is.") } }
                PDGroup { PDToggle("Take over the settings too", isOn: .constant(false)) }
            } buttons: {
                Button("Cancel") {}.buttonStyle(PDButtonStyle(.quiet))
                Button("Import") {}.buttonStyle(PDButtonStyle(.filled))
            }
            .frame(width: 440)
            .fixedSize()
            .scaleEffect(0.88)
            .frame(height: 240)
            .environment(\.pdTheme, Look.theme)
            .allowsHitTesting(false)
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
            MockPanel(rows: [MockRow.three[1]], title: false, question: Self.prompt)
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
                .padding(.leading, 60).padding(.top, 98)
            }
            .frame(width: 480, height: 240, alignment: .topLeading)
        case .styleTrio:  // the same question: Handoff large, then the three smaller looks as they first appear
            HStack(alignment: .top, spacing: 18) {
                Self.labeled("Handoff", "from one account to another") {
                    Self.popup(Popups.sample(.usageWarning), .handoff, scale: 0.47)
                }
                VStack(alignment: .leading, spacing: 10) {
                    ForEach([(AlertStyle.island, "a small tab", 0.38), (.capsule, "a pill that opens", 0.335), (.hairline, "a flat card", 0.38)],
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
                MockPanel(rows: [MockRow(name: "Work", role: .turn, pct: 92, window: "7d",
                                         next: "Held: weekly 92% ≥ 90% · resets Tue 01:06", sessions: 0)], title: false)
            }
            .allowsHitTesting(false)
        case .limitResets:
            MockPanel(rows: [MockRow(name: "Work", role: .ready, pct: 42, window: "5h",
                                     next: "Lasts until reset at 18:00 (~3H)", sessions: 1,
                                     resets: "1 limit reset · use by Dec 20", hint: "Run /limit-reset in Claude Code on this profile")])
        case .look:  // the same window in light and dark
            HStack(spacing: 16) {
                ForEach([ColorScheme.light, .dark], id: \.self) { scheme in
                    MockPanel(rows: MockRow.three)
                        .fixedSize().scaleEffect(0.56, anchor: .top)
                        .frame(width: PopoverView.width * 0.56, height: 150, alignment: .top)
                        .environment(\.colorScheme, scheme)
                }
            }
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
                .zIndex(1)  // the capsule runs past its column, over the pane's margin
                PDPane(scrolls: false) { PopupStyleSection(config: HopperConfig()) }
                    .environment(\.pdTheme, Look.theme)
                    .frame(width: SettingsView.pageWidth, height: 470)
                    .clipped()
                    .scaleEffect(0.44, anchor: .topLeading)
                    .frame(width: SettingsView.pageWidth * 0.44, height: 470 * 0.44, alignment: .topLeading)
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
            .allowsHitTesting(false)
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
                    popup(item, style, scale: style == .island ? 0.5 : style == .capsule ? 0.44 : style == .handoff ? 0.45 : 0.53)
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
    private static var copyExample: PopupItem {
        var item = Popups.item(Popups.sampleGroup(folders: ["~/Code/app"]), config: Popups.sampleConfig,
                              tilde: { $0 }, usage: Popups.sampleUsage(work: 88))
        item.content.canSnooze = true
        return item
    }

    static func popup(_ item: PopupItem, _ style: AlertStyle, scale: CGFloat, interactiveAppearance: Bool = false) -> some View {
        let g = style.shape.geometry(item.content)
        let size = item.pinnedOpen ? g.open : g.collapsed ?? g.open
        return AlertContent(state: PanelState(item: item, style: style), onAction: { _ in })
            .disabled(!interactiveAppearance)
            .allowsHitTesting(false)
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

/// A profile's row with fixed values (the real one reads the state directory and the clock).
private struct MockRow: View {
    let name: String, role: PDRole, pct: Double, window: String, next: String, sessions: Int
    var resets: String?, hint: String?

    static let three = [
        MockRow(name: "Personal", role: .ready, pct: 42, window: "5h", next: "Lasts until reset at 18:00 (~3H)", sessions: 1),
        MockRow(name: "Work", role: .turn, pct: 88, window: "5h", next: "At this pace: full ≈ 16:40", sessions: 2),
        MockRow(name: "Team", role: .ready, pct: 12, window: "7d", next: "Ready", sessions: 0)
    ]

    var body: some View {
        HStack(alignment: .top, spacing: 8) {
            UsageRow(name: name, role: role, symbol: role == .turn ? AppModel.Severity.near.symbol : AppModel.Severity.ok.symbol,
                     percent: pct, usage: "\(window) \(Int(pct))%", next: next, resets: resets, hint: hint)
            Button {} label: { SessionsLabel(count: sessions) }
                .buttonStyle(PDButtonStyle(small: true))
                .fixedSize()
                .frame(width: UsageRow.sessionsWidth, alignment: .trailing)
                .opacity(sessions == 0 ? 0 : 1)
        }
        .usageCard()
    }
}

/// A copy of the menu-bar window's header and rows.
private struct MockPanel: View {
    let rows: [MockRow]
    var title = true
    var question: String?

    var body: some View {
        let box = RoundedRectangle(cornerRadius: PDRadius.notice, style: .continuous)
        VStack(alignment: .leading, spacing: 0) {
            if title {
                PanelBar(counts: [PDCount(.turn, rows.filter { $0.role == .turn }.count), PDCount(.ready, rows.filter { $0.role == .ready }.count)]) {
                    ForEach(["arrow.clockwise", "gearshape", "ellipsis.circle"], id: \.self) { PanelIcon($0) }
                }
            }
            VStack(alignment: .leading, spacing: PDSpace.gap) {
                if let question {
                    QuestionCard(text: question, detail: "~/Code/app · working", move: "Move to Personal at turn end", holdTip: "") { _ in }
                }
                ForEach(rows, id: \.name) { $0 }
            }
            .padding(10)
        }
        .frame(width: PopoverView.width)
        .background(Look.theme.window)
        .clipShape(box)
        .overlay(box.strokeBorder(Look.theme.stroke))
        .environment(\.pdTheme, Look.theme)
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
        Capsule().fill(Look.theme.accent).frame(width: 38, height: 22)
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
                        .foregroundStyle(i == selected ? Look.theme.onAccent : .primary)
                        .padding(.horizontal, 8).padding(.vertical, 3)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .background(RoundedRectangle(cornerRadius: 4).fill(i == selected ? Look.theme.accent : .clear))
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
