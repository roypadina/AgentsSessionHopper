import AppKit
import PadinaDesignSystem
import SwiftUI

@MainActor
enum AgentCopy {
    static let id = "copyForAgent"
    static let tip = "Copy a prompt for an agent session that is already running"
    static let label = "Copy for Agent"

    static var write: (String) -> Void = { _ = copy($0) }
    static var putOnPasteboard: (String) -> Bool = { prompt in
        NSPasteboard.general.clearContents()
        return NSPasteboard.general.setString(prompt, forType: .string)
    }

    static func copy(_ prompt: String) -> Bool {
        let saved = putOnPasteboard(prompt)
        AccessibilityNotification.Announcement("Copied").post()
        return saved
    }

    static func title(_ copied: Bool) -> String { copied ? "Copied" : label }
    static func symbol(_ copied: Bool) -> String { copied ? "checkmark" : "doc.on.doc" }
}

struct AgentCopyMenuItem: View {
    let copied: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) { Label(AgentCopy.title(copied), systemImage: AgentCopy.symbol(copied)) }
            .help(AgentCopy.tip)
    }
}
