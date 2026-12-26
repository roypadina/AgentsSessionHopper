import PadinaDesignSystem
import SessionHopperCore
import SwiftUI

/// Own window, like AboutWindow: `showSettingsWindow:` is ignored on macOS 14+ and `openSettings`
/// needs a SwiftUI view, so neither works from the NSMenu or the MenuBarExtra panel.
@MainActor enum SettingsWindow {
    static var model: AppModel?
    private static var window: NSWindow?
    private static var toolbar: SettingsToolbar?

    static func show() {
        guard let model else { return }
        if window?.isVisible != true { UsageData.count("settingsOpened") }  // a re-show of an open window is not an open
        if window == nil {
            let nav = SettingsNav()
            let w = NSWindow(contentViewController: NSHostingController(rootView: SettingsView(model: model, nav: nav)))
            w.styleMask = [.titled, .closable]
            w.isReleasedWhenClosed = false
            let tb = SettingsToolbar(nav: nav, window: w)
            toolbar = tb
            w.center()
            window = w
        }
        if let window { AccessoryWindows.shared.show(window) }
        toolbar?.applyPending()
    }
}

final class SettingsNav: ObservableObject {
    @Published var tab: SettingsView.Tab = .general
}

/// Classic preferences toolbar: icon + label per tab, selected one highlighted, window title follows the tab.
@MainActor final class SettingsToolbar: NSObject, NSToolbarDelegate {
    private static let tabs: [(SettingsView.Tab, String, String)] = [
        (.general, "General", "gearshape"), (.handOff, "Hand-off", "arrow.triangle.swap"), (.extraUsage, "Extra Usage", "creditcard"), (.warmup, "Warm-up", "sunrise"), (.prompts, "Prompts", "text.bubble"), (.alerts, "Alerts", "bell"),
        (.profiles, "Profiles", "person.2"), (.commandLine, "Command line", "terminal"),
        (.log, "Log", "list.bullet.rectangle"), (.about, "About", "info.circle"),
    ]
    private let nav: SettingsNav
    private let window: NSWindow
    private let toolbar = NSToolbar(identifier: "SettingsToolbar")

    init(nav: SettingsNav, window: NSWindow) {
        self.nav = nav
        self.window = window
        super.init()
        toolbar.delegate = self
        toolbar.allowsUserCustomization = false
        window.toolbarStyle = .preference
        window.toolbar = toolbar
        select(.general)
        NotificationCenter.default.addObserver(forName: SettingsView.selectTab, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.applyPending() }
        }
    }

    func applyPending() {
        if let t = SettingsView.pendingTab { select(t); SettingsView.pendingTab = nil }
    }

    private func select(_ t: SettingsView.Tab) {
        nav.tab = t
        toolbar.selectedItemIdentifier = NSToolbarItem.Identifier(String(describing: t))
        window.title = Self.tabs.first { $0.0 == t }!.1
    }

    @objc private func clicked(_ sender: NSToolbarItem) {
        if let t = Self.tabs.first(where: { NSToolbarItem.Identifier(String(describing: $0.0)) == sender.itemIdentifier })?.0 { select(t) }
    }

    private var ids: [NSToolbarItem.Identifier] { Self.tabs.map { NSToolbarItem.Identifier(String(describing: $0.0)) } }
    func toolbarAllowedItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] { ids }
    func toolbarDefaultItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] { [.flexibleSpace] + ids + [.flexibleSpace] }
    func toolbarSelectableItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] { ids }
    func toolbar(_ toolbar: NSToolbar, itemForItemIdentifier id: NSToolbarItem.Identifier, willBeInsertedIntoToolbar: Bool) -> NSToolbarItem? {
        guard let t = Self.tabs.first(where: { NSToolbarItem.Identifier(String(describing: $0.0)) == id }) else { return nil }
        let item = NSToolbarItem(itemIdentifier: id)
        item.label = t.1
        item.image = NSImage(systemSymbolName: t.2, accessibilityDescription: t.1)
        item.target = self
        item.action = #selector(clicked)
        return item
    }
}

struct SettingsView: View {
    @ObservedObject var model: AppModel
    @ObservedObject var nav: SettingsNav

    enum Tab: Hashable { case general, handOff, extraUsage, warmup, prompts, alerts, profiles, commandLine, log, about }
    /// Set by the status-item menu; SettingsToolbar applies it (window already open → notification, else on show).
    static var pendingTab: Tab?
    static let selectTab = Notification.Name("SettingsView.selectTab")

    var body: some View {
        Group {
            switch nav.tab {
            case .general: GeneralSettings(model: model)
            case .handOff: HandOffSettings(model: model)
            case .extraUsage: ExtraUsageSettings(model: model)
            case .warmup: WarmupSettingsPane(model: model)
            case .prompts: PromptsSettings(model: model)
            case .alerts: AlertsSettings(model: model)
            case .profiles: ProfilesSettings(model: model)
            case .commandLine: CommandLineSettings(model: model)
            case .log: LogSettings(model: model)
            case .about: AboutSettings(model: model)
            }
        }
        .frame(width: SettingsView.width, height: min(nav.tab.height, (NSScreen.main?.visibleFrame.height ?? 800) - 90))  // one width, height per pane (SET-8): grouped Forms have no ideal height; capped so a small screen scrolls
        .fontDesign(.rounded).tint(Look.theme.accent)  // the rest of Settings stays the system's
    }
}

extension SettingsView {
    /// Ten toolbar tabs with their labels need more than the old 600 points.
    static let width: CGFloat = 680
}

extension SettingsView.Tab {
    /// Chosen from each pane's rows; re-pick when rows change.
    @MainActor var height: CGFloat {
        switch self {
        case .general: UsageData.endpoint().isEmpty ? 980 : 1090  // +Usage Data section
        case .handOff: 890  // +Weekly Hold section
        case .extraUsage: 780
        case .warmup: 900
        case .prompts: 560
        case .alerts: 900
        case .profiles: 460
        case .commandLine: 470
        case .log: 480
        case .about: 330
        }
    }
}

extension View {
    /// System Settings look for a Section footer (mac-design SET-6).
    func formFooter() -> some View {
        font(.subheadline).fontDesign(nil).foregroundStyle(.secondary)  // nil: `commands` stay monospaced
            .frame(maxWidth: .infinity, alignment: .leading)
            .multilineTextAlignment(.leading)
    }
}

private struct HandOffSettings: View {
    @ObservedObject var model: AppModel

    var body: some View {
        Form {
            Section {
                Toggle("Move without asking", isOn: binding(\.autoMove))
            } footer: {
                Text("Off by default. When on, a session past the threshold moves to the next profile with room at the end of its current turn, without a prompt. Every move is still written to the log. Use it only with accounts that are all yours.").formFooter()
            }
            Section {
                Toggle("Hold every session", isOn: Binding(get: { model.holdAll }, set: { model.setHoldAll($0) }))
            } footer: {
                Text("A held session stays on its profile: no park, no automatic move.").formFooter()
            }
            ThresholdSections(model: model)
            if let err = model.lastError { Text(err).foregroundStyle(.red) }
        }
        .formStyle(.grouped)
    }

    private func binding<T>(_ key: WritableKeyPath<HopperConfig, T>) -> Binding<T> {
        Binding(get: { model.config[keyPath: key] }, set: { v in model.update { $0[keyPath: key] = v } })
    }
}

/// The prompts AgentsSessionHopper gives sessions: after a move, and at every start.
private struct PromptsSettings: View {
    @ObservedObject var model: AppModel

    var body: some View {
        Form {
            ContinuePromptSection(model: model)
            SessionRulesSection(model: model)
        }
        .formStyle(.grouped)
    }
}

