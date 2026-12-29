# Shared test vectors

The Mac and Linux engine is Swift, the Windows one C#. These files hold fixed inputs and what the Swift engine makes of them. Both test
suites read them, so a difference between the engines fails a test instead of a user's session.

| File | What is in it |
|---|---|
| `policy.json` | `worlds`: profiles, settings and usage, and every answer of the policy to them (what to do, picks, order, holds, next room); `manual_filtered` |
| `limits.json` | merging of samples, reading a status line, labels, free times, pace, reset times and ages in words |
| `config.json` | `decode`: odd `config.json` files and what is loaded; `round_trip`; `save`: what is refused, in which words; pause ends, order, labels |
| `launch_plan.json` | the settings given to Claude Code, the caller's own settings, relaunch arguments, continue prompts, the child's environment |
| `gateway.json` | variables and model names for API-key profiles, credit resets, addresses, keys that are refused |
| `guard.json` | the idle guard: one entry per rule of `decide`, texts, jitter, clocks step by step, odd state files |
| `alert_style.json` | alert kinds, their words and pop-up styles |
| `limit_resets.json` | the shared usage cache: grants, summary, hint |
| `transcripts.json` | `read`: a transcript and all that is read out of it; its launch folder, folder names, who sent a prompt, listing and finding by name |
| `hooks.json` | `hook`: calls of the hook one after the other, with the output and the files after each; suggestion texts |
| `status_line.json` | the same for the status line; whose status line runs |
| `one_shot.json` | arguments of `run`; `output`: what `claude` printed and what it means; reset times in texts; what a failure marks |
| `warmup.json` | settings with every default, learning, planned times, `decide`, checks of a send, the rows of `warmup status` from files |
| `cloud_job.json` | schedule, request body and prompts, reading the replies |
| `alerts.json` | rules; `tell`: events and samples one after the other, with the new alerts and the memory after each; ntfy addresses |
| `snapshot.json` | open questions grouped, what happens to a suggestion, `status --json` read from files |
| `profile_file.json` | portable profile export bytes, file refusals, and import previews from a config, home facts and choices |

## Who writes and who reads

- `Tests/SessionHopperCoreTests/VectorTests.swift` computes every entry again and compares it with the files, on a Mac only: Foundation on Linux
  reads some odd JSON in its own way.
- The C# tests in [AgentsSessionHopper-Windows](https://github.com/roypadina/AgentsSessionHopper-Windows) (`tests/Core`) read the files (they are copied next to the test program, folder `vectors`).
- Never edit a file by hand. After a wanted change of the Swift engine run `ASH_WRITE_VECTORS=1 swift test --filter VectorTests`, then read the
  diff: each changed line is something the C# engine has to do too.

## Format

A file is an object of groups, a group is a list of entries, every entry has a `name` that is unique in its group. The other keys are the inputs,
and `out` (or a key named after the answer) is what the engine says.

- `null` means nil: no value, nothing printed, not refused. `refused` is the exact text of the error.
- The group `settings` names the time zone and the language in which times are worded. A test has to use both, whatever the computer is set to.
- Times are seconds since 1970. `now` is the time the engine is asked with: Friday 15 January 2027, 03:00 in New York.
- `config`, `limits`, `profile`, `state`, `event`, `snapshot` have the form of the stored files, with missing keys left out: decode them with the engine's own types.
- Numbers compare as numbers (`85` and `85.0` are the same), objects without regard to the order of keys. Lists have an order.
- Everything outside ASCII is written as `\uXXXX`.
- In `profile_file.json`, `file` and the export's `out` are whole texts, compared byte for byte after decoding the outer JSON.
  `home_facts.places` and `home_facts.storedKeys` use the incoming names. A place states whether the folder is `free`, a real
  `profile`, or `unsafe`. It can also give the spelling on disk and the name of its current owner. The read case with `repeat`
  stands for that text repeated the given number of times.
- A transcript is a list of lines; `{"repeat": line, "times": n}` stands for n equal lines. Every line ends with `\n`.

Entries with files:

- `files` are written before the first call. Names are relative to a test folder of your own: `state/…` is the state folder, `home/…` the home folder.
- `files` inside a step is the whole state folder after that call, without files whose name starts with a dot (locks). A content that is a JSON object is
  given as JSON, a `.jsonl` as a list of its lines, all else as text.
- `@ROOT@` is the test folder, `@PID@` the test's own process id (a process that is alive). Put them in before, and back afterwards.
- `@NOW@` stands for any number that is a time of the run itself, `@TS@` for a time stamp in `ts`, `@ID@` for the id of an alert, `@UUID@` for a new id.

## What does not hold on Windows

These entries hold the form of the Mac and Linux. The C# engine gives the same there (the parity run needs it); on Windows it has tests of its own.

- `launch_plan.json` `settings`: the hook commands are one text for `/bin/sh`.
- `launch_plan.json` `child_environment`, `gateway.json` `store_key`: key files that only the user can read (mode 600 in a folder of mode 700).
- `status_line.json`: entries with `needs_shell` run a command with `/bin/sh`.
- `transcripts.json` `cwd`, `hooks.json` "a plugin's own monitor is not work": paths that start with `/`.

Names, addresses, keys and ids are made up.
