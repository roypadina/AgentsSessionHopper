# CLI reference

```
sessionhopper [claude args...]            start a session on the first profile with room
sessionhopper -P work [claude args...]    start on "work" (others stay fallbacks); --only work = strict
sessionhopper --hold work [--resume <id>] start on "work" even when full or paused, and hold it there
                                          (no park, no automatic move: may bill extra usage)
sessionhopper --resume <id|name> | -c     adopt an existing session (bare --resume: numbered picker;
                                          a unique start of an id works too, 4+ characters)
sessionhopper run [-P a,b] [--only] -- <claude -p args>  one non-interactive run (bots, services): the
                                          prompt on stdin; a limit failure retries the turn on the next profile
sessionhopper sessions [n|all] [--all-dirs]  resumable sessions here (or everywhere), with names
sessionhopper switch [profile] [--now]    move this session at turn end (--session <id> from outside)
sessionhopper switch --cancel             drop this session's pending move (--session <id> from outside)
sessionhopper switch <profile> --all [--now]  move every live session there (at turn end unless --now)
sessionhopper hold on|off [--all]         never park or auto-move this session (or every session)
sessionhopper guard done|wait "<note>"    idle guard: the agent says work is finished / it waits for you
sessionhopper guard on|off|status [--json]  switch this session's guard, or show it (--session <id> from outside)
sessionhopper status [--json] [--show-private]  profiles, last-known usage, live sessions; a queued move shows how long it
                                          waited and what on (turn or background work; `--json`: `pendingSince`, `waitingOn`, `stalledSince`);
                                          a relaunch that did not start shows as stalled; --show-private (also on
                                          `profiles list` and `alerts status`) adds the login emails and the start
                                          of the ntfy topic; without it `emails` is empty and `ntfyTopic` is missing
sessionhopper refresh [profile...] [--stale]  fresh usage now: one tiny haiku `claude -p` per profile
                                        (--stale: only profiles with no sample in 6 h; the app does this by itself)
sessionhopper profiles [list [--show-private]|import|add <name> [--dir D] [--no-share] [--no-login]
                        |remove <name>|order a,b,c|export-config-dir <name> on|off]
sessionhopper profiles export <file>|- [--force]
                                          write your Claude profile list for another computer (- = stdout;
                                          --force replaces a file)
sessionhopper profiles import <file> [--dry-run [--json]] [--yes] [--settings] [--allow-paid]
                                          preview and add profiles from such a file (--settings: also apply its
                                          settings; --allow-paid: allow paid extra usage on added profiles;
                                          --yes: no prompt, needed without a terminal)
sessionhopper profiles import --undo [--yes]  review and undo the latest file import
sessionhopper profiles share <name> [--dry-run]  link history, task lists, /rewind and setup to the first profile
                                          and the live-session list (messaging across accounts)
sessionhopper profiles label <name> <text>|--clear  display name shown in the app, `status` and `profiles list`
                                          (the name used by aliases and -P never changes)
sessionhopper profiles thresholds <name> <suggest %> <park %> | default  this profile's own move / park thresholds
sessionhopper profiles share-plugins <name...>|--all | unshare-plugins …  use the first profile's plugins folder
                                          (one plugin set, no drift); the on/off list follows it at each launch:
                                          turn plugins on/off there or with `sessionhopper plugins enable|disable`
sessionhopper plugins status | sync | <claude plugin args…>   run once on the first profile, under a lock, then synced
                                          (Claude Code plugins; `sessionhopper plugin` installs sessionhopper's own skill)
sessionhopper profiles pause <name> <30m|2h|1d|forever|5h-reset|weekly-reset> | profiles unpause <name>
                                          a paused profile counts as full: nothing starts or moves there, its sessions
                                          move off at turn end
sessionhopper profiles weekly-block <name> <percent>|off|default  hold this profile once its weekly usage reaches the
                                          percent: never picked until the window resets (config weekly-block; off = never)
sessionhopper profiles priority <name> <n>|default  lower is preferred (Claude 1, API keys 10); equal priorities
                                          don't trade places before a limit; a freed-up better one is moved back to
sessionhopper profiles extra <name> on|off|default [--priority <n>|default]
                                              past the plan limit, go on with the account's paid extra usage (on) or
                                              park (off); its own priority, default 5 (after every plan, before API keys)
sessionhopper profiles add <name> --openrouter [--model opus=anthropic/claude-opus-5 ...] [--key-file F]
                                          [--resets daily|weekly|monthly]  pay-per-use fallback on your OpenRouter key
sessionhopper profiles add <name> --anthropic [--key-file F] [--resets ...]  billed to a Claude Console API key
sessionhopper profiles add <name> --gateway <url> [--model opus=<name> ...] [--key-file F] [--resets ...]
                                          any Anthropic-compatible gateway (e.g. LiteLLM in front of an OpenAI key)
sessionhopper profiles key <name> < file  store that profile's secret: its API key, or for a Claude profile on a
                                          server a `claude setup-token` (Keychain on macOS, private file on Linux)
sessionhopper profiles key <name> --remove  remove a stored key or token (in its default place) for a name that is
                                          no longer in the list and has no running session
sessionhopper login <profile>             run `claude auth login` for that profile
sessionhopper login <profile> --token     make a `claude setup-token` for it in a throwaway folder, paste it
                                          (several lines are fine), check it works and is not another profile's account
sessionhopper mcp share on|off <profile...>  share one MCP login store between profiles that run on a
                                          setup-token; /login and /logout are off there (see Shared MCP logins)
sessionhopper mcp status                 which profiles share and which MCP servers are signed in
sessionhopper mcp store <dir>|default    choose the shared MCP store folder
sessionhopper mcp restore                restore this store's MCP login backup
sessionhopper mcp clear                  delete this store's MCP logins and backup
sessionhopper alerts [status [--show-private]]  which alerts go where: Mac pop-up and/or ntfy, per profile
sessionhopper alerts set <profile|all> <switch|no-room|usage-warning|usage-critical|paid|warmup|guard|memory|all> [mac on|off]
                        [ntfy on|off] [active-only on|off]
sessionhopper alerts ntfy <server url> [<topic>] | ntfy off | ntfy token < file | ntfy fallback < file
                                          topic on stdin keeps a public one out of shell history; off also forgets
                                          the token and fallback; each send is a line in ntfy.log in the state folder
sessionhopper alerts test | alerts log [-n 20]
sessionhopper warmup [status] [--json]    warm-up plan and reason per profile (opt-in, experimental)
sessionhopper warmup on|off|default [<profile>]   no profile = default for all; `off` for all also turns off profiles
                                          turned on by name (kill switch); `default <profile>` clears its own settings;
                                          `on` clears a self-pause and back-off
sessionhopper warmup set [<profile>] [mode smart|fixed] [time HH:MM|none] [days sun,mon,…|all] [lead <min>]
                         [follow on|off] [max <n>] [dry-run on|off] [keep-awake on|off]
                         [delivery local|scheduled|both] [scheduled-time HH:MM|none]
                         [scheduled-days sun,…|all] [follow-when-scheduled on|off]
sessionhopper warmup now <profile>        send now (refused while its 5-hour window is open, the profile is paused or
                                          auto-paused, off for a while, its weekly window is at the park threshold, or it is on extra usage)
sessionhopper warmup tick                 one check, for cron or a systemd timer (see Warm-up)
sessionhopper warmup forget               delete the learned start times
sessionhopper warmup cloud create <profile> [time HH:MM] [days sun,…|all] [delivery scheduled|both] [--replace]
                                          a claude.ai scheduled job for the planned start (one `claude -p` through
                                          Claude Code's undocumented RemoteTrigger tool; default: its warm-up time or
                                          06:00, every day, delivery both; --replace turns the stored job off first)
sessionhopper warmup cloud list <profile> the stored job id, and the account's jobs live
sessionhopper warmup cloud off <profile>  disable the job, forget it, delivery back to local (delete it on claude.ai)
sessionhopper shell [install|remove|status] [--shell zsh|bash|fish|tcsh] [--force]
                                          one marked `alias claude=… shim` line in your shell's startup file
sessionhopper shell link-shim             ~/.local/bin/sessionhopper-shim for cmux / JetBrains
sessionhopper plugin [install|status] [--profile X]  the agents-session-hopper skill in every profile
sessionhopper config [suggest N|park-at N|weekly-block N|off|park on|off|auto-move on|off|move-now on|off|wait on|off
                      |gateway last|order|manual|on-switch "<command>"|off|on-wake "<command>"|off|guard on|off|guard-idle <min>]  when API-key profiles are used
                      (default: last); a command run on every move, limit stop and park; one the menu-bar
                      app runs 10 s after the Mac wakes
sessionhopper config rules [--file F | --reset]   your own instructions, given to every session at its start
sessionhopper delegate [--model M] [-P a,b] [--here] "<task>" [-- <claude args>]  one self-contained `claude -p` turn on
                                          another profile with room (skips profiles where that model is spent); prints
                                          the answer
sessionhopper config prompt [--file F | --reset]  the prompt a cut-off session resumes with
sessionhopper version | --version | -v    this tool's version (does not start claude)
sessionhopper log [-n 20] [--json]        the switch log (types: switch, run, park, limit, login, suggest, queued, cancelled, stalled,
                                          relaunch_failed, extra, warmup, memory, live_update)
sessionhopper doctor                      check claude (2.1.145+), logins, shared history, thresholds,
                                          sessions running without sessionhopper, sessions whose process holds too much memory
sessionhopper install-hooks --profile X   report usage from sessions started without sessionhopper
sessionhopper uninstall-hooks --profile X undo install-hooks
sessionhopper shim [claude args...]       for cmux/IDEs: interactive runs are supervised, the rest
                                          go straight to claude (or link the binary as *-shim)
```

