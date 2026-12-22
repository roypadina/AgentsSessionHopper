import SessionHopperCore
import SwiftUI

/// The menu-bar window: what needs the user, then one row per profile. Sessions sit in a menu on their profile's
/// row and the hand-off history in Settings > Log, so the window stays the same short size.
struct PopoverView: View {
    /// Room for the widest row: "7d 100%" and a name like "second-team" (PopoverFitTests checks both).
    static let width: CGFloat = 373
    @ObservedObject var model: AppModel
    var openSettings: () -> Void = {}

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("AgentsSessionHopper").font(.headline)
                Spacer()
                Button { model.refreshUsage() } label: { Image(systemName: "arrow.clockwise") }
                    .buttonStyle(.borderless)
                    .disabled(model.refreshing)
                    .keyboardShortcut("r")
                    .help(model.refreshing ? "Refreshing usage…" : "Refresh usage now (one tiny request per profile)")
                    .accessibilityLabel("Refresh usage")
                Button(action: openSettings) { Image(systemName: "gearshape") }
                    .buttonStyle(.borderless)
                    .keyboardShortcut(",")
                    .help("Settings")
                    .accessibilityLabel("Settings")
                MoreMenu(model: model)
            }

            ForEach(model.snapshot.attentionGroups) { SuggestionCard(model: model, group: $0) }
            #if DEBUG
            ForEach(model.debugGroups) { SuggestionCard(model: model, group: $0) }
            #endif

            VStack(alignment: .leading, spacing: 10) {
                if model.config.profiles.isEmpty {
                    Text("No profiles yet.").font(.callout).foregroundStyle(.secondary)
                    Button("Set Up Profiles…") { OnboardingWindow.show(model: model) }
                }
                ForEach(model.config.profiles) { ProfileRow(model: model, profile: $0) }
            }

            if let err = model.lastError {
                Text(err).font(.caption).foregroundStyle(.red)
            }
        }
        .padding(14)
        .frame(width: Self.width)
    }
}

/// The right-click menu's items, for people who never right-click (MBX-12). The gear next to it is Settings.
struct MoreMenu: View {
    @ObservedObject var model: AppModel

    var body: some View {
        Menu {
            MoveAllMenu(model: model)
            Menu("Pause or Resume") {
                ForEach(model.config.profiles) { p in PauseMenu(model: model, profile: p) }
            }
            Button("Show Hand-off Log") { StatusMenu.shared.switchLog() }
            Divider()
            Button("Report a Bug…") { FeedbackWindow.show(.bug) }
            Button("Request a Feature…") { FeedbackWindow.show(.feature) }
            Button("Contribute") { NSWorkspace.shared.open(StatusMenu.contribute) }
            Button("About AgentsSessionHopper") { AboutWindow.show() }
            Button("AgentsSessionHopper Guide") { GuideWindow.showTour() }
            if GuideLauncher.hasNews {
                Button(GuideLauncher.hasPendingNews ? "What's New in AgentsSessionHopper · New" : "What's New in AgentsSessionHopper") { GuideWindow.showNews() }
            }
            Button("Support on Ko-fi ☕") { NSWorkspace.shared.open(HopperInfo.koFi) }
            Divider()
            Button("Quit AgentsSessionHopper") { NSApplication.shared.terminate(nil) }.keyboardShortcut("q")
        } label: {
            Image(systemName: "ellipsis.circle")
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .fixedSize()
        .help("More")
        .accessibilityLabel("More")
    }
}

/// One profile: state, the fullest window, and the one fact that matters next (when it switches at this pace,
/// when it is free again, or that it is ready). Both windows and the reset are in the tooltip.
struct ProfileRow: View {
    static let nameWidth: CGFloat = 83, usageWidth: CGFloat = 58
    @ObservedObject var model: AppModel
    let profile: Profile

