# The C# engine: rules

The Windows app has its own engine in C# (`windows/src/Core`, `windows/src/Cli`), next to the Swift engine of the Mac app. Both behave the
same: same rules, same stored files, same verbs, exit codes and `--json` output, same words. **The Swift engine is the reference**: where docs
and Swift differ, Swift wins, known bugs included (tests mark them with `knownBug`). Exceptions, where a move could lose work:

| Mac test | On Windows |
|---|---|
| F-03 | A target that is not signed in is refused before the session is ended |
| F-09 | A `claude` that is gone: no move. One that cannot be started after that: the resume command is printed |
| C-02, C-04 | "Is it alive" compares the start time too (`pidStart` in the session record) |
| T-02 | A Stop hook that keeps the turn alive does not count as the end of the turn |

Other places where the two differ on purpose:

- A second start of a conversation is refused by both (`Owner`); here the sentence says where the first one is.
- After `/resume` or `/clear` inside Claude Code the session record names the new conversation here; Swift keeps the first name in it and the new one in
  `current`.
- A session that the user leaves while a move is on its way is not started again: `SessionEnd` is one of our hooks here.
- A usage file that is busy counts as "usage unknown", as a missing one.
- A Claude Code that has to be ended by force takes everything with it that was started from the session, also an editor (after 10 seconds, as on the
  Mac): otherwise its commands would run on beside the resumed session.
- `config.json` that is there and cannot be decoded: neither engine saves over it. Here reading it is an error that names the file; Swift says the same
  sentence and goes on with what it read last, or with nothing. The vectors (`config.json`, `decode`) keep Swift's answer.
- `profiles share` that fails half way puts the folder back here; in Swift the next `share` finishes it, as both do after a crash.
- A key that is twice in a settings file of Claude Code: the last one counts, as in Claude Code. Swift takes the first.
- A key or token left under the name of a removed profile is removed when a Claude profile is added under that name, not when a folder is imported. Here
  every other save looks for one; Swift does it where a profile is added, because its keys are in the user's Keychain, which a test must never touch.
- A conversation in a linked folder is listed.
- `profiles import` compares folders, not their spelling.
- A reset time after the year 9999 (milliseconds) is unknown.

Known and left: when the engine itself is ended by force (Task Manager), nobody puts the console back. The Command Prompt does it by itself. PowerShell
takes the next command, but programs it starts get no typed lines until `cmd /c exit` was run or a new tab is opened.

Known and left, as on the Mac: an older version that saves `config.json` drops the settings only a newer one knows.

## Shape

- One C# file per Swift file, same name, same order inside, same names in C# case (`requestMove` -> `RequestMove`). A Swift `enum` used as a
  namespace is a `static class`. A later Swift diff then shows where the C# change goes.
- Port behaviour, not syntax. Keep the comments that say why. No new features, options or abstractions.
- Texts are copied character for character. Only words about the machine change on Windows, through `Words` ("this Mac" -> "this PC"), never by
  hand in the middle of a file.
- Everything that differs between systems goes through `Platform/Os.cs`. No `OperatingSystem.IsWindows()` elsewhere, except where a *text* or a
  *format for Claude Code* differs (the hook form in `LaunchPlan`).
- The .NET library only. No packages in `src`.
- The engine is synchronous, with threads where Swift has threads. No `async` in Core. Never `ConfigureAwait`.
- `pooled { }` has no C# twin: just run the body.
- Left out of the first version: `McpShare`, `LiveUpdate`. Their verbs answer "not available on Windows yet" with exit code 1; a config that has
  `mcpStore` keeps it.

## Values

- Codable structs are `sealed record`s with `{ get; set; }`. Swift copies structs, C# shares them: load a fresh one or copy with `with { }` before
  changing it, and never change one somebody else holds.
- An optional stays optional: `double?`, never 0 or "". A missing key keeps its default, as Swift's `init(from:)` does. Where Swift says `try?` for
  one key, a wrong type there falls back to the default; elsewhere it makes the whole decode fail.
- Dictionaries from Swift have no order. Where Swift sorts, sort the same way.
- Times are `double` seconds since 1970 (`FileIO.Now()`), as in Swift.

## Text and numbers

- Compare and sort with `Ordinal`. Names of profiles compare exact, but two names that differ only in case are refused when one is added.
- Format and parse numbers and dates with the invariant culture; only times shown to the user (`EEE HH:mm`) use the user's own.
- `Int(x.rounded())` rounds halves away from zero: `(int)Math.Round(x, MidpointRounding.AwayFromZero)`. `Int(x)` cuts.
- Swift `count` counts characters as people see them; for limits on user text use `StringInfo`.
- Lines end with `\n`, on Windows too. Output is UTF-8 without a mark.
- Regex: `\z` for the end, not `$`.

## JSON

- `System.Text.Json` with generated code only: every stored type is listed in `CoreJson.cs`. Loose JSON (`[String: Any]`) is `JsonObject`.
- Nil is left out, never `null`. Unknown fields are ignored. Input that does not decode is null, never an exception (only `config.json` is an error): read loose JSON through the
  helpers in `FileIO` (`Str`, `Num`, `Bool`, `Obj`, `Arr`), which answer null on a wrong type.
- Non-Latin text and `/` are written as they are. Where Swift sorts keys, `FileIO.Sorted` does.

## Files and processes

- `FileIO` and `Os.Files` only, never `File.*` on a shared file. The rules per file: `FILES.md`. An `IOException` is not "missing".
- Paths are the system's own. Never cut a path by hand: `Path.*`. Transcript folder names: every character that is not an ASCII letter, a digit or
  `-` becomes `-` (`Transcripts.DirName`), looked up without regard to case.
- Environment variables have no case on Windows: dictionaries come from `HopperEnvironment.Vars` and keep its comparer.
- Never start a `.cmd` or `.bat` with arguments, and never build a command line for a shell out of values. The only shell is `UserShell`, for
  commands the user wrote.
- Never read, copy, print or log a sign-in, a token or a key. `<profile>/.credentials.json` is never opened.

## Tests

- xunit v3, `windows/tests/Core`, one file per Swift test file, same test names. A ported test keeps every assertion. A Swift test that cannot
  apply is named at the top of the file with the reason. Never weaken a test to make it pass: say so.
- One class: `tests/Core/bin/Debug/net10.0/SessionHopper.Core.Tests --filter-class '*PolicyTests'`.
- Test folders are temp folders, removed afterwards. Never the real home, `~/.claude` or the app's data. No network.
- `windows/tests/Windows` runs on Windows only: the system layer, and whole sessions in a pseudo console.
