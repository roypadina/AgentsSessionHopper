import PadinaDesignSystem
import SessionHopperCore
import SwiftUI

/// The setup: profiles, then history, shell line, plugin, checks. On demand from the welcome, the panel and Settings → General.
@MainActor enum OnboardingWindow {
    private static var window: NSWindow?
    static var isShowing: Bool { window?.isVisible == true }

    static func show(model: AppModel) {
        if window == nil {
            let w = NSWindow(contentViewController: NSHostingController(rootView: OnboardingView(model: model) { close() }))
            w.title = "Setup"
            w.styleMask = [.titled, .closable]
            w.isReleasedWhenClosed = false
            w.center()
            window = w
        }
        if let window { AccessoryWindows.shared.show(window) }
    }

    static func close() { window?.close() }
}

struct OnboardingView: View {
    @ObservedObject var model: AppModel
    var done: () -> Void = {}
    @State private var adding = false

    var body: some View {
        PDSetupSheet("Profiles for Claude Code", scrolls: true) {
            Text("Keep your own Claude accounts side by side, one Claude Code profile each. When one runs low, you are asked whether to continue the conversation on another. Nothing moves until you confirm, except in the VS Code side panel, which moves by itself at a limit.")
                .fixedSize(horizontal: false, vertical: true)

            VStack(alignment: .leading, spacing: 6) {
                Label("Starts the official, unmodified `claude`, one config folder per account.", systemImage: "checkmark")
                Label("Never reads your Claude login or Claude Code's Keychain items (unless you turn on shared MCP logins); it keeps only secrets you give it.", systemImage: "checkmark")
                Label("Makes no network requests of its own (besides ntfy alerts and API-key spend, if you turn them on, the bug reports you send, and anonymous usage data you can switch off in Settings). Usage comes from Claude Code's status line, or a tiny `claude -p` refresh (one small request on that account; opt-in warm-up sends the same).", systemImage: "checkmark")
                Label("Use it only with accounts that are yours, never shared with anyone.", systemImage: "person.fill.checkmark")
            }
            .font(.callout).fontDesign(nil)  // `claude` stays monospaced
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(PDSpace.inner)
            .pdCard()

            VStack(alignment: .leading, spacing: 0) {
                PDSetupStep(1, "Your profiles") {
                    VStack(alignment: .leading, spacing: 8) {
                        Text("One Claude Code folder per account. Log each one in with Claude Code's own login.")
                            .font(.caption).foregroundStyle(Look.theme.secondaryInk)
                        if model.config.profiles.isEmpty && model.discovered.isEmpty {
                            Text("No Claude Code profile found yet. Add one, or run `claude` once first.").foregroundStyle(Look.theme.secondaryInk)
                        }
                        ForEach(model.config.profiles) { p in
                            HStack {
                                Image(systemName: "checkmark.circle.fill").foregroundStyle(Look.good).accessibilityHidden(true)
                                Text(p.displayName)
                                Text(model.tilde(p.dir)).foregroundStyle(Look.theme.secondaryInk)
                                Spacer()
                                LoginBadge(model: model, profile: p)
                            }
                        }
                        let found = model.discovered
                        if !found.isEmpty {
                            HStack {
                                Text("Found: " + found.map { "\($0.name) (\(model.tilde($0.dir)))" }.joined(separator: ", "))
                                Spacer()
                                Button("Use these") { model.importDiscovered(); model.checkLogins() }.pdButton(tip: "Add these profiles to the list")
                            }
                        }
                        Button("Add Profile…") { adding = true }.pdButton(tip: "Add an account or an API key")
                    }
                }
                SetupSteps(model: model)
            }

            Text("Tip: want a hard stop at your plan limit? Turn off extra usage in your Claude account settings. Claude Code then stops at the limit, and you are asked whether to continue on another profile.")
                .font(.caption).foregroundStyle(Look.theme.secondaryInk).fixedSize(horizontal: false, vertical: true)

            Text(HopperInfo.disclaimer).font(.caption2).foregroundStyle(Look.theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
        } buttons: {
            Button("Done", action: done).pdButton(.filled, tip: "Close this window (↩)").keyboardShortcut(.defaultAction)
        }
        .frame(width: 560, height: 680)
        .windowLook()
        .sheet(isPresented: $adding) { AddProfileSheet(model: model, isPresented: $adding) }
    }
}

/// Steps 2–6 of the setup. Each shows what it changes and runs only on a click.
struct SetupSteps: View {
    @ObservedObject var model: AppModel

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            step(2, "Share history between profiles",
                 "A conversation can only continue on another profile if they share Claude Code's history folder. Also shared: todo lists, /rewind checkpoints, CLAUDE.md, agents, commands, skills, and Claude Code's list of running sessions (messaging across accounts). Existing folders are moved to a backup and merged, never deleted. Quit sessions on a profile first.") {
                ForEach(model.config.profiles.dropFirst()) { p in
                    HStack {
                        Text(p.displayName)
                        Spacer()
                        Button("Preview") { model.share(p, dryRun: true) }.pdButton(tip: "Show what would change, change nothing")
                        Button("Share with \(model.config.profiles.first?.displayName ?? "")") { model.share(p, dryRun: false) }.pdButton(tip: "Share the history folder now")
                    }
                }
            }
            step(3, "Make `claude` use AgentsSessionHopper", done: model.shellInstalled,
                 "Adds one marked line to \(model.shellFile) (\(model.shellKind.rawValue)), after a backup. Works in any terminal app. Only sessions started this way can move; restart open ones once. Without it, start sessions with `sessionhopper`.") {
                CopyRow(text: model.aliasLine)
                HStack {
                    Label(model.shellInstalled ? "Set up" : "Not set up", systemImage: model.shellInstalled ? "checkmark.circle.fill" : "circle")
                        .foregroundStyle(model.shellInstalled ? Look.good : Look.theme.secondaryInk)
                    Spacer()
                    if model.shellInstalled { Button("Remove the line") { model.setShell(false) }.pdButton(tip: "Take the line out of \(model.shellFile)") } else { Button("Add the line") { model.setShell(true) }.pdButton(tip: "Write the line to \(model.shellFile)") }
                }
            }
            step(4, "cmux and JetBrains (optional)", done: model.shimLinked,
                 "Tools that ask for a Claude binary path get a link that behaves like `claude` but is supervised. Panes a terminal restores re-run their original command: restart them once. For the VS Code side panel, set the extension's Claude Process Wrapper to the sessionhopper command.") {
                HStack {
                    Text(model.tilde(Setup.shimLink(home: model.env.home).path)).font(.callout.monospaced()).fontDesign(nil).textSelection(.enabled)
                    Spacer()
                    Button(model.shimLinked ? "Linked" : "Create the link") { model.linkShim() }.pdButton(tip: "Make the link in ~/.local/bin").disabled(model.shimLinked)
                }
            }
            step(5, "Teach Claude about it",
                 "Installs the agents-session-hopper skill from github.com/\(Setup.marketplace) into every profile, with Claude Code's own `claude plugin install`. Claude then knows which account it is on, how to switch or hold, and how to pick work back up after a move.") {
                HStack {
                    PDFlow(spacing: 10) { ForEach(model.config.profiles) { p in
                        Label(p.displayName, systemImage: model.pluginState[p.name] == true ? "checkmark.circle.fill" : "circle")
                            .foregroundStyle(model.pluginState[p.name] == true ? Look.good : Look.theme.secondaryInk)
                    } }
                    Spacer()
                    Button("Check") { model.checkPlugins() }.pdButton(tip: "See which profiles have it")
                    Button("Install in every profile") { model.checkPlugins(install: true) }.pdButton(tip: "Run the install for every profile").fixedSize()
                }
            }
            step(6, "Check everything", last: true, "Runs the same checks as `sessionhopper doctor`.") {
                HStack {
                    Button("Run the checks") { model.runDoctor() }.pdButton(tip: "Look for setup problems")
                    if model.busy { ProgressView().controlSize(.small) }
                }
                ForEach(Array(model.doctor.enumerated()), id: \.offset) { _, c in
                    Text("\(c.level == .ok ? "✓" : c.level == .info ? "·" : c.level == .warn ? "!" : "✗") \(c.message)")
                        .font(.caption).foregroundStyle(c.level == .warn || c.level == .fail ? Look.warn : Look.theme.secondaryInk)
                        .fixedSize(horizontal: false, vertical: true)
                }

                if !model.setupLog.isEmpty {
                    Text(model.setupLog.joined(separator: "\n")).font(.caption.monospaced()).fontDesign(nil).textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(PDSpace.inner)
                        .pdCard()
                }
            }
        }
    }

    private func step(_ number: Int, _ title: String, done: Bool = false, last: Bool = false, _ detail: String,
                      @ViewBuilder content: () -> some View) -> some View {
        PDSetupStep(number, title, done: done, last: last) {
            VStack(alignment: .leading, spacing: 8) {
                Text(detail).font(.caption).fontDesign(nil).foregroundStyle(Look.theme.secondaryInk).fixedSize(horizontal: false, vertical: true)
                content()
            }
        }
    }
}
