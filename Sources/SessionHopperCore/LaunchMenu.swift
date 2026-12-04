import Foundation

/// The terminal menu a launch shows when no profile has room: wait for a reset, force-start on one profile (held
/// there, so it may bill extra usage), or quit. Only on a terminal; scripts and agents keep the old behaviour.
public enum LaunchMenu {
    public enum Choice: Equatable { case wait, quit, force(String) }

    /// Menu lines for `profiles` (with their usage labels). `waitLine`: what waiting does; nil = no reset is known.
    /// `usage`: the profile's usage label, or what using it costs ("pay per use").
    public static func lines(_ profiles: [(name: String, usage: String)], waitLine: String?) -> [String] {
        var out = ["", "No profile has room. What now?"]
        if let waitLine { out.append("  w  \(waitLine)  (default, Enter)") }
        for (i, p) in profiles.enumerated() {
            out.append("  \(i + 1)  start on \(p.name) anyway and hold it there (\(p.usage))")
        }
        out.append("  q  quit, nothing starts")
        return out
    }

    /// One typed line → a choice; nil = not understood. A number or a profile name forces that profile.
    public static func parse(_ input: String, profiles: [String], canWait: Bool) -> Choice? {
        let t = input.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if (t.isEmpty || t == "w" || t == "wait") && canWait { return .wait }
        if t == "q" || t == "quit" { return .quit }
        if let n = Int(t), n >= 1, n <= profiles.count { return .force(profiles[n - 1]) }
        return profiles.first { $0.lowercased() == t }.map { .force($0) }
    }

    /// Shown only when both ends are a person at a terminal, and not turned off with `SESSIONHOPPER_NO_MENU=1`.
    public static func interactive(_ env: [String: String]) -> Bool {
        isatty(STDIN_FILENO) == 1 && isatty(STDERR_FILENO) == 1 && (env["SESSIONHOPPER_NO_MENU"] ?? "").isEmpty
    }

    /// A line typed so far, without blocking when `block` is false (stdin is line-buffered, so it is ready after Enter).
    /// nil = nothing typed yet. End of input reads as "q".
    public static func readLine(block: Bool) -> String? {
        if !block {
            var p = pollfd(fd: STDIN_FILENO, events: Int16(POLLIN), revents: 0)
            guard poll(&p, 1, 0) > 0 else { return nil }
        }
        return Swift.readLine() ?? "q"
    }
}
