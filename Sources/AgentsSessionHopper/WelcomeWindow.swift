import PadinaDesignSystem
import ServiceManagement
import SessionHopperCore
import SwiftUI

/// First-launch welcome (MBX-18): why the app exists, how to use it, how to get back in without the icon (MBX-8)
/// and the login item (MBX-17). Shown once; again from Settings > About. The setup window stays on demand.
@MainActor
enum WelcomeWindow {
    static let shownKey = "didShowWelcome"
    private static var window: NSWindow?
    static var isShowing: Bool { window?.isVisible == true }
    /// The guide's "ran before" (every GUI launch since 1.2.0 sets `shownKey`). Read once, before `showIfNeeded` writes
    /// it: both makeModel() and applicationDidFinishLaunching touch it first, whichever SwiftUI runs first.
    static let ranBefore = UserDefaults.standard.bool(forKey: shownKey)

    static func showIfNeeded(model: AppModel) {
        guard ProcessInfo.processInfo.environment["ASH_DEBUG_OPEN"] == nil,
              !UserDefaults.standard.bool(forKey: shownKey) else { return }
        UserDefaults.standard.set(true, forKey: shownKey)
        show(model: model)
    }

    static func show(model: AppModel) {
        if window == nil {
            let w = NSWindow(contentViewController: NSHostingController(rootView: WelcomeView(
                onSetUp: { window?.close(); OnboardingWindow.show(model: model) },
                onDone: { window?.close() })))
            w.title = "Welcome"
            w.styleMask = [.titled, .closable]
            w.isReleasedWhenClosed = false
            w.center()
            window = w
        }
        if let window {
            UsageData.holdUntilClosed(window)
            AccessoryWindows.shared.show(window)
        }
    }
}

struct WelcomeView: View {
    let onSetUp: () -> Void
    let onDone: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(alignment: .top, spacing: 12) {
                Image(nsImage: AboutView.icon).resizable().frame(width: 56, height: 56).accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 4) {
                    Text("Welcome to AgentsSessionHopper").font(PDType.sentence).lineLimit(1).minimumScaleFactor(0.8)
                    Text("When one of your Claude accounts hits its usage limit, your work stops mid-task. AgentsSessionHopper keeps your own accounts side by side as profiles and, when you say so, continues the same conversation on another one.")
                        .foregroundStyle(Look.theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
                }
            }
            row("menubar.rectangle", "AgentsSessionHopper lives in the menu bar.",
                "The icon shows your fullest profile's usage. Click it for profiles, live sessions and any move waiting for you. Right-click for Settings.")
            row("arrow.triangle.swap", "Start Claude Code with sessionhopper.",
                "Run sessionhopper instead of claude, or let Setup add a shell alias. Near a limit you are asked whether to continue on another profile. Nothing moves until you confirm, except in the VS Code side panel, which moves by itself at a limit.")
            row("lock.shield", "Your logins stay yours.",
                SettingsView.networkUse + " Use it only with accounts that are yours.")
            row("questionmark.circle", "Icon missing?",
                "Open AgentsSessionHopper again from Applications to get Settings. A full menu bar can hide the icon.")
            LaunchAtLoginToggle()
            UsageDataWelcomeToggle()
            SupportBox()
            HStack {
                Button("Set Up Profiles…", action: onSetUp).pdButton(tip: "Add your accounts, step by step")
                Spacer()
                Button("Done", action: onDone).pdButton(.filled, tip: "Close this window (↩)").keyboardShortcut(.defaultAction)
            }
        }
        .foregroundStyle(Look.theme.ink)
        .padding(24)
        .frame(width: 480)
        .windowLook()
    }

    private func row(_ symbol: String, _ title: String, _ detail: String) -> some View {
        HStack(alignment: .top, spacing: 12) {
            PDCircle(.news, icon: PDIcon(symbol))
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(PDType.title)
                Text(detail).foregroundStyle(Look.theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}

/// The switch with one short line, for the Welcome window. The same in every app.
struct UsageDataWelcomeToggle: View {
    @AppStorage(UsageData.enabledKey) private var on = true

    var body: some View {
        if !UsageData.endpoint().isEmpty {
            PDGroup {
                PDToggle(
                    "Share anonymous usage data",
                    caption: "Once a day, with a random ID: app and macOS versions, settings, use counts and which of my other apps are installed. Change it later in Settings › General › Usage Data.",
                    isOn: Binding(get: { on }, set: { UsageData.enabled = $0 })
                )
            }
        }
    }
}

/// Settings > General and the welcome window (MBX-17): user action only, status re-read on activation.
struct LaunchAtLoginToggle: View {
    /// A line of a Settings group, not the welcome window's own switch.
    var line = false
    @State private var status = SMAppService.mainApp.status

    var body: some View {
        VStack(alignment: .leading, spacing: line ? 0 : 4) {
            if line {
                PDToggle("Open at Login", isOn: isOn)
                if status == .requiresApproval || status == .notFound { PDBlock { hint } }
            } else {
                Toggle("Open at Login", isOn: isOn)
                hint
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            status = SMAppService.mainApp.status  // the user may change it in System Settings
        }
    }

    private var isOn: Binding<Bool> {
        Binding(get: { status == .enabled },
                set: { on in
                    try? on ? SMAppService.mainApp.register() : SMAppService.mainApp.unregister()
                    status = SMAppService.mainApp.status
                })
    }

    @ViewBuilder private var hint: some View {
        if status == .requiresApproval {
            Button("Allow in Login Items…") { SMAppService.openSystemSettingsLoginItems() }.pdButton(small: true, tip: "Open System Settings")
        } else if status == .notFound {
            Text("Move AgentsSessionHopper to Applications to open it at login.").font(.callout).foregroundStyle(Look.theme.secondaryInk)
        }
    }
}

/// Quiet Ko-fi box (house style H1): the app's own next step stays the primary button, so this one is quiet.
struct SupportBox: View {
    var body: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text("Free and open source").font(PDType.title)
                Text("If AgentsSessionHopper saves you time, a coffee on Ko-fi keeps the next one coming.")
                    .font(.callout).foregroundStyle(Look.theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            Link("Support on Ko-fi ☕", destination: HopperInfo.koFi).pdButton(tip: "Open Ko-fi in the browser")
        }
        .padding(PDSpace.inner)
        .pdCard()
    }
}
