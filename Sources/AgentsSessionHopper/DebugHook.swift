#if DEBUG
import AppKit
import OSLog
import SessionHopperCore

/// Debug builds only (never in a release: `swift build -c release` drops this file's code). Reproduces menu-bar
/// window bugs on demand, without a real event. Post the distributed notification `name` with a verb as its object:
///   card-on / card-off  a sample suggestion card inside the menu-bar window (memory only, nothing saved)
///   alert               card-on plus a floating pop-up; any of its buttons removes the card again
///   alert-off           closes that pop-up as a click on its button does (pop-up gone, then the card)
///   toggle              opens or closes the menu-bar window (the hotkey's path, no synthetic input)
///   frames              logs the window, content and status-item frames (log category "popover")
/// Example: Scripts/debug-hook.swift alert
@MainActor
enum DebugHook {
    private static let log = Logger(subsystem: "com.padina.agents-session-hopper", category: "popover")
    static let name = Notification.Name("com.padina.agents-session-hopper.debug")
    /// `defaults write com.padina.agents-session-hopper debugNoFit -bool YES`: no window fit, the bug shows again
    /// (Scripts/live/popover-card.py's fail-without-fix run). Read on every fit, no relaunch needed.
    static var noFit: Bool { UserDefaults.standard.bool(forKey: "debugNoFit") }

    static func install(model: AppModel) {
        DistributedNotificationCenter.default().addObserver(forName: name, object: nil, queue: .main) { [weak model] note in
            let verb = note.object as? String ?? ""
            MainActor.assumeIsolated { if let model { run(verb, model: model) } }
        }
    }

    private static let key = AlertPanel.previewKey + "|debug"

    static func run(_ verb: String, model: AppModel) {
        SupportPanel.logFrames("debug \(verb)")
        switch verb {
        case "card-on": model.debugGroups = [Popups.sampleGroup(from: "Debug")]
        case "card-off": model.debugGroups = []
        case "alert":
            let g = Popups.sampleGroup(from: "Debug")
            model.debugGroups = [g]
            var item = Popups.item(g, config: model.config, tilde: model.tilde, usage: model.snapshot.usage)
            item.key = key  // a preview key: never counted in usage data; not "ask|…", which Notifier closes
            AlertPanel.show(item, style: model.config.alertStyle(for: item.kind)) { [weak model] _ in model?.debugGroups = [] }
        case "alert-off": AlertPanel.dismiss(key: key); model.debugGroups = []
        case "toggle": StatusMenu.togglePopover()
        default: break  // "frames": logged above
        }
        if verb == "frames", let w = SupportPrompt.shared.popover {
            var tree: [String] = []
            var v: NSView? = SupportPanel.popoverContent
            while let x = v { tree.append("\(type(of: x)) \(NSStringFromRect(x.frame)) fit \(NSStringFromSize(x.fittingSize)) intr \(NSStringFromSize(x.intrinsicContentSize))"); v = x.superview }
            let sizes = "min \(NSStringFromSize(w.minSize)) max \(NSStringFromSize(w.maxSize)) cmin \(NSStringFromSize(w.contentMinSize)) cmax \(NSStringFromSize(w.contentMaxSize)) \(type(of: w))"
            log.notice("debug tree: \(sizes, privacy: .public) | \(tree.joined(separator: " < "), privacy: .public)")
        }
    }
}
#endif
