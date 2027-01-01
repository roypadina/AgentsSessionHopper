import AppKit
import PadinaDesignSystem
import SwiftUI

@MainActor
enum AgentCopy {
    static let id = "copyForAgent"
    static let tip = "Copy a prompt for an agent session that is already running"
    static let label = "Copy for Agent"

    static var write: (String) -> Void = { prompt in
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(prompt, forType: .string)
        AccessibilityNotification.Announcement("Copied").post()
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
