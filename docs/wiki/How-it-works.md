# How it works

## Starting a session

`sessionhopper` picks a session id up front and starts the official `claude`:

```
CLAUDE_CONFIG_DIR=<profile folder> claude --session-id <id> --settings '{"hooks":{…},"statusLine":{…}}'
```

- For `~/.claude` the variable is left unset by default (setting it makes Claude Code look for a
  differently named login). `sessionhopper profiles export-config-dir <name> on` changes that.
- `CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG=1` is set too. Recent Claude Code (seen from 2.1.339) otherwise stops a conversation that
  started on another `/login` account at a "This session belongs to another account" question, and a move would wait there.
- `--settings` applies to this session only and writes no file. Its hooks are added to yours, not
  replacing them ([settings precedence](https://code.claude.com/docs/en/settings)).
- `claude` stays in the same process group, so it owns the terminal. Ctrl-C goes to Claude Code;
  SIGTERM/SIGHUP are passed on.

## Usage

Claude Code sends its status-line command a JSON object that includes, for Pro and Max plans,
`rate_limits.five_hour` and `rate_limits.seven_day` (`used_percentage`, `resets_at`)
([docs](https://code.claude.com/docs/en/statusline)). `sessionhopper statusline` saves those numbers per
profile, then runs **your** status-line command with the same input and prints its output.

A profile with no recent session has no numbers ("unknown") and counts as having room, as long as it is
logged in. A profile that is not logged in (Claude Code's own `claude auth status` says so) is never picked:
not for a new session, a move, `run`, `delegate` or the VS Code panel. Before each launch it is checked
again, so a login made anywhere counts at once. The first Claude profile in the list is checked at each
start and move but never remembered or shown as not logged in: it may run on a `CLAUDE_CODE_OAUTH_TOKEN` from
the environment, which other callers cannot see. A window whose reset time has passed counts as reset.

## Turns and limit stops

Hooks ([docs](https://code.claude.com/docs/en/hooks)) keep track of the turn:

| Hook | What it records |
|---|---|
| `UserPromptSubmit` | a turn is running |
| `Stop` | the turn ended; `background_tasks` still running; `session_crons` (scheduled tasks) |
| `SubagentStop` | a background agent finished; refreshes the job list |
| `StopFailure` with `error: "rate_limit"` | the account hit its limit |
| `StopFailure` with `authentication_failed`, `oauth_org_not_allowed` or `account_on_hold` | this profile cannot run (for example its login expired): handled like a limit stop |
| `Stop` and `SessionStart` (`asyncRewake`, `hook --guard-wait`) | the idle guard's waiter: waits for the supervisor, then exits 2 so Claude Code starts a turn with the guard text (Claude Code 2.1.345+) |
| `SessionStart` | tells the agent (a few dozen tokens) that the session runs under AgentsSessionHopper and on which profile; with `source: "clear"`, `/clear` started a new conversation in the same process; `"resume"` or `"fork"` with another id: `/resume` or a copy went on in that conversation, and the next move follows it |

## The idle guard

The supervisor watches each interactive session. A new request from you arms the guard (the hook only stores the prompt id; the supervisor reads who sent it from the transcript, so scheduled-task fires and background reports never arm it; a message from another session re-arms it). When an armed session has been idle for the configured time (`config guard-idle`, 20 minutes by default, plus up to a quarter of it, at most 2 minutes, per session so many sessions don't fire at once; the clock does not run while the Mac sleeps) and none of the rules that keep the engine out of the way apply (a turn or background work, a queued move, hold, pause, usage at the suggest threshold, extra usage, an API-key profile, a limit stop, Esc), it writes a wake file. The waiter hook picks it up and exits 2, which starts one turn with a short text asking the agent to continue, or to run `guard done` / `guard wait`. Three checks, each with different wording, then a "Session may be stuck" alert. Without a waiter (older Claude Code, or none alive) the check is one same-profile relaunch with the same text. State lives in `sessions/<id>.guard`, survives moves and is removed when the session ends.

## A move

1. You confirm (menu, pop-up, `sessionhopper switch`, or the agent runs it).
2. When the turn is over and no background job is left, the engine ends `claude` (SIGTERM, then SIGKILL
   after 10 s). A background job holds the move for 10 minutes at most; a job that Claude Code reports finished does not hold it. "Over" means the hooks say so **and** the transcript ends with Claude's reply, so a
   reply still being written is never cut off. A turn you stop with Esc sends no hook: once the transcript
   shows a finished record after it and has been quiet for 20 s, the turn counts as over.
3. It starts `claude --resume <id>` with the next profile's folder.

## What a move looks like

- **Idle session** (the turn is over, no background jobs): it comes back silently and waits for your
  next message. Nothing is lost and no turn runs.
- **Work in flight** (`switch --now`, the hard threshold with move-now on, a usage-limit stop, or a
  transcript that ends without Claude's reply): it comes back with one `[sessionhopper]` message telling
  the agent to redo the interrupted step, restart unfinished subagents and background jobs, and carry on.
  The message lists the background jobs and scheduled tasks that were running.
- **A queued move** whose agent was told to wind down ends with a short continue prompt, so the session carries on by itself.
- **A profile you chose** (`switch <profile>`) is not moved away from for 10 minutes (no threshold suggestion, no
  "move without asking"), unless it hits a limit or login stop there or you pause that profile.
- **A profile whose login expired**: the turn fails, and the session moves on (or you are asked) with a
  "login expired" continue prompt. Log that profile in with `sessionhopper login <profile>`.
  After a limit or login stop the session skips that profile until its next known reset (an hour at most), or until you move there yourself.
- **A relaunch that exits early** falls back to the next profile with room and skips the failed one for an hour.
- **Scheduled tasks**: Claude Code restores `CronCreate` tasks on resume; a self-paced `/loop` and
  wakeups are not restored. The continue message asks the agent to check with `CronList` and re-create
  only what is missing.
- **Your own continue message**: `sessionhopper config prompt --file my-prompt.txt` (placeholders
  `{reason}` `{jobs}` `{crons}` `{from}` `{to}`); `--reset` goes back to the built-in one.

Resuming under another profile works because all profiles share one `projects/` folder, where Claude
Code keeps conversation transcripts. This sharing is not a documented Claude Code interface;
`sessionhopper doctor` checks it.

## When a session ends

After Claude Code's own "Resume this session with" hint, `sessionhopper` prints a summary, so you know
which session that id is:

```
[sessionhopper] session summary
  name      billing-split
  about     Split the billing service into modules
  recent    · move the invoice code into its own module
            · run the tests again
            · open a PR for this
  status    ended, last turn finished · on personal
  started   2026-10-14 17:14
  last used 2026-10-29 15:27
  folder    ~/Code/shop
  id        6f1c2b9e-3d4a-4e8f-9b21-7c5d0a1e2f34
  resume    sessionhopper --resume 6f1c2b9e-3d4a-4e8f-9b21-7c5d0a1e2f34
```

- **name**: the `/rename` title, else Claude Code's automatic title.
- **about**: the automatic title when you renamed the session, else your first prompt.
- **recent**: the last three prompts you typed (slash commands, interrupts and injected text skipped).
- **status**: whether the last turn finished or was cut off, a non-zero exit code, the profile and the
  moves this run.
- **last used**: the newest timestamped entry in the transcript, not the file date.

A parked session shows it above the resume lines. A session that never got a prompt has no transcript,
so it shows none.

## Files

Everything lives in `~/Library/Application Support/AgentsSessionHopper/`:

| Path | What |
|---|---|
| `config.json` | profiles (order), thresholds, settings |
| `profiles/<name>.limits.json` | last-known usage per profile |
| `sessions/<id>.*` | live session state (removed when the session ends) |
| `removed-profiles.json` | private record of the last 20 profile removals, used by open sessions |
| `events.jsonl` | the switch log, one JSON object per line, kept 90 days |
| `warmup.json` | warm-up sends, back-off and pauses per profile (only while warm-up is on) |
| `warmup-starts.jsonl` | learned start times: one epoch per day's first prompt after a 3-hour gap, kept 90 days |
| `activity` | empty file; its modification time is the last prompt (warm-up) |
| `backups/` | copies of settings.json made by `install-hooks` |