/// When an account counts as full: suggest and full thresholds, global and per account (part of Hand-off).
private struct ThresholdSections: View {
    @ObservedObject var model: AppModel
    private var claude: [Profile] { model.config.profiles.filter { !$0.isGateway } }

    var body: some View {
            Section {
                PercentStepper(title: "Suggest a move at", value: binding(\.suggestThreshold), range: 50...95)
                PercentStepper(title: "Plan counts as full at", value: binding(\.hardThreshold), range: 80...100)
            } header: { Text("Thresholds") } footer: {
                Text("Share of an account's 5-hour or weekly limit. From the first one you are asked to move to an account with room. Past the second the plan counts as full: the session moves on, uses the account's extra usage if allowed, or ends at its next turn end.").formFooter()
            }
            Section {
                Toggle("Hold accounts at a weekly limit", isOn: weeklyHoldOn)
                    .toggleStyle(.switch).controlSize(.mini)
                if model.config.weeklyBlockThreshold < 100 {
                    PercentStepper(title: "Hold from", value: binding(\.weeklyBlockThreshold), range: 50...99)
                        .padding(.leading, 16)
                }
                ForEach(claude) { p in
                    Picker("\(p.displayName): weekly hold", selection: weeklyHoldChoice(p.name)) {
                        Text("Same as above").tag(0)
                        Text("Never hold").tag(100)
                        Divider()
                        ForEach([70, 75, 80, 85, 90, 95], id: \.self) { Text("From \($0)%").tag($0) }
                    }
                }
            } header: { Text("Weekly Hold") } footer: {
                Text("An account whose weekly usage is at or above this is held: no move, new session or hop picks it until its weekly window resets. A move you choose yourself still goes ahead, with a warning. Sessions already running there keep running.").formFooter()
            }
            Section {
                ForEach(claude) { p in
                    Toggle("\(p.displayName): own thresholds", isOn: ownThresholds(p.name))
                        .toggleStyle(.switch).controlSize(.mini)
                    if p.suggestThreshold != nil || p.hardThreshold != nil {
                        PercentStepper(title: "Suggest a move at", value: profileValue(p.name, \.suggestThreshold, global: model.config.suggestThreshold), range: 50...95)
                            .padding(.leading, 16)
                        PercentStepper(title: "Plan counts as full at", value: profileValue(p.name, \.hardThreshold, global: model.config.hardThreshold), range: 80...100)
                            .padding(.leading, 16)
                    }
                }
            } header: { Text("Per Account") } footer: {
                Text("An account with its own thresholds is measured against them; the others use the values above.").formFooter()
            }
    }

    private func binding<T>(_ key: WritableKeyPath<HopperConfig, T>) -> Binding<T> {
        Binding(get: { model.config[keyPath: key] }, set: { v in model.update { $0[keyPath: key] = v } })
    }

    private var weeklyHoldOn: Binding<Bool> {
        Binding(get: { model.config.weeklyBlockThreshold < 100 },
                set: { on in model.update { $0.weeklyBlockThreshold = on ? 90 : 100 } })
    }

    /// 0 = the global value, 100 = never hold this account, else its own percent.
    private func weeklyHoldChoice(_ name: String) -> Binding<Int> {
        Binding(get: { Int(model.config.profile(named: name)?.weeklyBlockThreshold ?? 0) },
                set: { v in model.update { c in
                    if let i = c.profiles.firstIndex(where: { $0.name == name }) { c.profiles[i].weeklyBlockThreshold = v == 0 ? nil : Double(v) }
                } })
    }

    /// On: start from the global values; off: back to them.
    private func ownThresholds(_ name: String) -> Binding<Bool> {
        Binding(get: { model.config.profile(named: name).map { $0.suggestThreshold != nil || $0.hardThreshold != nil } ?? false },
                set: { on in model.update { c in
                    guard let i = c.profiles.firstIndex(where: { $0.name == name }) else { return }
                    c.profiles[i].suggestThreshold = on ? c.suggestThreshold : nil
                    c.profiles[i].hardThreshold = on ? c.hardThreshold : nil
                } })
    }

    private func profileValue(_ name: String, _ key: WritableKeyPath<Profile, Double?>, global: Double) -> Binding<Double> {
        Binding(get: { model.config.profile(named: name)?[keyPath: key] ?? global },
                set: { v in model.update { c in
                    if let i = c.profiles.firstIndex(where: { $0.name == name }) { c.profiles[i][keyPath: key] = v }
                } })
    }
}

/// Extra usage per account and the order sessions use plans, extra usage and API keys in.
private struct ExtraUsageSettings: View {
    @ObservedObject var model: AppModel
    private var claude: [Profile] { model.config.profiles.filter { !$0.isGateway } }
    private var policy: Policy { Policy(config: model.config, limits: [:], now: 0) }

    var body: some View {
        Form {
            Section {
                ForEach(claude) { p in
                    Picker(p.displayName, selection: extra(p)) {
                        Text("Not allowed").tag(0)
                        Divider()
                        ForEach(1...10, id: \.self) { Text("Allowed, priority \($0)").tag($0) }
                    }
                    .accessibilityLabel("Extra usage of \(p.displayName)")
                }
            } header: { Text("Extra Usage") } footer: {
                Text("Allowed: once the account's plan is full, sessions may go on with its paid extra usage. Turn extra usage on in that account's Claude settings too. Lower priority numbers are used first; plans are 1 and API keys 10 by default. Not allowed: the session moves on or ends at its next turn end. A usage-limit stop marks extra usage used up until the plan resets.").formFooter()
            }
            Section {
                ForEach(Array(policy.useOrder(model.config.profiles).enumerated()), id: \.offset) { i, u in
                    LabeledContent("\(i + 1). \(u.slot.profile.displayName)") {
                        Text(u.slot.extra ? "extra usage" : u.slot.profile.isGateway ? "API key" : "plan").foregroundStyle(.secondary)
                    }
                }
            } header: { Text("Order of Use") } footer: {
                Text(model.config.gatewayUse == "manual" && model.config.profiles.contains(where: \.isGateway)
                     ? "Sessions use the first entry with room. API-key profiles are used only when you choose them." : "Sessions use the first entry with room.").formFooter()
            }
            if let err = model.lastError { Text(err).foregroundStyle(.red) }
        }
        .formStyle(.grouped)
    }

    /// 0 = not allowed, else allowed at that priority. Choosing writes the profile's own value.
    private func extra(_ p: Profile) -> Binding<Int> {
        Binding(get: { policy.allowsExtra(p) ? policy.extraPriority(p) : 0 },
                set: { v in model.update { c in
                    guard let i = c.profiles.firstIndex(where: { $0.name == p.name }) else { return }
                    c.profiles[i].extraUsage = v != 0
                    ExtraStore.clear(p.name, model.env.paths)  // a fresh choice forgets an earlier "used up"
                    if v != 0 { c.profiles[i].extraPriority = v == Policy.defaultExtraPriority ? nil : v }
                } })
    }

}

/// Warm-up (opt-in): start an account's 5-hour window before you do. Global settings; each account picks Default, On or Off.
struct WarmupSettingsPane: View {
    @ObservedObject var model: AppModel
    private var claude: [Profile] { model.config.profiles.filter { !$0.isGateway } }
    /// The default as it applies to a profile with no settings of its own.
    private var e: WarmupEffective { model.config.warmup(for: Profile(name: "", dir: "", exportConfigDir: false)) }
    /// The account whose cloud-job time field is open, and that time.
    @State private var cloudFor: String?
    @State private var cloudTime = Date()

