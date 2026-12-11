import ServiceManagement
import SessionHopperCore
import SwiftUI

/// The settings snapshot of the daily usage report (UsageData.swift): booleans, known choices and buckets only. Never a
/// profile name, label, folder, base URL or key file, the ntfy server or topic, a command, the continue prompt, the
/// session rules or any other text the user typed. A config value outside its known choices reads "other".
enum UsageSettings {
    static func snapshot(_ c: HopperConfig) -> [String: String] {
        let plans = c.profiles.filter { !$0.isGateway }.count
        return [
            "planProfiles": UsageData.bucket(plans),
            "keyProfiles": UsageData.bucket(c.profiles.count - plans),
            "autoMove": String(c.autoMove),
            "parkBeforePaid": String(c.parkBeforePaid),
            "moveNowAtHard": String(c.moveNowAtHard),
            "waitForReset": String(c.waitForReset),
            "gatewayUse": HopperConfig.gatewayUses.contains(c.gatewayUse) ? c.gatewayUse : "other",
            "defaultThresholds": String(c.suggestThreshold == 85 && c.hardThreshold == 97),
            "extraUsage": String(c.profiles.contains { $0.extraUsage == true }),
            "customPriorities": String(c.profiles.contains { $0.priority != nil }),
            "pausedProfile": String(c.profiles.contains { $0.isPaused(now: Date().timeIntervalSince1970) }),
            "phoneAlerts": String(c.alerts.ntfyOn),
            "warmup": String(c.warmupOn),
            "popupStyles": c.alertStyles.isEmpty ? "default" : "custom",
            "continuePrompt": String(!(c.continuePrompt ?? "").isEmpty),
            "sessionRules": String(!(c.sessionRules ?? "").isEmpty),
            "onSwitchCommand": String(!(c.onSwitch ?? "").isEmpty),
            "onWakeCommand": String(!(c.onWake ?? "").isEmpty),
            "sharedMcpStore": String(c.mcpStore != nil),
        ]
    }
}

extension AppModel {
    /// The config part plus the app's own switches (menu-bar mode, shortcut, login item).
    func usageSettings() -> [String: String] {
        var s = UsageSettings.snapshot(config)
        let mode = UserDefaults.standard.string(forKey: MenuBarLabel.modeKey) ?? ""
        s["menuBarMode"] = MenuBarLabel.Mode(rawValue: mode)?.rawValue ?? "default"
        s["hotkey"] = String(Hotkey.saved != nil)
        s["launchAtLogin"] = String(SMAppService.mainApp.status == .enabled)
        return s
    }
}
