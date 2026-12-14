import Foundation

/// Runs `body` inside its own Objective-C autorelease pool where there is one (Apple platforms); plain on Linux.
///
/// A command-line tool's threads have no run loop, so nothing ever drains their autorelease pool: what Foundation
/// autoreleases lives until the thread ends. A loop that runs for the life of the process (the supervisor's poll,
/// a parked wait, the guard's waiter) must give each pass its own pool, or everything it looks at piles up: the error
/// of each probe for a state file that is not there, every transcript tail it reads. That was issue #79: a supervisor
/// grew by 0.1 to 7 GB an hour.
func pooled<T>(_ body: () throws -> T) rethrows -> T {
    #if canImport(ObjectiveC)
    return try autoreleasepool(invoking: body)
    #else
    return try body()
    #endif
}

/// How much memory a process holds, to notice a leak: a supervisor stays at a few MB for days.
public enum Footprint {
    /// Past this a supervisor says so once ("High memory use" alert) and `doctor` warns. Far above anything a healthy one
    /// reaches. `SESSIONHOPPER_MEMORY_LIMIT_MB` is a test knob.
    public static let limitMB: Double = 500

    /// Bytes the process holds as Activity Monitor counts them (physical footprint: resident, compressed and swapped).
    /// Not the resident size: leaked pages are never touched again, so they are compressed or swapped out, and a
    /// process holding 10 GB showed 35 MB resident. nil: no such process, or not ours to read.
    public static func bytes(pid: Int32 = getpid()) -> UInt64? {
        #if canImport(Darwin)
        var info = rusage_info_v2()
        let rc = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: rusage_info_t?.self, capacity: 1) { proc_pid_rusage(pid, RUSAGE_INFO_V2, $0) }
        }
        return rc == 0 ? info.ri_phys_footprint : nil
        #else
        // Linux has no footprint figure: resident plus swapped, from /proc/<pid>/status (in kB).
        guard let status = try? String(contentsOfFile: "/proc/\(pid)/status", encoding: .utf8) else { return nil }
        var kb: UInt64 = 0
        var found = false
        for line in status.split(separator: "\n") where line.hasPrefix("VmRSS:") || line.hasPrefix("VmSwap:") {
            guard let n = line.split(whereSeparator: { $0 == " " || $0 == "\t" }).dropFirst().first.flatMap({ UInt64($0) }) else { continue }
            kb += n
            found = true
        }
        return found ? kb * 1024 : nil
        #endif
    }

    /// "38 MB", "7.8 GB".
    public static func text(_ bytes: UInt64) -> String {
        let mb = Double(bytes) / 1_048_576
        return mb < 1000 ? "\(Int(mb.rounded())) MB" : String(format: "%.1f GB", mb / 1024)
    }
}