    var body: some View {
        let ctx = Warmup.Context.load(model.env, now: model.snapshot.now)
        Form {
            Section {
                Toggle("Start 5-hour windows early", isOn: bind(\.enabled, false))
            } header: { Text("Warm-up") } footer: {
                Text("Experimental, off by default. On an account whose 5-hour window has ended, it sends one small request (\"reply ok\" on Haiku, no tools, nothing saved) so the next window starts before you do. Each window keeps the same allowance; nothing raises a limit. It uses Claude Code's own headless mode, but timing the window this way is not ordinary use and Anthropic has not spoken to it: use it at your own judgment.").formFooter()
            }
            Section {
                Picker("Planned start", selection: bind(\.delivery, "local")) {
                    Text("Sent by AgentsSessionHopper").tag("local")
                    Text("By my scheduled job").tag("scheduled")
                    Text("Both").tag("both")
                }
                if e.local {
                    Picker("When", selection: bind(\.mode, "smart")) {
                        Text("Before I usually start").tag("smart")
                        Text("At a fixed time").tag("fixed")
                    }
                    if e.mode == "smart" {
                        LabeledContent("Lead time") {
                            HStack(spacing: 6) {
                                Text(lead(e.lead)).monospacedDigit()
                                Stepper("Lead time", value: bind(\.leadMinutes, 120), in: Warmup.leadRange, step: 15).labelsHidden()
                                    .accessibilityValue(lead(e.lead))
                            }
                        }
                        Toggle("Until a day is learned, send at a set time", isOn: Binding(
                            get: { model.config.warmup.time != nil }, set: { on in model.update { $0.warmup.time = on ? "07:00" : nil } }))
                        if e.time != nil { timePicker("Send at", \.time) }
                        LabeledContent("Learned") {
                            Text(ctx.learned.values.allSatisfy { if case .learning = $0 { return true }; return false }
                                 ? "Still learning" + (e.time.map { ", sending at \(Warmup.hhmm($0))" } ?? ", nothing sent yet")
                                 : Warmup.describe(ctx.learned, fallback: e.time).joined(separator: "\n"))
                                .foregroundStyle(.secondary).multilineTextAlignment(.trailing)
                        }
                    } else {
                        timePicker("Send at", \.time)
                        dayToggles("On", \.days)
                    }
                }
                if e.delivery != "local" {
                    timePicker("My scheduled job runs at", \.scheduledTime)
                    dayToggles("On", \.scheduledDays)
                }
                Toggle("Also when a window resets while I work", isOn: bind(\.followResets, true))
                if e.delivery == "scheduled", e.followResets {
                    Toggle("Keep doing that with my scheduled job", isOn: bind(\.followResetsWhenScheduled, true))
                }
            } header: { Text("When") } footer: {
                Text("Before I usually start: it learns the time of your first prompt on each weekday (a few weeks) and sends the lead time before it. A window that resets while you work is started again at once, unless the new window would still be open at the next planned start. My scheduled job: a claude.ai scheduled task on that account, made with Create cloud job… below or by you (claude.ai/code/routines or /schedule); AgentsSessionHopper sends no planned request then and keeps its own clear of that time. Not yet verified: that a scheduled run starts the window.").formFooter()
            }
            Section {
                ForEach(claude) { p in
                    LabeledContent {
                        HStack(spacing: 8) {
                            Text(status(ctx, p)).foregroundStyle(.secondary).lineLimit(2).multilineTextAlignment(.trailing)
                            Picker("Warm-up for \(p.displayName)", selection: account(p)) {
                                Text("Default").tag(0)
                                Text("On").tag(1)
                                Text("Off").tag(2)
                            }
                            .labelsHidden().fixedSize()
                        }
                    } label: { Text(p.displayName) }
                    cloudRow(p)
                }
            } header: { Text("Accounts") } footer: {
                Text("Default follows the switch above. Paused accounts, accounts at their weekly park threshold and API-key profiles never get one, nor does an account a session is using right now. A cloud job is a claude.ai scheduled task that does the planned start while the Mac sleeps: making or turning one off runs one small request on that account through Claude Code's own RemoteTrigger tool, which Anthropic does not document and may change. Turn off only disables it; delete it at claude.ai/code/routines.").formFooter()
            }
            Section {
                LabeledContent("At most per account per day") {
                    HStack(spacing: 6) {
                        Text("\(e.maxPerDay)").monospacedDigit()
                        Stepper("At most per account per day", value: bind(\.maxPerDay, 4), in: 1...Warmup.hardCap).labelsHidden()
                            .accessibilityValue("\(e.maxPerDay)")
                    }
                }
                Toggle("Preview only", isOn: bind(\.dryRun, false))
                Toggle("Keep the Mac awake up to 30 minutes for a send that is due", isOn: bind(\.keepAwake, true))
            } header: { Text("Safety") } footer: {
                Text("Preview writes \"would send\" to the Log and sends nothing. A sleeping Mac cannot send: a send missed in sleep goes out after wake while its time still applies, and a closed lid always sleeps. sessionhopper warmup status shows the same plan in the terminal.").formFooter()
            }
            if let err = model.lastError { Text(err).foregroundStyle(.red) }
        }
        .formStyle(.grouped)
    }

    /// "Create cloud job…" (then a time and Create), or "Cloud job HH:MM · Turn off"; progress and errors inline.
    @ViewBuilder private func cloudRow(_ p: Profile) -> some View {
        let name = p.name
        LabeledContent {
            HStack(spacing: 8) {
                if model.cloudBusy.contains(name) {
                    ProgressView().controlSize(.small)
                    Text("Working…").foregroundStyle(.secondary)
                } else if p.warmup?.cloudJobId != nil {
                    Text("Cloud job \(p.warmup?.scheduledTime ?? "")").foregroundStyle(.secondary)
                    Button("Turn off") { model.cloudJob(name, time: nil) }
                } else if cloudFor == name {
                    DatePicker("Cloud job time", selection: $cloudTime, displayedComponents: .hourAndMinute).labelsHidden()
                    Button("Create") {
                        let c = Calendar.current.dateComponents([.hour, .minute], from: cloudTime)
                        model.cloudJob(name, time: (c.hour ?? 6) * 60 + (c.minute ?? 0))
                        cloudFor = nil
                    }
                    Button("Cancel") { cloudFor = nil }
                } else {
                    Button("Create cloud job…") {
                        let m = model.config.warmup(for: p).time ?? 6 * 60
                        cloudTime = Calendar.current.date(bySettingHour: m / 60, minute: m % 60, second: 0, of: Date()) ?? Date()
                        cloudFor = name
                    }
                }
            }
        } label: {
            Text("Cloud job").foregroundStyle(.secondary).padding(.leading, 12).accessibilityLabel("Cloud job for \(p.displayName)")
        }
        if let err = model.cloudErrors[name] { Text(err).foregroundStyle(.red).font(.callout) }
    }

    private func lead(_ m: Int) -> String { m % 60 == 0 ? "\(m / 60) h" : "\(m / 60) h \(m % 60) min" }

    private func bind<T>(_ kp: WritableKeyPath<WarmupSettings, T?>, _ def: T) -> Binding<T> {
        Binding(get: { model.config.warmup[keyPath: kp] ?? def }, set: { v in model.update { $0.warmup[keyPath: kp] = v } })
    }

    private func timePicker(_ title: String, _ kp: WritableKeyPath<WarmupSettings, String?>) -> some View {
        DatePicker(title, selection: Binding(
            get: {
                let m = model.config.warmup[keyPath: kp].flatMap(Warmup.minutes) ?? 7 * 60
                return Calendar.current.date(bySettingHour: m / 60, minute: m % 60, second: 0, of: Date()) ?? Date()
            },
            set: { d in
                let c = Calendar.current.dateComponents([.hour, .minute], from: d)
                model.update { $0.warmup[keyPath: kp] = Warmup.hhmm((c.hour ?? 0) * 60 + (c.minute ?? 0)) }
            }), displayedComponents: .hourAndMinute)
    }