    var body: some View {
        let s = model.snapshot
        let l = s.limits[profile.name]
        let w = l?.blocking(now: s.now)
        let five = l?.fiveHour.flatMap { $0.isLive(now: s.now) ? $0.usedPercentage : nil }
        let week = l?.sevenDay.flatMap { $0.isLive(now: s.now) ? $0.usedPercentage : nil }
        let sessions = s.sessions(on: profile.name)
        let severity = model.severity(profile.name)
        let next = outlook(l, active: !sessions.isEmpty, now: s.now)
        let grants = LimitResets.read(profile, home: model.env.home.path, now: s.now)
        let resets = LimitResets.summary(grants, now: s.now)
        let resetHint = LimitResets.hint(grants, now: s.now)
        // An API-key profile has no plan windows: no gauge; its name takes that room and the spend sits where usage does.
        let spend = profile.isGateway ? model.spend[profile.name] : nil
        HStack(alignment: .top, spacing: 8) {
            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 8) {
                    if profile.isGateway, severity != .paused {
                        Image(systemName: "dollarsign.circle").foregroundStyle(.secondary).frame(width: 14)
                    } else {
                        Image(systemName: severity.symbol).foregroundStyle(severity.color).frame(width: 14)
                    }
                    if profile.isGateway {
                        Text(profile.displayName).lineLimit(1).truncationMode(.middle).frame(maxWidth: .infinity, alignment: .leading)
                        if let spend { Text(spend.amount).monospacedDigit().foregroundStyle(.secondary).fixedSize() }
                    } else {
                        Text(profile.displayName).lineLimit(1).frame(width: Self.nameWidth, alignment: .leading)
                        Gauge(value: min(w?.window.usedPercentage ?? 0, 100), in: 0...100) { EmptyView() }
                            .gaugeStyle(.linearCapacity)
                            .tint(severity.color)
                            .opacity(w == nil ? 0 : 1)
                        Text(w.map { "\($0.name) \(percentText($0.window.usedPercentage))" } ?? "–")
                            .monospacedDigit().foregroundStyle(.secondary).frame(width: Self.usageWidth, alignment: .trailing)
                    }
                }
                if let email = s.emails[profile.name] {
                    Text(email).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle).padding(.leading, 22)
                }
                Text(next).font(.caption).foregroundStyle(.secondary).padding(.leading, 22)
                if let resets {
                    Label(resets, systemImage: "arrow.counterclockwise").font(.caption).foregroundStyle(.secondary).padding(.leading, 22)
                        .help("claude.ai limit resets on this account (Settings › Usage), read from Agents Monitor. Use one with /limit-reset in Claude Code.")
                }
                if let resetHint {
                    Text(resetHint).font(.caption).foregroundStyle(.secondary).padding(.leading, 44)
                }
            }
            .help([profile.displayName == profile.name ? profile.name : "\(profile.displayName) (\(profile.name))", five.map { "5h \(percentText($0))" }, week.map { "7d \(percentText($0))" }, l?.note(now: s.now)]
                .compactMap { $0 }.filter { !$0.isEmpty }.joined(separator: " · "))
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(profile.isGateway
                ? "\(profile.displayName), pay per use" + (spend.map { ", spent \($0.amount) \($0.period)" } ?? "")
                : "\(profile.displayName), \(s.emails[profile.name].map { $0 + ", " } ?? "")\(severity.spoken), 5-hour usage \(spoken(five)), weekly \(spoken(week))")
            .accessibilityValue([next, resets, resetHint].compactMap { $0 }.joined(separator: ", "))

