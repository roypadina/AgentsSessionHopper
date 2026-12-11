/// One place for the names the switch QA suite (docs/qa) asserts on. Red tests compile today; a rename is one edit.
enum QA {
    // Events
    static let evQueued = "queued", evCancelled = "cancelled", evBlocked = "blocked", evStalled = "stalled"
    static let evResumed = "resumed", evRelaunchFailed = "relaunch_failed", evMoveGuard = "move_guard"
    // `status --json` keys (per session)
    static let waitingOn = "waitingOn", pendingSince = "pendingSince", stalledSince = "stalledSince", version = "version"
    // Knobs (environment, through `extraEnv`)
    static let jobWait = "SESSIONHOPPER_JOB_WAIT", busyStale = "SESSIONHOPPER_BUSY_STALE", stopSettle = "SESSIONHOPPER_STOP_SETTLE"
    static let startWatchdog = "SESSIONHOPPER_START_WATCHDOG", turnWatchdog = "SESSIONHOPPER_TURN_WATCHDOG"
    static let limitCooldown = "SESSIONHOPPER_LIMIT_COOLDOWN", userTargetGrace = "SESSIONHOPPER_USER_TARGET_GRACE"
    static let authTimeout = "SESSIONHOPPER_AUTH_TIMEOUT", resetSlack = "SESSIONHOPPER_RESET_SLACK", killGrace = "SESSIONHOPPER_KILL_GRACE"
    // Prompt markers (LaunchPlan.swift, today's text)
    static let cutMarker = "in the middle of your work"
    static let redoMarker = "Redo the interrupted step"
    static let limitMarker = "stopped on a usage limit"
    static let loginMarker = "login expired"
    static let jobsHeader = "Background jobs that were still running:"
    static let cronsHeader = "Scheduled tasks before the move"
    static let promptPrefix = "[sessionhopper] "
}