    private func dayToggles(_ title: String, _ kp: WritableKeyPath<WarmupSettings, [Int]?>) -> some View {
        LabeledContent(title) {
            HStack(spacing: 4) {
                ForEach(1...7, id: \.self) { d in
                    let name = Calendar.current.shortWeekdaySymbols[d - 1]
                    Toggle(name, isOn: Binding(
                        get: { model.config.warmup[keyPath: kp]?.contains(d) ?? true },
                        set: { on in model.update { c in
                            var set = Set(c.warmup[keyPath: kp] ?? Array(1...7))
                            if on { set.insert(d) } else { set.remove(d) }
                            c.warmup[keyPath: kp] = set.count == 7 ? nil : set.sorted()
                        } }))
                    .toggleStyle(.button).controlSize(.small)
                    .accessibilityLabel(Calendar.current.weekdaySymbols[d - 1])
                }
            }
        }
    }

    /// 0 = default, 1 = on, 2 = off: the profile's own `enabled`.
    private func account(_ p: Profile) -> Binding<Int> {
        Binding(get: { p.warmup?.enabled.map { $0 ? 1 : 2 } ?? 0 },
                set: { v in model.update { c in
                    guard let i = c.profiles.firstIndex(where: { $0.name == p.name }) else { return }
                    var w = c.profiles[i].warmup ?? WarmupSettings()
                    w.enabled = v == 0 ? nil : v == 1
                    c.profiles[i].warmup = w == WarmupSettings() ? nil : w
                } })
    }

    /// "Open until 11:50", "Next 06:50", "Weekly limit 97%".
    private func status(_ ctx: Warmup.Context, _ p: Profile) -> String {
        let r = Warmup.row(ctx, p)
        guard r.enabled else { return "Off" }
        switch r.verdict {
        case "send": return "Due now"
        case "wait": return r.until.map { "Next \(Warmup.clock($0, now: Date().timeIntervalSince1970))" } ?? r.why
        default: return r.why.prefix(1).uppercased() + r.why.dropFirst()
        }
    }
}

/// Label on the left, value next to its stepper on the trailing edge.
private struct PercentStepper: View {
    let title: String
    @Binding var value: Double
    let range: ClosedRange<Double>

    var body: some View {
        LabeledContent(title) {
            HStack(spacing: 6) {
                Text("\(Int(value))%").monospacedDigit()
                Stepper(title, value: $value, in: range, step: 1).labelsHidden()
                    .accessibilityValue("\(Int(value)) percent")
            }
        }
    }
}

/// The user's own instructions for every supervised session (`HopperConfig.sessionRules`). Applies as you type (SET-4).
private struct SessionRulesSection: View {
    @ObservedObject var model: AppModel
    @State private var text = ""
    static let example = "When you need Fable for a subagent and this account's Fable or Opus limit is spent, run the task on another account instead: `sessionhopper delegate --model fable \"<a self-contained task>\"` (add `-- --permission-mode acceptEdits` if it must edit files) and use its answer."

    var body: some View {
        Section {
            TextEditor(text: $text).font(.system(.caption, design: .monospaced)).fontDesign(nil).frame(height: 90)
                .accessibilityLabel("Session rules")
                .onChange(of: text) { _, new in
                    let v = new.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? nil : new
                    if v != model.config.sessionRules { model.update { $0.sessionRules = v } }
                }
            HStack {
                Spacer()
                Button("Insert Example") { text = text.isEmpty ? Self.example : text + "\n" + Self.example }
                Button("Clear") { text = "" }.disabled(text.isEmpty)
            }
        } header: { Text("Session Rules") } footer: {
            Text("Your own instructions, given to every session started or resumed through AgentsSessionHopper. `sessionhopper delegate` hands one self-contained task to another of your accounts that still has that model and prints the answer; it counts against that account's own limits, and a spent account stays spent until its reset.").formFooter()
        }
        .onAppear { text = model.config.sessionRules ?? "" }
    }
}

/// The message a session that was cut off by a move resumes with. Idle sessions resume without one.
private struct ContinuePromptSection: View {
    @ObservedObject var model: AppModel
    @State private var text = ""

    var body: some View {
        Section {
            TextEditor(text: $text).font(.system(.caption, design: .monospaced)).fontDesign(nil).frame(height: 110)
                .accessibilityLabel("Continue prompt")
            HStack {
                Text(model.config.continuePrompt == nil ? "Built-in" : "Your own").foregroundStyle(.secondary)
                Spacer()
                Button("Reset to Built-in") { model.update { $0.continuePrompt = nil }; text = LaunchPlan.defaultContinuePrompt }
                Button("Save") { model.update { $0.continuePrompt = text == LaunchPlan.defaultContinuePrompt ? nil : text } }
                    .disabled(text == (model.config.continuePrompt ?? LaunchPlan.defaultContinuePrompt))
            }
        } header: { Text("Continue Prompt") } footer: {
            Text("Sent when a move cut work off. Placeholders: {reason} why it stopped, {jobs} and {crons} what was running, {from} and {to} profile names. \"[sessionhopper] \" is always put in front.").formFooter()
        }
        .onAppear { text = model.config.continuePrompt ?? LaunchPlan.defaultContinuePrompt }
    }
}

private struct ProfilesSettings: View {
    @ObservedObject var model: AppModel
    @State private var selection: String?
    @State private var adding = false
    @State private var removing: Profile?
    @State private var renaming: Profile?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            List(selection: $selection) {
                ForEach(model.config.profiles) { p in
                    ProfileSettingsRow(model: model, profile: p)
                        .accessibilityAction(named: "Rename") { renaming = p }
                        .accessibilityAction(named: "Move Up") { model.moveProfile(p.name, by: -1) }
                        .accessibilityAction(named: "Move Down") { model.moveProfile(p.name, by: 1) }
                }
                .onMove { model.moveProfiles(from: $0, to: $1) }
            }
            .listStyle(.bordered(alternatesRowBackgrounds: true))
            .contextMenu(forSelectionType: String.self) { names in
                if let p = names.first.flatMap(model.config.profile(named:)) { menu(p) }
            } primaryAction: { names in
                renaming = names.first.flatMap(model.config.profile(named:))  // double-click or Return
            }
            HStack(spacing: 8) {
                HStack(spacing: 0) {  // +/− under the list, like System Settings
                    Button { adding = true } label: { Image(systemName: "plus").frame(width: 24, height: 22) }
                        .help("Add Profile…").accessibilityLabel("Add Profile")
                    Divider().frame(height: 14)
                    Button { removing = selection.flatMap(model.config.profile(named:)) } label: { Image(systemName: "minus").frame(width: 24, height: 22) }
                        .help("Remove from List…").accessibilityLabel("Remove Profile from List")
                        .disabled(selection.flatMap(model.config.profile(named:)) == nil)  // a removed row may stay selected
                }
                .buttonStyle(.borderless)
                Spacer()
                let found = model.discovered
                if !found.isEmpty {
                    Button("Import \(found.count) Found (\(found.map(\.name).joined(separator: ", ")))") { model.importDiscovered() }
                        .help("Profiles on disk that are not in the list yet")
                }
                Button(model.checkingLogins ? "Checking…" : "Check Logins") { model.checkLogins() }
                    .disabled(model.checkingLogins)
            }
            .padding(.top, 6)
            Text("The list order is also the fallback order: drag to reorder. Lower priority numbers are preferred: Claude accounts default to 1, API-key profiles to 10. Profiles of equal priority are used in list order and don't trade places before one reaches its limit; a session moves back to a better priority as soon as one has room. Moving needs every profile to share one projects/ folder; profiles added here do.")
                .formFooter().fixedSize(horizontal: false, vertical: true)
                .padding(.top, 10)
            if let err = model.lastError { Text(err).foregroundStyle(.red).padding(.top, 6) }
        }
        .padding(20)
        .sheet(isPresented: $adding) { AddProfileSheet(model: model, isPresented: $adding) }
        .sheet(item: $renaming) { RenameProfileSheet(model: model, profile: $0) }
        .confirmationDialog("Remove \(removing?.displayName ?? "") from the list?", isPresented: Binding(get: { removing != nil }, set: { if !$0 { removing = nil } }),
                            presenting: removing) { p in
            Button("Remove", role: .destructive) { model.removeProfile(p.name) }
        } message: { p in
            Text(p.isGateway ? "Its key stays in the Keychain." : "Its folder and login stay on disk; add it again with Import.")
        }
    }

    @ViewBuilder private func menu(_ p: Profile) -> some View {
        let i = model.config.profiles.firstIndex { $0.name == p.name } ?? 0
        Button("Rename…") { renaming = p }
        Button("Move Up") { model.moveProfile(p.name, by: -1) }.disabled(i == 0)
        Button("Move Down") { model.moveProfile(p.name, by: 1) }.disabled(i == model.config.profiles.count - 1)
        Divider()
        Button("Remove from List…", role: .destructive) { removing = p }
    }
}

