import XCTest
@testable import SessionHopperCore

/// A session resumes in the folder it was launched in. Claude Code writes the shell's current folder into every
/// transcript record, so an agent's `cd` into a sub-folder must never become the folder an account move resumes in.
final class LaunchFolderTests: XCTestCase {
    let sb = Sandbox()
    let id = "bbbbbbbb-0000-0000-0000-000000000001"
    var projects: URL { sb.root.appendingPathComponent("projects") }
    var launch: String { sb.root.appendingPathComponent("work/team").path }
    var sub: String { sb.root.appendingPathComponent("work/team/api").path }

    override func setUpWithError() throws {
        try FileManager.default.createDirectory(atPath: sub, withIntermediateDirectories: true)
    }

    /// Writes the transcript under the folder Claude Code names after `launchedIn`, one record per `cwds` entry.
    func transcript(launchedIn: String, _ cwds: [String]) {
        sb.write(cwds.map { #"{"type":"user","cwd":"\#($0)","message":{"content":"x"}}"# }.joined(separator: "\n") + "\n",
                 "projects/\(Transcripts.dirName(for: launchedIn))/\(id).jsonl")
    }

    /// The 2026-12-12 drift: launched in a folder, the agent `cd`-ed into a sub-folder, and a supervisor was left running
    /// there (an older version resumed into the sub-folder, then kept it through every move). Its next account move
    /// resumes in the launch folder; a supervisor already there stays.
    func testAccountMoveAfterACdIntoASubFolderResumesInTheLaunchFolder() {
        transcript(launchedIn: launch, [launch, sub, sub])
        XCTAssertEqual(Transcripts.resumeFolder(id, projects: projects, from: sub), launch)
        XCTAssertNil(Transcripts.resumeFolder(id, projects: projects, from: launch), "already in the launch folder: stay")
    }

    /// Every record was written after the `cd` (e.g. a `/compact` in the sub-folder first): the launch folder is the
    /// parent whose name the transcript's folder carries, not the first `cwd` seen.
    func testNoRecordInTheLaunchFolderStillFindsIt() {
        transcript(launchedIn: launch, [sub, sub])
        XCTAssertEqual(Transcripts.resumeFolder(id, projects: projects, from: sub), launch)
        XCTAssertEqual(Transcripts.find(id, projects: projects).flatMap(Transcripts.cwd), launch)
    }

    /// A session really launched in the sub-folder keeps it, even after a `cd` up.
    func testASessionLaunchedInTheSubFolderKeepsIt() {
        transcript(launchedIn: sub, [sub, launch])
        XCTAssertEqual(Transcripts.resumeFolder(id, projects: projects, from: launch), sub)
        XCTAssertNil(Transcripts.resumeFolder(id, projects: projects, from: sub))
    }

    /// A `cwd` with a `..` in it and no folder-name match ends the parent walk (URL-based walks never shorten it).
    func testParentWalkEndsOnADotDotPath() {
        transcript(launchedIn: "/nowhere/else", ["/made/up/..", "/made/up/../x"])
        XCTAssertEqual(Transcripts.find(id, projects: projects).flatMap(Transcripts.cwd), "/made/up/..")
    }

    /// The folder name matches no `cwd` or parent (e.g. a long path Claude Code shortens): startup may still guess the
    /// first `cwd`, a later launch never moves on that guess.
    func testALaterLaunchNeverMovesOnAGuess() {
        transcript(launchedIn: "/nowhere/else", [sub])
        XCTAssertEqual(Transcripts.resumeFolder(id, projects: projects, from: launch), sub)
        XCTAssertNil(Transcripts.resumeFolder(id, projects: projects, from: launch, matchOnly: true))
    }

    /// No transcript yet (a new session, or moved before its first prompt): nothing to resume, stay.
    func testNoTranscriptStays() {
        XCTAssertNil(Transcripts.resumeFolder(id, projects: projects, from: sub))
    }
}