            SessionsMenu(model: model, sessions: sessions)
                .frame(width: 84, alignment: .trailing)
                .opacity(sessions.isEmpty ? 0 : 1)
                .disabled(sessions.isEmpty)
                .accessibilityHidden(sessions.isEmpty)
        }
        .contentShape(Rectangle())
        .contextMenu { PauseMenu(model: model, profile: profile) }
    }

    private func spoken(_ v: Double?) -> String { v.map { "\(Int($0.rounded())) percent" } ?? "unknown" }

    /// `active`: the profile has live sessions, so it is spending and a pace means something.
    private func outlook(_ l: ProfileLimits?, active: Bool, now: Double) -> String {
        if let until = profile.pausedUntil, until > now {
            return until >= Profile.pausedForever ? "Paused until you resume it" : "Paused until \(ProfileLimits.clock(until))"
        }
        if model.snapshot.signedOut.contains(profile.name) { return "Not logged in" }
        if let held = Policy(config: model.config, limits: model.snapshot.limits, now: now).holdNote(profile.name) { return held }
        if profile.isGateway { return "Pay per use" + (model.spend[profile.name].map { " · " + $0.period } ?? "") }
        guard let l else { return "No usage seen yet" }
        let c = model.config
        var text = "Ready"
        if let pct = l.percent(now: now) {
            let resets = l.blocking(now: now)?.window.resetsAt.map { ProfileLimits.resetAt($0, now: now) }
            if pct >= c.hard(profile.name) {
                text = l.freeAt(under: c.hard(profile.name), now: now).map { "Full · \(ProfileLimits.resetAt($0, now: now))" } ?? "Full"
            } else if active,
                      // Past the suggest threshold the session already stayed (held, asked, or no room), so the next event is full.
                      case let to = pct < c.suggest(profile.name) ? Policy(config: c, limits: model.snapshot.limits, now: now, signedOut: Set(model.snapshot.signedOut)).pickSlot(c.profiles, excluding: profile.name).flatMap { $0.extra ? nil : $0.profile } : nil,  // extra usage elsewhere is no plan to switch to
                      // No profile to switch to: it runs on until the hard threshold.
                      let at = l.reaches(to == nil ? c.hard(profile.name) : c.suggest(profile.name), now: now) {
                text = "At this pace: " + (to.map { "switch to \($0.displayName)" } ?? "full")
                    + (at <= now ? " soon" : " ≈ \(ProfileLimits.clock(at))")
            } else if active {
                text = resets.map { "Lasts until \($0)" } ?? "Has room"
            } else if pct >= c.suggest(profile.name) {
                text = "Near its limit" + (resets.map { " · \($0)" } ?? "")
            }
        }
        if now - l.sampledAt >= ProfileLimits.staleAfter { text += " · seen \(ProfileLimits.age(now - l.sampledAt)) ago" }
        return text
    }
}

/// Pause a profile (counts as full: nothing lands there, its sessions move off at turn end), or use it again.
/// In the profile row's context menu, the ⋯ menu and the right-click menu (MNU-2).
struct PauseMenu: View {
    @ObservedObject var model: AppModel
    let profile: Profile
    static let choices: [(String, String)] = [("For 30 Minutes", "30m"), ("For 1 Hour", "1h"), ("For 4 Hours", "4h"),
                                               ("Until Its 5-Hour Reset", "5h-reset"), ("Until Its Weekly Reset", "weekly-reset"),
                                               ("Until I Resume It", "forever")]

    var body: some View {
        if profile.isPaused(now: model.snapshot.now) {
            Button("Resume \(profile.displayName)") { model.pause(profile.name, nil) }
        } else {
            Menu("Pause \(profile.displayName)") {
                ForEach(Self.choices, id: \.1) { title, spec in
                    Button(title) { model.pause(profile.name, spec) }
                        .disabled(spec.hasSuffix("-reset") && Profile.pauseEnd(spec, limits: model.snapshot.limits[profile.name], now: model.snapshot.now) == nil)
                }
            }
        }
    }
}

/// Moves every live session to one profile at its turn end. Also in the right-click menu (MNU-2).
struct MoveAllMenu: View {
    @ObservedObject var model: AppModel

    var body: some View {
        let sessions = model.snapshot.sessions
        Menu("Move All Sessions To") {
            ForEach(model.config.profiles) { p in
                let n = sessions.filter { $0.record.profile != p.name }.count
                Button("\(p.displayName) (\(percentText(model.snapshot.percent(p.name))))") { model.moveAll(to: p.name) }
                    .disabled(n == 0 || p.isPaused(now: model.snapshot.now))
            }
        }
        .disabled(sessions.isEmpty)
        .help(sessions.isEmpty ? "No sessions running" : "Each session moves when its current turn ends")
    }
}

/// A profile's live sessions, each a submenu with its moves and hold.
struct SessionsMenu: View {
    @ObservedObject var model: AppModel
    let sessions: [LiveSession]

    var body: some View {
        Menu("\(sessions.count) session\(sessions.count == 1 ? "" : "s")") {
            if let from = sessions.first?.record.profile {
                Menu(sessions.count == 1 ? "Move It To" : "Move All \(sessions.count) To") {
                    ForEach(model.config.profiles.filter { $0.name != from }) { p in
                        Button("\(p.displayName) (\(percentText(model.snapshot.percent(p.name))))") { model.moveAll(from: from, to: p.name) }
                            .disabled(p.isPaused(now: model.snapshot.now))
                    }
                }
                Divider()
            }
            ForEach(sessions) { session in
                Menu(title(session)) {
                    ForEach(model.config.profiles.filter { $0.name != session.record.profile }) { p in
                        Button("Move to \(p.displayName) (\(percentText(model.snapshot.percent(p.name))))") { model.confirmMove(session, to: p.name) }
                            .disabled(p.isPaused(now: model.snapshot.now))
                    }
                    if session.pending != nil { Button("Cancel Move") { model.cancelMove(session) } }
                    Divider()
                    // "Hold every session" holds it too and only Settings turns that off, so releasing one here would do nothing.
                    Button(session.held ? "Release Hold" : "Hold") { model.hold(session, on: !session.held) }
                        .disabled(session.held && model.holdAll)
                        .help(session.held && model.holdAll ? "Hold every session is on. Turn it off in Settings > Hand-off." : "")
                }
            }
        }
        .menuStyle(.borderlessButton)
        .fixedSize()
    }