/// Display name (bold), login email, then `name · folder`; login state and priority on the trailing edge.
private struct ProfileSettingsRow: View {
    @ObservedObject var model: AppModel
    let profile: Profile

    var body: some View {
        let p = profile
        HStack {
            VStack(alignment: .leading, spacing: 1) {
                Text(p.displayName).bold()
                if let email = model.snapshot.emails[p.name] {
                    Text(email).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                }
                Text("\(p.name) · " + (p.isGateway ? "\(Gateway.kindName(p)) · pay per use" : model.tilde(p.dir)))
                    .font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
            }
            Spacer()
            LoginBadge(model: model, profile: p)
            Picker("Priority", selection: Binding(get: { p.priority ?? 0 }, set: { model.setPriority(p.name, $0 == 0 ? nil : $0) })) {
                Text("Default (\(model.priority({ var d = p; d.priority = nil; return d }())))").tag(0)
                Divider()
                ForEach(1...10, id: \.self) { Text("\($0)").tag($0) }
            }
            .labelsHidden().fixedSize()
            .help("Priority \(model.priority(p)): lower is preferred")
            .accessibilityLabel("Priority of \(p.displayName)")
        }
        .padding(.vertical, 4)
    }
}

/// A sheet, not an inline field: a TextField inside a List row with `.onMove` can lose its clicks to the drag.
struct RenameProfileSheet: View {
    @ObservedObject var model: AppModel
    let profile: Profile
    @Environment(\.dismiss) private var dismiss
    @State private var draft: String
    @State private var clash = false
    @FocusState private var focused: Bool

    init(model: AppModel, profile: Profile) {
        self.model = model
        self.profile = profile
        _draft = State(initialValue: profile.label ?? "")
    }

    var body: some View {
        PDSheet("Rename \(profile.displayName)", icon: "pencil") {
            TextField("Display name", text: $draft, prompt: Text(profile.name))
                .focused($focused)
                .onSubmit(save)
                .onChange(of: draft) { clash = false }
            if clash {
                Text("\"\(draft.trimmingCharacters(in: .whitespaces))\" is already another profile's name or label.").font(.caption).foregroundStyle(Look.bad)
            } else {
                Text("Shown instead of \(profile.name) everywhere. Leave it empty to show \(profile.name). The profile name itself, used by aliases and -P, doesn't change.")
                    .font(.caption).foregroundStyle(Look.theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
            }
        } buttons: {
            Button("Cancel") { dismiss() }.pdButton(tip: "Keep the name (Esc)").keyboardShortcut(.cancelAction)
            Button("Rename", action: save).pdButton(.filled, tip: "Save the name (↩)").keyboardShortcut(.defaultAction)
        }
        .frame(width: 380)
        .windowLook()
        .defaultFocus($focused, true)
        .onAppear { focused = true }
    }

    private func save() { if model.setLabel(profile.name, draft) { dismiss() } else { clash = true } }  // a clash keeps the sheet open
}

struct LoginBadge: View {
    @ObservedObject var model: AppModel
    let profile: Profile

    var body: some View {
        switch model.loggedIn[profile.name] {
        case true?:
            Label(profile.isGateway ? "Key found" : "Logged in", systemImage: "checkmark.circle.fill")
                .labelStyle(.titleAndIcon).font(.caption).foregroundStyle(Look.good)
        case false? where profile.isGateway:
            Label("No key", systemImage: "exclamationmark.triangle.fill").labelStyle(.titleAndIcon).font(.caption).foregroundStyle(Look.warn)
                .help("Remove it and add it again with its key, or run: sessionhopper profiles key \(profile.name)")
        case false?:
            Menu("Log in…") {
                Button("Open in Terminal") { model.openLoginInTerminal(profile) }
                Button("Copy command") { model.copyLoginCommand(profile) }
            }
            .menuStyle(.borderlessButton).fixedSize()
        case nil:
            EmptyView()
        }
    }
}

/// New profile: a Claude account (a folder next to ~/.claude with history shared; login runs in Claude Code's own
/// flow) or an API key: OpenRouter, Anthropic API or another gateway (pay per use, key in the Keychain).
struct AddProfileSheet: View {
    enum Kind: Hashable {
        case claude, openRouter, anthropic, gateway
        var id: String { self == .anthropic ? Gateway.anthropic : self == .gateway ? Gateway.custom : Gateway.openRouter }
    }
    @ObservedObject var model: AppModel
    @Binding var isPresented: Bool
    @State private var kind: Kind
    @State private var name: String
    @State private var share = true
    @State private var created: Profile?
    @State private var key = ""
    @State private var opus = "anthropic/claude-opus-5"
    @State private var sonnet = "anthropic/claude-sonnet-5"
    @State private var haiku = "anthropic/claude-haiku-4.5"
    @State private var resets = "daily"
    @State private var url = ""

    init(model: AppModel, isPresented: Binding<Bool>, kind: Kind = .claude) {
        self.model = model
        _isPresented = isPresented
        _kind = State(initialValue: kind)
        _name = State(initialValue: kind == .claude ? "" : kind.id)
    }

