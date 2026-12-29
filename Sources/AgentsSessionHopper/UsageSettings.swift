import ServiceManagement
import SessionHopperCore
import SwiftUI

/// The settings snapshot of the daily usage report (UsageData.swift): booleans, known choices and buckets only. Never a
/// profile name, label, folder, base URL or key file, the ntfy server or topic, a command, the continue prompt, the
/// session rules or any other text the user typed. A config value outside its known choices reads "other".
enum UsageSettings {
    static func snapshot(_ c: HopperConfig) -> [String: String] {
        let plans = c.profiles.filter { !$0.isGateway }.count
        let w = c.warmup, rules = c.alerts.rules.values.flatMap(\.values)
        var s = [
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
            "idleGuard": String(c.idleGuard),
            "guardIdle": c.guardIdleMinutes == 20 ? "default" : "custom",
            "weeklyHoldFrom": c.weeklyBlockThreshold >= 100 ? "off" : (c.weeklyBlockThreshold == 90 ? "default" : "custom"),
            "weeklyHoldOwn": String(c.profiles.contains { $0.weeklyBlockThreshold != nil }),
            "ownThresholds": String(c.profiles.contains { $0.suggestThreshold != nil || $0.hardThreshold != nil }),
            "extraPrioritySet": String(c.profiles.contains { $0.extraPriority != nil }),
            "warmupMode": WarmupSettings.modes.contains(w.mode ?? "smart") ? (w.mode ?? "smart") : "other",
            "warmupDelivery": WarmupSettings.deliveries.contains(w.delivery ?? "local") ? (w.delivery ?? "local") : "other",
            "warmupFollow": String(w.followResets ?? true),
            "warmupPreview": String(w.dryRun ?? false),
            "warmupKeepAwake": String(w.keepAwake ?? true),
            "warmupMax": (w.maxPerDay ?? 4) == 4 ? "default" : "custom",
            "warmupLead": (w.leadMinutes ?? 120) == 120 ? "default" : "custom",
            "warmupOwn": String(c.profiles.contains { $0.warmup != nil }),
            "warmupCloud": String(c.profiles.contains { $0.warmup?.cloudJobId != nil }),
            "alertRules": String(!c.alerts.rules.isEmpty),
            "alertNtfyKinds": UsageData.bucket(rules.filter { $0.ntfy == true }.count),
            "alertMacOff": UsageData.bucket(rules.filter { $0.mac == false }.count),
            "profileLabels": String(c.profiles.contains { !($0.label ?? "").isEmpty }),
            "shareMcp": String(c.profiles.contains { $0.mcpShare == true }),
            "sharePlugins": String(c.profiles.contains { $0.sharePlugins == true }),
            "keyOpenRouter": String(c.profiles.contains { $0.kind == "openrouter" }),
            "keyAnthropic": String(c.profiles.contains { $0.kind == "anthropic" }),
            "keyGateway": String(c.profiles.contains { $0.kind == "gateway" }),
        ]
        for k in AlertKind.allCases {  // case names (noRoom), not raw values (no-room), for the keys
            let name = "\(k)"
            s["style" + name.prefix(1).uppercased() + name.dropFirst()] = c.alertStyle(for: k.rawValue).rawValue
        }
        return s
    }
}

extension AppModel {
    /// The config part plus the app's own switches (menu-bar mode, shortcut, login item).
    func usageSettings(for snapshot: HopperSnapshot? = nil) -> [String: String]? {
        guard configReadProblem == nil else { return nil }
        var s = UsageSettings.snapshot((snapshot ?? self.snapshot).config)
        let mode = UserDefaults.standard.string(forKey: MenuBarLabel.modeKey) ?? ""
        // No mode saved: the menu falls back to the old percent switch (on = fullest, off = off), as Settings shows it.
        s["menuBarMode"] = MenuBarLabel.Mode(rawValue: mode)?.rawValue
            ?? ((UserDefaults.standard.object(forKey: MenuBarLabel.showPercentKey) as? Bool ?? true) ? "fullest" : "off")
        s["menuBarChosen"] = UsageData.bucket((UserDefaults.standard.string(forKey: MenuBarLabel.chosenKey) ?? "").split(separator: ",").count)
        s["holdAll"] = String(holdAll)
        s["groupAlwaysExpanded"] = String(UserDefaults.standard.bool(forKey: AlertPanel.groupAlwaysKey))
        s["moveNotify"] = String(UserDefaults.standard.object(forKey: Notifier.enabledKey) as? Bool ?? true)
        s["showSpend"] = String(UserDefaults.standard.bool(forKey: AppModel.showSpendKey))
        s["hotkey"] = String(Hotkey.saved != nil)
        s["launchAtLogin"] = String(SMAppService.mainApp.status == .enabled)
        return s
    }
}