    /// "~/Code/app · working · 1a2b3c4d": the id tells apart sessions in one folder and matches `status`.
    private func title(_ session: LiveSession) -> String {
        var parts = (model.snapshot.names[session.id].map { [$0] } ?? []) + [model.tilde(session.record.cwd), session.busy ? "working" : "idle"]
        if session.held { parts.append("held") }
        if let t = session.waitingUntil { parts.append("parked, waits for a reset until \(ProfileLimits.clock(t))") }
        if let p = session.pending {
            parts.append(p.to == PendingMove.park ? "parks at turn end" : "moves to \(p.to == PendingMove.anywhere ? "next" : model.config.display(p.to)) at turn end")
        }
        parts.append(String(session.id.prefix(8)))
        return parts.joined(separator: " · ")
    }
}

/// The confirm prompt: nothing moves until the user says so (unless they opted in to moving without asking).
/// One card per profile and question, however many sessions it covers.
struct SuggestionCard: View {
    @ObservedObject var model: AppModel
    let group: SuggestionGroup

    var body: some View {
        let sug = group.suggestion
        VStack(alignment: .leading, spacing: 8) {
            Text(SuggestionCard.headline(sug, count: group.sessions.count, config: model.config)).fixedSize(horizontal: false, vertical: true)
            Text(SuggestionCard.detail(group.sessions, tilde: model.tilde)).font(.caption).foregroundStyle(.secondary).lineLimit(2).truncationMode(.tail)
            HStack {
                Button(sug.to.map { "Move to \(model.config.display($0)) at turn end" } ?? "Move at turn end") { model.confirmMove(group) }
                    .buttonStyle(.borderedProminent)
                    .disabled(sug.to == nil)
                Button("Not now") { model.notNow(group) }
                Button("Hold") { model.hold(group) }
                    .help(group.sessions.count == 1 ? "Keep this session on its profile: no park, no automatic move."
                          : "Keep these \(group.sessions.count) sessions on their profile: no park, no automatic move.")
            }
            .controlSize(.small)
        }
        .padding(10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 8).fill(Color.orange.opacity(0.12)))
        .accessibilityElement(children: .contain)
    }

    /// One session: its folder and state. Several: how many work, then their folders. (Also the pop-up's meta line.)
    static func detail(_ s: [LiveSession], tilde: (String) -> String) -> String {
        if s.count == 1 { return "\(tilde(s[0].record.cwd)) · \(s[0].busy ? "working" : "idle")" }
        let busy = s.filter(\.busy).count
        let folders = Array(Set(s.map { tilde($0.record.cwd) })).sorted()
        return "\(s.count) sessions" + (busy > 0 ? ", \(busy) working" : "") + " · " + folders.joined(separator: ", ")
    }

    static func headline(_ s: Suggestion, count: Int, config: HopperConfig) -> String {
        let pct = s.percent.map { " (\(Int($0.rounded()))%)" } ?? ""
        let from = config.display(s.from)
        if s.reason == Suggestion.better, let to = s.to {
            return "\(config.display(to)) has room again. Continue \(count == 1 ? "this conversation" : "these \(count) conversations") on \(config.display(to)) instead of \(from) (\(s.detail ?? "fallback"))?"
        }
        let head = s.reason == "login" ? "\(from)'s Claude login expired." : s.reason == "limit" ? "\(from) hit its usage limit\(s.detail.map { " (\($0))" } ?? "")."
            : s.reason == "paused" ? "\(from) is paused." : "\(from) is near its usage limit\(pct)."
        let what = count == 1 ? "this conversation" : "these \(count) conversations"
        return head + (s.to.map { " Continue \(what) on \(config.display($0))?" } ?? " No other profile has room right now.")
    }
}