    var body: some View {
        PDSheet("Add a profile", icon: "person.badge.plus") {
            if created == nil {
                Picker("Kind", selection: $kind) {
                    Text("Claude account").tag(Kind.claude)
                    Text("OpenRouter key (pay per use)").tag(Kind.openRouter)
                    Text("Anthropic API key (pay per use)").tag(Kind.anthropic)
                    Text("Other gateway, e.g. LiteLLM for an OpenAI key (pay per use)").tag(Kind.gateway)
                }
                .pickerStyle(.radioGroup).labelsHidden()
                .onChange(of: kind) { old, k in
                    if k != .claude, name.isEmpty || name == old.id { name = k.id }
                    (opus, sonnet, haiku) = k == .openRouter ? ("anthropic/claude-opus-5", "anthropic/claude-sonnet-5", "anthropic/claude-haiku-4.5") : ("", "", "")
                }
            }
            if kind != .claude, created == nil {
                openRouterForm
            } else if let p = created {
                Text("Created \(model.tilde(p.dir)). Now log it in with the Claude account you want here. Login happens in Claude Code's own flow; this app never sees it.")
                    .fixedSize(horizontal: false, vertical: true)
                Text(model.loginCommand(p)).font(.body.monospaced()).fontDesign(nil).textSelection(.enabled)
            } else {
                TextField("Name (e.g. work)", text: $name)
                Text("Folder: ~/.claude-\(name.isEmpty ? "<name>" : name)").font(.caption).foregroundStyle(Look.theme.secondaryInk)
                Toggle("Share my setup (CLAUDE.md, agents, commands, skills; settings are copied)", isOn: $share)
                Text("Conversation history (projects/) is always shared, so sessions can move between profiles.")
                    .font(.caption).foregroundStyle(Look.theme.secondaryInk)
                if let err = model.lastError { Text(err).font(.caption).foregroundStyle(Look.bad) }
            }
        } buttons: {
            if let p = created {
                Button("Open in Terminal") { model.openLoginInTerminal(p) }.pdButton(tip: "Run the login in Terminal")
                Button("Copy command") { model.copyLoginCommand(p) }.pdButton(tip: "Copy the login command")
                Button("Done") { isPresented = false; model.checkLogins() }.pdButton(.filled, tip: "Close and check the login (↩)").keyboardShortcut(.defaultAction)
            } else {
                Button("Cancel") { isPresented = false }.pdButton(tip: "Add nothing (Esc)").keyboardShortcut(.cancelAction)
                if kind == .claude {
                    Button("Create") { created = model.addProfile(name: name, shareSetup: share) }
                        .pdButton(.filled, tip: "Make the profile's folder (↩)")
                        .keyboardShortcut(.defaultAction)
                        .disabled(!Profiles.isValidName(name))
                } else {
                    Button("Add", action: addGateway)
                        .pdButton(.filled, tip: "Add the profile (↩)")
                        .keyboardShortcut(.defaultAction)
                        .disabled(!Profiles.isValidName(name) || key.trimmingCharacters(in: .whitespaces).isEmpty
                                  || (kind == .gateway && !Gateway.validURL(url.trimmingCharacters(in: .whitespaces))))
                }
            }
        }
        .frame(width: 460)
        .windowLook()
        .onAppear { model.lastError = nil }
    }

    @ViewBuilder private var openRouterForm: some View {
        Form {
            TextField("Name", text: $name)
            if kind == .gateway { TextField("Gateway URL", text: $url, prompt: Text("http://localhost:4000")) }
            SecureField("API key", text: $key, prompt: Text(kind == .openRouter ? "sk-or-v1-…" : kind == .anthropic ? "sk-ant-api03-…" : "gateway key"))
            Picker("Credit resets", selection: $resets) {
                Text("Daily").tag("daily"); Text("Weekly").tag("weekly"); Text("Monthly").tag("monthly")
            }
            if kind != .anthropic {
                Section {
                    TextField("Opus", text: $opus)
                    TextField("Sonnet", text: $sonnet)
                    TextField("Haiku", text: $haiku)
                } header: { Text(kind == .openRouter ? "Model names on OpenRouter" : "Model names on the gateway (empty = Claude's own)") }
            }
        }
        .formStyle(.grouped).frame(height: kind == .gateway ? 340 : 300)
        Text("Used only when no Claude profile has room (priority 10). The key is stored in your Keychain and handed only to Claude Code runs on this profile (and, with API-key spend on, an OpenRouter key also to OpenRouter's key-usage endpoint).")
            .font(.caption).foregroundStyle(Look.theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
        if let err = model.lastError { Text(err).font(.caption).foregroundStyle(Look.bad) }
        if kind != .gateway {
            Link("Get a key", destination: URL(string: kind == .anthropic ? "https://platform.claude.com/settings/keys" : "https://openrouter.ai/keys")!)
                .foregroundStyle(Look.theme.accent)
        }
    }

    private func addGateway() {
        let models = ["opus": opus, "sonnet": sonnet, "haiku": haiku].filter { !$0.value.trimmingCharacters(in: .whitespaces).isEmpty }
        if model.addGateway(name: name, kind: kind.id, baseURL: url, key: key, models: kind == .anthropic ? [:] : models, resets: resets) { isPresented = false }
    }
}

private struct GeneralSettings: View {
    @ObservedObject var model: AppModel
    @AppStorage(Notifier.enabledKey) private var notifications = true
    @AppStorage(MenuBarLabel.showPercentKey) private var showPercent = true
    @AppStorage(MenuBarLabel.modeKey) private var modeRaw = ""
    @AppStorage(MenuBarLabel.chosenKey) private var chosen = ""
    @State private var usageData = UsageData.enabled

    private var mode: Binding<MenuBarLabel.Mode> {
        Binding(get: { MenuBarLabel.Mode(rawValue: modeRaw) ?? (showPercent ? .fullest : .off) }, set: { modeRaw = $0.rawValue })
    }
    private func picked(_ name: String) -> Binding<Bool> {
        Binding(get: { chosen.split(separator: ",").contains { $0 == name } },
                set: { on in
                    var names = chosen.split(separator: ",").map(String.init).filter { $0 != name }
                    if on { names.append(name) }
                    chosen = names.joined(separator: ",")
                })
    }

    var body: some View {
        Form {
            Section {
                LaunchAtLoginToggle()
                Toggle("Notify me when a session should move", isOn: $notifications)
            }
            Section {
                Toggle("Idle guard", isOn: Binding(get: { model.config.idleGuard }, set: { v in model.update { $0.idleGuard = v } }))
                Stepper(value: Binding(get: { model.config.guardIdleMinutes }, set: { v in model.update { $0.guardIdleMinutes = v } }),
                        in: HopperConfig.minGuardIdleMinutes...HopperConfig.maxGuardIdleMinutes, step: 1) {
                    Text("Check an idle session after \(Int(model.config.guardIdleMinutes)) min")
                }
                .disabled(!model.config.idleGuard)
            } header: { Text("Idle Guard") } footer: {
                Text("Wakes a session that sits idle with unfinished work. The agent ends it with `sessionhopper guard done`. Turning it off and the idle time apply at once, turning it on from a session's next start or move; each check is one turn.").formFooter()
            }
            Section {
                Picker("Usage next to the icon", selection: mode) {
                    ForEach(MenuBarLabel.Mode.allCases, id: \.self) { Text($0.title).tag($0) }
                }
                .pickerStyle(.radioGroup)
                if mode.wrappedValue == .chosen {
                    ForEach(model.config.profiles) { p in
                        Toggle(p.displayName, isOn: picked(p.name)).toggleStyle(.switch).controlSize(.mini)
                    }
                }
            } header: { Text("Menu Bar") } footer: {
                Text("\"In use\" means a session runs on it now. Each profile shows the shortest start of its name that tells it apart; give a profile a short label in Profiles to choose it.").formFooter()
            }
            Section("Keyboard Shortcut") { HotkeyRecorder() }
            SpendSection(model: model)
            Section("Guide") {
                LabeledContent("A short tour of the app") {
                    Button("AgentsSessionHopper Guide") { GuideWindow.showTour() }
                        .help("A short tour of profiles, starting sessions, moves and full plans")
                }
            }
            if !UsageData.endpoint().isEmpty {  // builds without a relay send nothing, so no switch either
                Section {
                    Toggle("Share anonymous usage data", isOn: $usageData)
                        .onChange(of: usageData) { _, on in UsageData.enabled = on }
                } header: {
                    Text("Usage Data")
                } footer: {
                    Text("Once a day: app version, macOS version, how the app was installed, its update settings, which features are on and counts such as moves and pop-ups shown, launches and Settings opened, with a random ID that isn't tied to you or your Mac. Never profile names, folders, keys, prompts or ntfy topics. Turning this off deletes the ID.").formFooter()
                }
            }
            Section {
                LabeledContent("Profiles, logins and shell") { Button("Run Setup Again…") { OnboardingWindow.show(model: model) } }
            } header: { Text("Setup") } footer: {
                Text("AgentsSessionHopper makes no network requests of its own (besides ntfy alerts and API-key spend you turn on, the update check you allow, and anonymous usage data you can switch off above, and the bug reports you send) and never reads your Claude login. Usage comes from what Claude Code shows its own status line; a profile not seen for 6 hours (or every profile, on Refresh) is checked with one tiny `claude -p` on Haiku, a small request on that account; opt-in warm-up sends the same.").formFooter()
            }
            if let err = model.lastError { Text(err).foregroundStyle(.red) }
        }
        .formStyle(.grouped)
        .onAppear { usageData = UsageData.enabled }
    }
}

/// Opt-in spend for API-key profiles: OpenRouter with each profile's own key, Anthropic API with an org Admin key.
private struct SpendSection: View {
    @ObservedObject var model: AppModel
    @AppStorage(AppModel.showSpendKey) private var show = false
    @State private var hasAdmin = false
    @State private var adminKey = ""