Exit codes: a session returns Claude Code's own exit code; `2` means the session was parked and no
reset time was known to wait for (the message shows how to resume it). `run` returns `75` when no
profile can take the turn (see [Servers, bots and OpenRouter](Servers-bots-and-OpenRouter)).
When a session ends, a session summary (name, about, recent prompts, status, dates, folder, resume
command) follows Claude Code's own resume hint: see [How it works](How-it-works#when-a-session-ends).

## Notes

- `profiles import` without a file still finds the profiles already on this computer. With a file, see [Getting started](Getting-started#moving-your-profiles-to-another-computer).
- `config guard on|off` switches the idle guard (default on; off and the idle time apply at once, on applies from a session's next start or move); `config guard-idle <min>` sets the idle time before a check (default 20, 2 to 240; the first check comes after that plus up to a quarter of it, max 2 min, so many sessions don't fire at once). Same as Settings → General → Idle Guard. `status` shows `guard: done (…)` per session.

- `switch` without a profile picks the next one in order with room. `--now` moves mid-turn; the
  resumed session is told what was interrupted.
- A bare `--resume` in a terminal is a numbered picker, 10 rows a page (`m` for more, Enter cancels);
  piped or scripted, it prints the list. `--resume "<name>"` takes the name `/resume` shows.
- `config move-now on` (needs `auto-move on`): past the park threshold the move or park happens at
  once, even mid-turn, instead of at the turn end. The cut-off turn is resumed with a note of what was
  interrupted. Held sessions are never cut into.
- `config wait on` (default): when a park leaves nowhere to run without paid usage, the session waits for
  the first known window reset (plus a minute) and carries on by itself; nothing runs, so nothing is billed.
  It waits for its own profile unless "move without asking" is on. Ctrl-C stops waiting;
  `switch <profile> --session <id>` moves it now. `wait off` exits with code 2 as before.
- `hold` keeps a session on its profile: no park, no automatic move. A move you confirm still happens.
  Past 100% Claude Code bills extra usage if the account allows it. A hold lasts until the session ends.
  A held session is still asked, near the limit for example; on a paused API-key profile only a limit stop asks.
- `--hold <profile>` starts (or resumes) a session on that profile even when it is full or paused, and holds it
  there. A parked session prints the matching command. `hold off` lets the rules act again.
- A profile that is not logged in is never picked, and `status` / `profiles list` show it as
  `not logged in (sessionhopper login <profile>)`. Naming one (`-P`, `--only`, `--hold`, `run -P`,
  `delegate -P`) stops at once with that message when none of the named profiles is logged in. The first
  Claude profile is checked at each start but never shown as not logged in (it may run on an environment token).
- `switch` refuses a profile that is not logged in, or that does not share this session's history (`projects/`); the session keeps running. Once a move has started, `switch --cancel` says that there is none to cancel or that it is too late, and a `switch` sent meanwhile runs after the move.
- `switch --cancel` drops a pending move, also one you confirmed, and counts as "Not now" for its suggestion.
  A move the engine queued (move without asking, park) can come back at the next usage update; `hold on` stops that, and drops one that is queued already.
  The app has the same as **Cancel Move** in the session's menu.
- A conversation runs in one place at a time: resuming one that is open in another terminal or VS Code panel is refused. Runs with `--no-session-persistence` save nothing and may overlap.
- `config.json` that cannot be read is never saved over: commands name the place in the file, and running sessions keep
  the settings they had. Correct it, or rename it to start with new settings.
- `install-hooks` edits one profile's `settings.json` (with a backup) so sessions started with plain
  `claude` also report usage and limit stops. Optional; `uninstall-hooks` restores your status line.
- `profiles share` never deletes: a folder with content becomes `<item>.ash-backup-<time>`, its files are
  merged into the first profile (newer copy wins, and of a conversation never a shorter one; the replaced one stays
  in the backup). A share that was cut off is finished the next time. It refuses while
  `claude` runs on that profile. `--dry-run` shows the plan.
- `profiles share` also links `sessions/`, Claude Code's list of running sessions. With one list, sessions on
  every account find each other: `@name`, `/peers` and messages between sessions work across accounts. This
  relies on undocumented Claude Code behaviour; `doctor` shows it per profile (cross-account messaging on/off).
  A session moved to another profile keeps the name you gave it with `/rename`.
- A deleted shared MCP store stays deleted until you run `mcp restore` or sign in again.
  The next sign-in replaces the backup, and a new store folder starts empty. On a Mac, up to about 4 KB
  of sign-ins (often 2 to 4 servers) can be backed up. With more sign-ins there is no backup, so if
  the store is deleted, sign in again. After `mcp clear`, restart open sessions to drop any logins they still hold.
- `shell install` picks the file from `$SHELL`: zsh `~/.zshrc` (or `$ZDOTDIR`), bash `~/.bash_profile` (else
  `~/.bashrc`), tcsh `~/.tcshrc` (else `~/.cshrc`), fish its own `~/.config/fish/conf.d/sessionhopper.fish`.
  A symlinked startup file is edited at its target. `--force` adds the line even if you define `claude`
  yourself.
- `profiles remove` only removes the entry from the list; the folder and its login stay.
- `config prompt` prints the continue prompt in use. `--file F` sets your own (placeholders `{reason}`
  why it stopped, `{jobs}` and `{crons}` with their own headings or empty, `{from}` and `{to}` profile
  names); `[sessionhopper] ` is always put in front. An empty file or `--reset` restores the built-in one.