    var body: some View {
        Section {
            Toggle("Show what API-key profiles spent", isOn: $show)
                .onChange(of: show) { model.refreshSpend(force: true) }
            if show {
                if hasAdmin {
                    LabeledContent("Anthropic Admin key") {
                        Button("Remove") { model.setAdminKey(nil); hasAdmin = Spend.adminKey() != nil }
                    }
                } else {
                    LabeledContent("Anthropic Admin key") {
                        HStack {
                            SecureField("sk-ant-admin…", text: $adminKey).labelsHidden().frame(width: 200)
                            Button("Save") { model.setAdminKey(adminKey); adminKey = ""; hasAdmin = Spend.adminKey() != nil }
                                .disabled(adminKey.isEmpty)
                        }
                    }
                }
                if let at = model.spendCheckedAt {
                    Text("Checked \(at.formatted(date: .omitted, time: .shortened))" + (model.spendErrors.isEmpty ? "" : ": " + model.spendErrors.joined(separator: "; ")))
                        .font(.caption).foregroundStyle(model.spendErrors.isEmpty ? Color.secondary : Color.orange)
                }
            }
        } header: { Text("API-Key Spend") } footer: {
            Text("Every 15 minutes, on the profile's row in the menu-bar window. OpenRouter: today and this month (UTC), read with the profile's own key. Anthropic API: the last 30 days, actual cost up to yesterday 00:00 UTC plus an estimate for yesterday and today from token counts; this needs an Admin key of the key's organization (Claude Console → Settings → Admin keys), kept in the Keychain and sent only to api.anthropic.com.").formFooter()
        }
        .onAppear { hasAdmin = Spend.adminKey() != nil }
    }
}

/// Which alerts go where: a Mac pop-up and/or ntfy, per profile and kind (`AlertSettings`).
private struct AlertsSettings: View {
    @ObservedObject var model: AppModel
    @State private var server = ""
    @State private var topic = ""
    @State private var token = ""
    @State private var note: String?
    @State private var hasToken = false

    var body: some View {
        let s = model.config.alerts
        Form {
            Section {
                TextField("Server", text: $server, prompt: Text("https://ntfy.sh"))
                    .onChange(of: server) { _, _ in apply() }
                TextField("Topic", text: $topic, prompt: Text("none: ntfy off"))
                    .onChange(of: topic) { _, _ in apply() }
                SecureField("Access token", text: $token, prompt: Text(hasToken ? "stored in the Keychain" : "optional"))
                    .onSubmit(storeToken)
                LabeledContent("Test") {
                    HStack {
                        if let note { Text(note).foregroundStyle(.secondary) }
                        Button("Send Test Alert") { test() }
                    }
                }
            } header: { Text("ntfy") } footer: {
                Text("Alerts can also go to your phone through ntfy (ntfy.sh or your own server): the only requests the app sends besides the update check, and only while a topic is set. Clear the topic to turn ntfy off. Press Return to store the token in the Keychain.").formFooter()
            }
            PopupStyleSection(config: model.config, update: model.update)
            ForEach([AlertSettings.everyProfile] + model.config.profiles.map(\.name), id: \.self) { name in
                Section {
                    ForEach(AlertKind.kinds(gateway: model.config.profile(named: name)?.isGateway), id: \.self) { kind in row(name, kind, ntfyOn: s.ntfyOn) }
                } header: {
                    Text(name == AlertSettings.everyProfile ? "All Profiles" : model.config.display(name))
                } footer: {
                    if name == AlertSettings.everyProfile {
                        Text("Changing a box here sets it for every profile; a profile's own box overrides it. ntfy boxes are off until a topic is set above. Many sessions moving off one profile at once give one alert, then it stays quiet until that profile frees up. \"Only with a session here\": usage alerts only while a session on this Mac runs on that profile.").formFooter()
                    }
                }
            }
        }
        .formStyle(.grouped)
        .onAppear {
            server = s.ntfyServer ?? ""
            topic = s.ntfyTopic ?? ""
            // Screenshot renders run with a temp state dir: never ask the real Keychain there.
            hasToken = ProcessInfo.processInfo.environment["RENDER_SCREENSHOTS"] == nil && ProcessInfo.processInfo.environment["RENDER_STYLES"] == nil
                && (try? Gateway.key(Alerts.tokenEntry, env: model.env)) != nil
        }
    }

    private func row(_ name: String, _ kind: AlertKind, ntfyOn: Bool) -> some View {
        let e = model.config.alerts.effective(name, kind)
        func bind(_ get: Bool, _ set: @escaping (Bool) -> Void) -> Binding<Bool> { Binding(get: { get }, set: set) }
        return LabeledContent(kind.label) {
            // Mac and ntfy last, so their boxes line up down the pane.
            HStack(spacing: 14) {
                if kind == .usageWarning || kind == .usageCritical {
                    Toggle("Only with a session here", isOn: bind(e.activeOnly) { v in model.update { $0.alerts.set(name, kind, activeOnly: v) } })
                }
                Toggle("Mac", isOn: bind(e.mac) { v in model.update { $0.alerts.set(name, kind, mac: v) } })
                Toggle("ntfy", isOn: bind(e.ntfy) { v in model.update { $0.alerts.set(name, kind, ntfy: v) } })
                    .disabled(!ntfyOn)
            }
            .toggleStyle(.checkbox)
        }
    }

    /// Applies as you type (SET-4): an empty topic turns ntfy off; a half-typed URL or topic is not saved yet.
    private func apply() {
        let t = topic.trimmingCharacters(in: .whitespaces)
        if t.isEmpty { if model.config.alerts.ntfyOn { model.update { $0.alerts.ntfyTopic = nil } }; return }
        // An empty server means the one the field shows: ntfy.sh.
        let typed = server.trimmingCharacters(in: .whitespaces)
        let url = typed.isEmpty ? "https://ntfy.sh" : typed
        guard Gateway.validURL(url), Alerts.validTopic(t) else { return }
        let root = url.hasSuffix("/") ? String(url.dropLast()) : url
        guard model.config.alerts.ntfyServer != root || model.config.alerts.ntfyTopic != t else { return }
        model.update { $0.alerts.ntfyServer = root; $0.alerts.ntfyTopic = t }
    }

    private func storeToken() {
        guard !token.isEmpty else { return }
        do { _ = try Gateway.storeKey(token, for: Alerts.tokenEntry, env: model.env); token = ""; hasToken = true; note = "Token stored" }
        catch { note = "\(error)" }
    }

    private func test() {
        let env = model.env
        let r = Alerts.test(env: env)
        guard r.ntfy else { note = "Pop-up shown; ntfy is not set up"; return }
        note = "Sending…"
        Task.detached {
            let status = Alerts.sendNtfy(r, env: env)
            await MainActor.run { note = status.map { (200..<300).contains($0) ? "ntfy: sent" : "ntfy: refused (HTTP \($0))" } ?? "ntfy: no answer" }
        }
    }
}

/// Settings › Alerts › Pop-up Style: one style per kind of alert, each with a Preview, and Restore Defaults.
struct PopupStyleSection: View {
    let config: HopperConfig
    /// nil: a picture (the Guide), not a working control.
    var update: (((inout HopperConfig) -> Void) -> Void)?
    @AppStorage(AlertPanel.groupAlwaysKey) private var groupAlways = false

    var body: some View {
        Section {
            LabeledContent("Alerts in a group") {
                HStack(spacing: 8) {
                    Picker("Alerts in a group", selection: $groupAlways) {
                        Text("Click to expand").tag(false)
                        Text("Always expanded").tag(true)
                    }
                    .labelsHidden()
                    .fixedSize()
                    Button("Preview") { AlertPanel.showGroupPreview() }
                        .help("Show three sample alerts as one group")
                }
            }
            .onChange(of: groupAlways) { _, _ in AlertPanel.groupSettingChanged() }
            ForEach(Self.order, id: \.self) { kind in
                LabeledContent(Self.label(kind)) {
                    HStack(spacing: 8) {
                        Picker(Self.label(kind), selection: binding(kind)) {
                            ForEach(AlertStyle.allCases, id: \.self) { Text(Self.name($0)).tag($0) }
                        }
                        .labelsHidden()
                        .fixedSize()
                        Button("Preview") { AlertPanel.showPreview(kind: kind, style: config.alertStyle(for: kind.rawValue)) }
                            .help("Show a sample of this alert in its style")
                    }
                }
            }
            HStack {
                Spacer()
                Button("Restore Defaults") { update? { $0.alertStyles = [:] } }
                    .disabled(AlertKind.allCases.allSatisfy { config.alertStyle(for: $0.rawValue) == $0.defaultStyle })
            }
        } header: { Text("Pop-up Style") } footer: {
            Text("Handoff shows the session and the accounts it moves between, with their usage; with no room, every reset time. Hairline is a flat card, Capsule a one-line pill and Island a small tab under the menu bar. Capsule and Island stay small until you point at or click them; critical alerts always open fully. The question whether to move a session uses the style of its case. Two or more alerts at once arrive as one group: click a row to open it (or keep every row open), and at-limit and no-room rows start open. Moved, warm-up and test alerts close by themselves after 12 seconds.").formFooter()
        }
        // Re-show an open preview with the new choice, silently.
        .onChange(of: config.alertStyles) { _, _ in
            if AlertPanel.isPreviewShowing {
                let kind = AlertPanel.lastPreviewKind
                AlertPanel.showPreview(kind: kind, style: config.alertStyle(for: kind.rawValue), sound: false)
            }
        }
    }

    private func binding(_ kind: AlertKind) -> Binding<AlertStyle> {
        Binding(get: { config.alertStyle(for: kind.rawValue) }, set: { style in update? { $0.alertStyles[kind.rawValue] = style.rawValue } })
    }

    /// News first, then by how much it needs you.
    static let order: [AlertKind] = [.switched, .warmup, .paid, .guardStuck, .memory, .usageWarning, .usageCritical, .noRoom]

    static func label(_ kind: AlertKind) -> String {
        switch kind {
        case .switched: "Moved to another profile"
        case .noRoom: "No profile has room"
        case .usageWarning: "Usage warning, or asks to move"
        case .usageCritical: "Limit hit or login expired"
        case .paid: "Paid usage started"
        case .warmup: "Warm-up"
        case .guardStuck: "Session may be stuck (idle guard)"
        case .memory: "High memory use"
        }
    }

    static func name(_ style: AlertStyle) -> String { style.shape.name }
}

private struct CommandLineSettings: View {
    @ObservedObject var model: AppModel

    var body: some View {
        let cli = model.env.selfPath
        Form {
            Section {
                LabeledContent("CLI") { Text(model.tilde(cli)).textSelection(.enabled).lineLimit(1).truncationMode(.middle) }
                CopyRow(text: "ln -s \(FileIOQuote(cli)) /usr/local/bin/sessionhopper")
            } header: { Text("Command Line") } footer: {
                Text("Installed with Homebrew, `sessionhopper` is already on your PATH. Otherwise link it yourself with the command above.").formFooter()
            }
            Section {
                CopyRow(text: "alias claude='sessionhopper shim'")
            } header: { Text("Use It by Default (Optional)") } footer: {
                Text("Start sessions with `sessionhopper` instead of `claude`. To make every interactive `claude` a supervised session, add this line to your shell profile. The app edits your shell file only when you click Add the line in setup.").formFooter()
            }
            Section {
                CopyRow(text: "ln -s \(FileIOQuote(cli)) ~/.local/bin/sessionhopper-shim")
            } header: { Text("cmux or an IDE") } footer: {
                Text("For cmux or an IDE that asks for a Claude binary path, link the CLI under a name ending in -shim and use that path. Subcommands, -p and --version still go straight to claude.").formFooter()
            }
        }
        .formStyle(.grouped)
    }
}

func FileIOQuote(_ s: String) -> String { "'" + s.replacingOccurrences(of: "'", with: "'\\''") + "'" }

struct CopyRow: View {
    let text: String
    var body: some View {
        HStack {
            Text(text).font(.system(.callout, design: .monospaced)).fontDesign(nil).textSelection(.enabled).lineLimit(2)
            Spacer()
            Button("Copy") {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(text, forType: .string)
            }
        }
    }
}


private struct LogSettings: View {
    @ObservedObject var model: AppModel

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Table(model.snapshot.events.reversed()) {
                TableColumn("Time") { Text(eventTime($0.ts)).monospacedDigit() }.width(90)
                TableColumn("Event") { Text($0.type) }.width(55)
                TableColumn("From → to") { e in Text([e.from, e.to].compactMap { $0 }.joined(separator: " → ")) }.width(120)
                TableColumn("Why") { e in Text([e.trigger, e.source].compactMap { $0 }.joined(separator: ", ")) }.width(110)
                TableColumn("Folder") { e in Text(e.cwd.map(model.tilde) ?? "").lineLimit(1).truncationMode(.head) }
            }
            .frame(minHeight: 260)
            .overlay {
                if model.snapshot.events.isEmpty {
                    ContentUnavailableView("No Hand-offs Yet", systemImage: "list.bullet.rectangle",
                                           description: Text("Suggestions, moves and parked sessions show up here."))
                }
            }
            HStack {
                Text("\(model.snapshot.events.count) entries · \(model.env.paths.events.lastPathComponent)")
                    .font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                Spacer()
                Button("Reveal in Finder") { model.revealLog() }
            }
        }
        .padding()
    }
}

private struct AboutSettings: View {
    @ObservedObject var model: AppModel

    var body: some View {
        VStack(spacing: 10) {
            Image(nsImage: AboutView.icon).resizable().frame(width: 64, height: 64).accessibilityHidden(true)
            Text("AgentsSessionHopper").font(PDType.sentence)
            Text("Version \(HopperInfo.version)").font(.caption).foregroundStyle(.secondary)
            Button("Check for Updates…") { Updates.check() }  // own row: the button row below is full at 600 pt
            HStack {
                Button("About…") { AboutWindow.show() }
                Button("Welcome Guide…") { WelcomeWindow.show(model: model) }
                Link("Support on Ko-fi ☕", destination: HopperInfo.koFi).buttonStyle(.borderedProminent)
            }
            .controlSize(.large)
            .padding(.top, 4)
            Text(HopperInfo.disclaimer).font(.caption).foregroundStyle(.secondary)
                .multilineTextAlignment(.center).padding(.top, 8)
        }
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}
