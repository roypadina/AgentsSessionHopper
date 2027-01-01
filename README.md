<div align="center">

<img src="Assets/icons/AppIcon-1024.png" alt="AgentsSessionHopper app icon" width="160">

# AgentsSessionHopper

### Profiles for Claude Code. One conversation, any of your accounts.

Keep your own Claude accounts side by side. When one runs low, continue the same conversation on
another with one click. Nothing lost, nothing re-explained, and nothing moves until you say so.

[![macOS](https://img.shields.io/badge/macOS-14%2B-000000?logo=apple&logoColor=white)](https://www.apple.com/macos/)
[![Swift](https://img.shields.io/badge/Swift-6-F05138?logo=swift&logoColor=white)](https://swift.org)
[![Universal](https://img.shields.io/badge/Apple%20Silicon%20%2B%20Intel-universal-555555?logo=apple&logoColor=white)](#requirements)
[![Release](https://img.shields.io/github/v/release/roypadina/AgentsSessionHopper?logo=github&label=release)](https://github.com/roypadina/AgentsSessionHopper/releases/latest)
[![Homebrew](https://img.shields.io/badge/brew-roypadina%2Ftap-FBB040?logo=homebrew&logoColor=white)](https://github.com/roypadina/homebrew-tap)
[![CI](https://github.com/roypadina/AgentsSessionHopper/actions/workflows/ci.yml/badge.svg)](https://github.com/roypadina/AgentsSessionHopper/actions/workflows/ci.yml)
[![Website](https://img.shields.io/badge/website-apps.roypadina-2F62E6)](https://apps.roypadina.synology.me/apps/agents-session-hopper/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg?logo=opensourceinitiative&logoColor=white)](LICENSE)
[![Ko-fi](https://img.shields.io/badge/Ko--fi-support-F16061?logo=ko-fi&logoColor=white)](https://ko-fi.com/roypadina)
[![PRs welcome](https://img.shields.io/badge/PRs-welcome-brightgreen.svg)](CONTRIBUTING.md)

```bash
brew install --cask roypadina/tap/agents-session-hopper
```

<img src="docs/demo.gif" alt="AgentsSessionHopper in action: the menu bar shows the fullest profile's usage, the panel opens with each profile's usage and live sessions, and when Work nears its limit it asks to continue the conversation on Personal and moves it at turn end." width="720">

<img src="docs/screenshots/popover.png" alt="The menu-bar window: a prompt to move a session from work to personal, then one card per profile with its usage bar, when it switches at the current pace, and a menu of its sessions" width="360">

</div>

> AgentsSessionHopper is an independent open-source tool. It is not made by, affiliated with, or
> endorsed by Anthropic. Claude and Claude Code are trademarks of Anthropic, PBC.

## Features

- **Profiles.** Each of your accounts gets its own Claude Code configuration folder, the way
  [Claude Code documents running several accounts](https://code.claude.com/docs/en/authentication).
  Existing `~/.claude` and `~/.claude-*` folders are picked up; new ones are created with your
  setup and history shared, and logged in through Claude Code's own `claude auth login`.
  Give a profile a display name (Settings → Profiles → double-click or right-click → Rename…, or
  `sessionhopper profiles label <name> <text>`); its name, used by aliases and `-P`, never changes.
- **Live usage per account**, from what Claude Code reports to its own status line (5-hour and weekly
  windows). Your own status line keeps working. The menu-bar window shows one row per profile with its
  login email, a usage bar and what comes next: when it switches at the current pace, when a full profile is free
  again, or that it is ready. Each row's sessions sit in a menu with their moves, Cancel Move and Hold.
  Usage no session has reported for 6 hours is refreshed by itself; the Refresh button (⌘R) refreshes every profile now.
  A Claude profile's row also shows its claude.ai limit resets (Settings → Usage on claude.ai): how many are left and
  the first use-by date. While one can be used, the row says "Run /limit-reset in Claude Code on this profile"; the app
  never uses one itself. This needs an Agents Monitor version that reads them.
- **You are asked before a move.** At 85% (adjustable), when another profile has room, a pop-up and
  the menu bar ask: *"work is near its usage limit (88%). Continue this conversation on personal?"*
  Confirm, and the session moves when the current turn ends, resuming the same conversation.
  The VS Code side panel is the exception: at a limit it moves by itself.
- **Limit stops ask too.** If Claude Code stops on a usage limit, you are asked whether to continue on
  another profile, and the work picks up where it stopped.
- **Park before paid usage** (by default). Past 97% with nothing confirmed, the session ends at its
  next turn end instead of running into paid extra usage, then waits for the usage window to reset and
  carries on by itself (or tells you how to resume it when no reset time is known).
- **Extra usage per account, with its own priority** (Settings → Extra Usage, or `sessionhopper profiles extra <name> on --priority 5`):
  allow an account's paid extra usage and it joins the order of use after the plans, for example
  plan A → plan B → plan C → extra usage of A → extra usage of B. Not allowed = park as above.
- **No room at launch?** In a terminal you get a menu: wait for the reset, start on a chosen profile anyway
  (held there), or quit.
- **Move without asking** — optional, off by default, explained in Settings.
- **Weekly hold** (Settings → Hand-off → Weekly Hold, or `sessionhopper config weekly-block <percent>|off`): an account
  whose weekly usage is at or above the percent is held. A move, a suggestion, a new session or a hop never picks it
  until its weekly window resets, and its row shows *"Held: weekly 92% ≥ 90% · resets Tue 01:06"* (also in
  `sessionhopper status`). Off by default. Give one account its own percent, or never hold it, with
  `sessionhopper profiles weekly-block <name> <percent>|off|default`. A move you choose yourself still goes ahead, with a warning.
  While every Claude account is held, sessions go to an API-key profile if `sessionhopper config gateway` allows it
  (`last`, the default, or `order`; never `manual`). The VS Code panel cannot wait for a reset: when every Claude
  account is held and no API-key profile takes over, a new panel conversation still starts on the first account.
- **Thresholds per profile** (Settings → Hand-off → Per Account, or `sessionhopper profiles thresholds <name> <suggest> <park>`):
  leave a work account early and run a spare one to the edge. Each profile is measured against its own pair,
  both when sessions leave it and when it counts as having room.
- **Move all sessions at once** to one profile (⋯ menu or right-click → Move All Sessions To, or
  `sessionhopper switch <profile> --all`), or just one profile's (its sessions menu → Move All N To): each session
  moves when its current turn ends.
- **One plugin set for every profile** (`sessionhopper profiles share-plugins --all`): every profile uses the first
  profile's plugins folder, so installs and versions can't drift; `sessionhopper plugins update --all` updates them once.
  Turn plugins on or off on the first profile (or `sessionhopper plugins enable|disable`): sharing profiles follow its list.
- **Pause a profile** for a while, until its 5-hour or weekly reset, or until you resume it (right-click its row,
  or `sessionhopper profiles pause <name> 2h|5h-reset|weekly-reset|forever`). It counts as full: nothing lands
  there and its sessions move off at their turn end.
- **Session rules and `delegate`.** Give every session your own instructions (Settings → Prompts → Session
  Rules). `sessionhopper delegate --model fable "<task>"` hands one self-contained task to another of your accounts
  that still has that model and prints the answer. It counts against that account's own limits; the spent account
  stays spent until its reset.
- **Alerts on your Mac and your phone** (Settings → Alerts, or `sessionhopper alerts`): when sessions
  move off a profile and where to, when no profile has room, and when a profile passes the warning or
  critical threshold. Each kind is switched on per profile, as a Mac pop-up and/or an
  [ntfy](https://ntfy.sh) push (ntfy.sh or your own server). Usage alerts can wait for a profile a session
  here runs on, so an account also used elsewhere stays quiet. Many sessions moving off one profile at
  once give one alert, then that profile stays quiet until it frees up.
- **Copy for Agent** on alerts that need attention and on move questions copies a prompt for an agent session you already have open.
- **Pop-up alerts** (Settings → Alerts → Pop-up Style): on the Mac, alerts and the question whether to move
  appear as the app's own pop-up at the top of the screen. Drag to move it, or choose Snooze for 15 minutes, 1 hour, or 4 hours. Handoff, the default for moves and limits, shows the
  session going from one account to another with both usage bars; Island, Capsule and Hairline are smaller.
  Pick one per case, with Preview and Restore Defaults. Two or more alerts at once arrive as one group: a card
  per alert, newest first, that opens in place on a click (Settings → Alerts → Alerts in a group: Click to
  expand or Always expanded); at-limit and no-room rows start open. The header has **Dismiss All**, and each row has
  an X that closes it without opening it (on a move question that is the same as Not now).
- **High memory use alert**: a terminal session's `sessionhopper` process that holds more than 500 MB says so once
  (Settings → Alerts, on by default); `sessionhopper doctor` lists every such session, VS Code panel sessions too.
- **Warm-up** (opt-in, experimental; Settings → Warm-up, or `sessionhopper warmup on`): sends one tiny message when an account's
  5-hour window has ended, so the next window starts before you do. See [Warm-up](#warm-up-opt-in-experimental).
- **Menu-bar usage your way** (Settings → General): the fullest profile in use, every profile in use,
  the profiles you pick, or nothing.
- **Switch log** of every suggestion, move, park and limit stop (90 days), browsable in Settings → Log or
  from the right-click and ⋯ menus (Show Hand-off Log).
- **Notification History (⌘Y)** in the right-click and ⋯ menus keeps the steps of move questions, alerts and update
  notices. An open move question can still be answered from its history row.
- **Hard to lose.** Open the app again from Applications or Raycast and Settings appears, even when a full
  menu bar hides the icon. Record a global keyboard shortcut in Settings → General to open the window
  from any app. The icon's VoiceOver label reads the fullest profile's usage.
- **A summary when a session ends:** its name, what it is about, your last three prompts, how it
  ended, when it started and was last used, its folder and the resume command.
- **Messaging across accounts.** Shared profiles also share Claude Code's list of running sessions, so
  `@name`, `/peers` and messages between sessions reach sessions on every account. A session keeps its
  `/rename` name when it moves. `doctor` shows whether it is on per profile.
- **A CLI** (`sessionhopper`) that does all of it from the terminal, plus a shim for cmux and IDEs.

<div align="center">
<img src="docs/screenshots/settings-handoff.png" alt="Settings, Hand-off page: move without asking (off), hold every session, suggest at 85%, plan counts as full at 97%, Weekly Hold (off, with a choice per account), per-account thresholds" width="520">
</div>

<div align="center">
<img src="docs/screenshots/settings-extra-usage.png" alt="Settings, Extra Usage page: per account Not allowed or Allowed with a priority, and the order of use: plans first, then extra usage, then API keys" width="520">
</div>

<div align="center">
<img src="docs/screenshots/popup-handoff.png" alt="The Handoff pop-up: Near limit, Work is near its usage limit; the session's folders; Work at 88% used, an arrow marked suggested, Personal at 12% used; buttons Move, Not now and Hold" width="460">
</div>

<div align="center">
<img src="docs/screenshots/popup-group.png" alt="Several alerts as one group: a card headed 3 alerts with Dismiss All, each row with an X, rows No room (open, with Work at limit and no profile with room), Near limit (open, Work at 88% to Personal at 12%, buttons Move, Not now and Hold) and Moved (closed, with OK)" width="480">
</div>

<div align="center">
<img src="docs/screenshots/settings-alerts.png" alt="Settings, Alerts page: ntfy server and topic, Alerts in a group with Preview, the Pop-up Style per case with Preview and Restore Defaults, then per profile which alerts go to the Mac and to ntfy" width="520">
</div>

## Idle guard

A session that goes quiet with its request unfinished (the agent stopped to ask nothing, or got stuck) is woken once it has been idle for 20 minutes. The guard sends the agent a short automatic message; the agent either carries on (never past a question it asked you), or runs `sessionhopper guard done "<what>"` (all work finished) or `sessionhopper guard wait "<what you need>"` (waiting for you), which silences the guard until your next request. At most three checks per request, then a "Session may be stuck" alert and silence (on Claude Code older than 2.1.345: one relaunch check, no alert).

```
sessionhopper guard done|wait "<note>"     the agent says it is finished / waiting for you
sessionhopper guard on|off|status [--json] switch it for this session, or show its state (--session <id> from outside)
sessionhopper config guard on|off          default on; off applies at once, on from a session's next start or move
sessionhopper config guard-idle <min>      idle time before a check (default 20, 2 to 240); the first check comes after that
                                           plus up to a quarter of it (max 2 min), so many sessions don't fire at once
```

The same two settings are in Settings → General → Idle Guard. On Claude Code 2.1.345 or newer a check is a background `asyncRewake` hook: it starts one turn and leaves your unsent text and any `/loop` alone. On older versions it restarts Claude Code on the same account (an unsent draft is lost). Each check costs one turn; it never runs during a turn, background job or scheduled task, with a move queued, on a held or paused profile, over the suggest threshold, on extra usage or an API-key profile, or after you pressed Esc. Only interactive sessions are guarded, not `run`, `delegate` or `-p`.

## Requirements

macOS 14 Sonoma or later · Apple Silicon and Intel (universal binary) ·
[Claude Code](https://code.claude.com/docs) **2.1.145 or newer** installed, with a Pro or Max plan per
account (usage numbers come only for those). Any terminal and any shell: nothing depends on cmux or a
particular shell setup.

**Linux (x86_64):** the `sessionhopper` CLI only, no menu-bar app. Built for servers that run
`claude -p`; see [Servers, bots and Linux](#servers-bots-and-linux).

**Windows 11 (x64):** its own app, [AgentsSessionHopper-Windows](https://github.com/roypadina/AgentsSessionHopper-Windows) (no download yet).

## Install

```bash
brew install --cask roypadina/tap/agents-session-hopper
```

This installs the app and links the `sessionhopper` command.

**Not notarized.** AgentsSessionHopper is self-signed (no paid Apple Developer ID), so macOS may block the
first launch. Open **System Settings → Privacy & Security**, scroll down and click **Open Anyway**, or
clear quarantine once (this also unblocks the bundled CLI):

```bash
xattr -dr com.apple.quarantine /Applications/AgentsSessionHopper.app
```

## Set up

Open the app. On first launch a **Welcome** window explains what it does, where its icon is and how to
start Claude Code with it, and has an **Open at Login** switch (Settings → About → **Welcome Guide…** shows
it again). A short tour follows it: **AgentsSessionHopper Guide** in the icon's right-click menu (also the ⋯
menu, About and Settings → General) opens it again. The Welcome window's **Set Up Profiles…** button opens the **setup window**, which walks through everything, one
click per step, and shows what each step changes before it does it:

1. **Profiles**: finds your Claude Code folders (`~/.claude`, `~/.claude-*`) or adds new ones, and logs
   each in with Claude Code's own login.
2. **Share history**: links conversation history, todo lists, `/rewind` checkpoints and your
   CLAUDE.md/agents/commands/skills, so a conversation can continue on any profile, and Claude Code's list of
   running sessions (messaging across accounts). Existing folders are
   moved to a backup and merged, never deleted.
3. **Make `claude` use it**: adds one marked alias line to your shell's startup file (zsh, bash, fish or
   tcsh), after a backup. Remove it with one click.
4. **cmux and JetBrains** (optional): a `sessionhopper-shim` link to use as the Claude binary path.
5. **Teach Claude about it**: installs the
   [`agents-session-hopper`](https://github.com/roypadina/padina-claude-code-plugins/tree/main/agents-session-hopper)
   skill into every profile with Claude Code's own `claude plugin install`.
6. **Check**: the same checks as `sessionhopper doctor`.

The same from the terminal: `sessionhopper profiles share <name>`, `sessionhopper shell install`,
`sessionhopper shell link-shim`, `sessionhopper plugin install`, `sessionhopper doctor`. Run setup again any
time from Settings → General.

## Quick start

```bash
sessionhopper profiles import            # find ~/.claude and ~/.claude-* profiles
sessionhopper profiles add work          # new profile: shared history, then Claude Code's own login
sessionhopper doctor                     # claude found, logins, shared history, thresholds

sessionhopper                            # start a session on the first profile with room
sessionhopper -P work "fix the tests"    # start on work; the others stay fallbacks
sessionhopper -c                         # continue the newest session in this folder
sessionhopper --resume                   # pick one from a numbered list (names included)
sessionhopper --resume 3f2a9c            # or an id, a unique start of one (4+ characters), or a name
sessionhopper --resume 3f2a9c --hold work  # on work even when full, held there (may bill extra usage)
sessionhopper switch                     # inside a session: move at turn end
sessionhopper status                     # profiles, usage, live sessions
```

Inside Claude Code you can also type `! sessionhopper switch`, or ask the agent to run it.
To supervise every interactive `claude` without the setup window: `sessionhopper shell install` (or add
`alias claude='sessionhopper shim'` to your shell's startup file yourself); for cmux or JetBrains,
`sessionhopper shell link-shim` and use `~/.local/bin/sessionhopper-shim` as the Claude binary path.

**Only sessions started through `sessionhopper` can move.** A `claude` that is already running, or one
started some other way, stays on its account; `install-hooks` alone only records limit stops. Restart
open sessions once: `/exit`, then `sessionhopper -c` in the same folder (or `sessionhopper --resume <id>`).
Terminals that **restore** sessions (cmux, tmux-resurrect, iTerm arrangements) re-run the command each
pane was first opened with, so restart those panes once too. The alias covers interactive shells only;
scripts and cron jobs still run plain `claude`.
Details in the [wiki](https://github.com/roypadina/AgentsSessionHopper/wiki).

## Take your profiles to another computer

In **Settings → Profiles**, choose **Export…**, review what goes in the file, then save it. Profile names
are written as shown. The file carries Claude profile settings and leaves out sign-ins, API keys and
API-key profiles, ntfy settings, commands, and history.

On the other computer, choose **Import from File…** and review the preview. New profiles go at the end
of the list. Turn on **Take over the settings too** to apply the file's settings to matching profiles and
the app. **Allow paid extra usage as in the file** applies only to new profiles. Sign in from the result
for any account that needs it.

**Undo Import** restores the previous settings if the config still matches the import and no session is
running on a profile it added. The folders and sign-ins stay on disk.

```bash
sessionhopper profiles export profiles.json           # use - for stdout, --force to replace a file
sessionhopper profiles import profiles.json --dry-run # preview only
sessionhopper profiles import profiles.json --yes     # add the profiles without a prompt
sessionhopper profiles import --undo                  # review and undo the latest import
sessionhopper profiles key old-work --remove          # remove a stored key or token for a name no longer in use
```

Use `--settings` and `--allow-paid` to opt in to the same choices from the command line. Without a terminal,
use `--yes` to apply or undo. `--dry-run` says when the file asks for paid extra usage; add `--json` for scripts. Bare `sessionhopper profiles import` still finds profiles on disk.

## OpenRouter as a last fallback

An OpenRouter profile runs the same unmodified `claude` against [OpenRouter](https://openrouter.ai)
with your own OpenRouter API key, through Claude Code's documented
[gateway settings](https://code.claude.com/docs/en/llm-gateway). It is pay per use, so it is used only
when no Claude profile has room, and a session on it is offered the way back as soon as one has.

In the app: **Settings → Profiles → + → OpenRouter key**. From the terminal:

```bash
sessionhopper profiles add openrouter --openrouter \
  --model opus=anthropic/claude-opus-5 --model sonnet=anthropic/claude-sonnet-5
sessionhopper profiles key openrouter < ~/Downloads/openrouter-key.txt
sessionhopper doctor
```

- **The key** never goes on a command line or into `config.json`. On macOS it is a Keychain item
  (service `agents-session-hopper`, account = the profile name). On Linux it is the systemd credential
  `$CREDENTIALS_DIRECTORY/<profile>` when the service has one (`LoadCredential=`), else
  `~/.config/agents-session-hopper/<profile>.key`, which must be private (mode 600).
  `--key-file <path>` sets your own file instead. The key is handed only to the `claude` it launches
  (and, with API-key spend on, an OpenRouter key also to OpenRouter's key-usage endpoint).
- **`--model alias=name`** maps Claude Code's aliases to OpenRouter model names (sets
  `ANTHROPIC_DEFAULT_<ALIAS>_MODEL`, and `--model opus` becomes the mapped name).
- **When the key runs out of credit** (HTTP 402), the profile counts as full until the next daily reset
  (00:00 UTC). `--resets weekly|monthly` if your key's limit resets less often.
- **Priorities.** Each profile has a priority, lower = preferred (Claude 1, OpenRouter 10 by default):
  `sessionhopper profiles priority <name> <n>`. A better priority with room always wins, and a session on a
  worse one moves back up as soon as a better one is free (with "move without asking" on; else you are
  asked). Profiles of equal priority never trade places before the current one reaches its limit. Example:
  `claude1` and `claude2` at 1, `claude3` at 2, OpenRouter at 10.
- **When OpenRouter is used** is a setting: `sessionhopper config gateway last` (default: only after every
  Claude subscription is full or on weekly hold), `order` (by its place in the profile list) or `manual` (only when you ask
  for it: `-P openrouter --only`, `switch openrouter`). Under `last` and `manual`, `-P openrouter`
  without `--only` still starts on a Claude profile with room.
- **A session moving onto a pay-per-use profile** gives a `paid` alert (Mac pop-up by default, instead of
  a `switch` alert), also when you moved it yourself. A session that starts there gives none.
  `sessionhopper alerts set <api-key profile> paid ntfy on` sends it to ntfy too.
  A session that runs on a Claude account's allowed extra usage also gives it (and the `extra` event), but only once the plan is at 100%.
- A revoked or wrong key makes `claude` retry for minutes before it fails. `CLAUDE_CODE_MAX_RETRIES=2` in
  the caller's environment shortens that.

## An Anthropic API key, or any other gateway

The same pay-per-use rules (priority 10, `config gateway`, out-of-credit = full until `--resets`) apply to
two more kinds of key profile:

```sh
# A Claude Console API key, straight to the Anthropic API (sent as ANTHROPIC_API_KEY)
sessionhopper profiles add api --anthropic
sessionhopper profiles key api < ~/Downloads/anthropic-key.txt

# Any Anthropic-compatible gateway: LiteLLM, a company proxy, a provider's Anthropic endpoint
sessionhopper profiles add llm --gateway http://localhost:4000 --model opus=gpt-5 --model sonnet=gpt-5-mini
sessionhopper profiles key llm < ~/Downloads/gateway-key.txt
```

In the app: **Settings → Profiles → + → Anthropic API key** or **Other gateway**.

- **Anthropic API key:** in an interactive session Claude Code asks once whether to use the key; answer
  **Yes**. Declining makes that profile fall back to the folder's Claude login (change it later in
  `/config` → "Use custom API key"). `claude -p` and `sessionhopper run` always use the key.
- **Other gateway:** its key must be letters, digits, `-`, `_` and `.` only (API keys always are); a
  self-chosen gateway key with other characters is refused.
- **OpenAI (or another non-Anthropic) key:** Claude Code speaks only the Anthropic Messages API, so an
  OpenAI key needs something in between. Either add an OpenRouter profile and map the aliases to OpenAI
  models (`--model opus=openai/gpt-5`), or run a translating gateway such as
  [LiteLLM](https://docs.litellm.ai) with your OpenAI key and add it with `--gateway <its URL>`.

### What an API-key profile spent

Turn on **Settings → General → API-Key Spend** to see the spend on the profile's row in the menu-bar
window, checked every 15 minutes and on Refresh. It is off by default: turned on, the app makes these
requests itself.

- **OpenRouter:** today and this month (UTC), read with the profile's own key from OpenRouter's
  key-usage endpoint.
- **Anthropic API:** the last 30 days for that key: actual cost up to yesterday 00:00 UTC, plus an estimate for yesterday and today from
  token counts at list price after it (the cost report fills recent hours late). This needs an Admin key
  (`sk-ant-admin…`, Claude Console → Settings → Admin keys) of the organization the key belongs to. Paste
  it in the same section; it is kept in its own Keychain item and sent only to api.anthropic.com. A key
  that is not in that organization shows no amount.
- **Other gateways:** no amount.

## The VS Code extension

Set the official Claude Code extension's **Claude Process Wrapper** to `sessionhopper` (VS Code settings
→ `claudeCode.claudeProcessWrapper`, e.g. `/opt/homebrew/bin/sessionhopper`; Linux: the full path of the
binary). Every side-panel conversation then runs as a supervised session:

- It starts on the profile the rules pick (priorities, thresholds, OpenRouter last) and shows in
  `sessionhopper status`, the menu-bar app and the log, with live usage.
- When a turn hits a usage limit, the conversation moves to the next profile and the same message runs
  again there; the panel just shows the answer.
- At a turn end (or while idle) it moves like a terminal session: "move without asking", a better
  priority freeing up, or `sessionhopper switch` / the app's Move. `sessionhopper hold` works too.
- A move restarts Claude Code behind the panel: background tasks still running in that conversation
  stop with it.
- A conversation is open in one place at a time: a second panel or a terminal on the same one is refused. Runs with `--no-session-persistence` save nothing and may overlap.

## Servers, bots and Linux

`sessionhopper run` is for callers that run one non-interactive turn at a time (`claude -p`), such as a
chat bot under systemd. It picks the profile, runs the turn, and when the turn fails on a usage limit it
runs the same turn again on the next profile: Claude profiles in order, OpenRouter last.

```bash
# instead of: claude -p --session-id <uuid> --model opus < prompt.txt
sessionhopper run -- -p --session-id <uuid> --model opus --permission-mode bypassPermissions < prompt.txt
sessionhopper run -- -p --resume <uuid> --model opus --permission-mode bypassPermissions < prompt.txt
```

- Everything after `--` goes to `claude` unchanged. Output is what `claude` would print for your
  `--output-format` (text, json or stream-json); the exit code is `claude`'s.
- stdin goes to `claude` as it arrives, so a `--input-format stream-json` caller may keep the pipe open.
  One turn per call: a retry sends everything written to stdin since the start, so send one user message
  per `run`.
- Usage comes from `claude`'s own `rate_limit_event` output (it runs with `--output-format
  stream-json` and translates back), so `status` shows real numbers without a status line.
- A retry of a `--session-id` turn continues the same conversation with `--resume`. Every profile must
  share one `projects/` folder (`profiles add` does this; `doctor` checks).
- **Exit 75** means no profile can take the turn right now; stderr names the first reset.
- **Several Claude accounts on a server.** Claude Code ranks `CLAUDE_CODE_OAUTH_TOKEN` above the login in
  a profile's folder, so a token in the service's environment would run every profile on one account.
  `sessionhopper` keeps that token for the first Claude profile only and never gives it to OpenRouter.
  Give each other profile its own `claude setup-token` with `sessionhopper login <name> --token`
  (or `sessionhopper profiles key <name> < file`, or log it in inside its folder); `doctor` shows which one each profile uses.
- **Notify on a switch:** `sessionhopper config on-switch "<command>"` runs the command, not waited for,
  on every move, limit stop and park, with `SESSIONHOPPER_EVENT`, `SESSIONHOPPER_FROM`, `SESSIONHOPPER_TO`,
  `SESSIONHOPPER_REASON`, `SESSIONHOPPER_DETAIL` and `SESSIONHOPPER_SESSION` set. `_FROM`/`_TO` are profile
  names; `SESSIONHOPPER_FROM_LABEL`/`SESSIONHOPPER_TO_LABEL` carry the label you gave it. `off` removes it.
- **Run a command on wake (Mac):** `sessionhopper config on-wake "<command>"` makes the menu-bar app run
  the command, not waited for, 10 seconds after the Mac wakes from sleep, with `SESSIONHOPPER_EVENT=wake`.
  For example, tell your agents to resume their work. It runs with a minimal login environment (`HOME`,
  `USER`, `LOGNAME`, `SHELL`, `TMPDIR`, `PATH`, `LANG`, `SSH_AUTH_SOCK`), not your shell's and not the one
  the app was opened from: use full paths (`/opt/homebrew/bin/…`) or set `PATH` in the command. `off` removes it.
- On Linux a killed `sessionhopper` (a caller's timeout) takes the running `claude` with it.

**Linux install** (x86_64, glibc 2.35 or newer, e.g. Ubuntu 22.04+ or Debian 12+; the Swift runtime is built in):

```bash
curl -LO https://github.com/roypadina/AgentsSessionHopper/releases/latest/download/sessionhopper-linux-x86_64.tar.gz
tar -xzf sessionhopper-linux-x86_64.tar.gz
install -Dm755 sessionhopper-linux-x86_64/sessionhopper ~/.local/bin/sessionhopper
sessionhopper profiles import && sessionhopper doctor
```

State lives in `${XDG_STATE_HOME:-~/.local/state}/agents-session-hopper/`. A systemd service needs no
change other than calling `sessionhopper run --` where it called `claude`; give it the OpenRouter key
with `LoadCredential=openrouter:/path/to/key` (the credential name is the profile name).

## Shared MCP logins (opt-in)

Each profile normally keeps its own MCP logins (Atlassian, Slack, Notion, Figma, …), so every MCP server
has to be logged in once per profile. Profiles that run on a `claude setup-token` can share one store instead:

```bash
sessionhopper login work --token          # makes a setup-token in a throwaway folder; paste it (several lines are fine)
sessionhopper login work2 --token
sessionhopper mcp share on work work2     # log in to each MCP server once (/mcp), it works on both
sessionhopper mcp status                  # which profiles share, which MCP servers the store holds (names only)
```

- Each profile stays on its own Claude account: the account comes only from its token. Claude Code keeps
  account and MCP logins in one secure-storage object; the shared profiles point it at one folder
  (`~/.claude-mcp-store`, change with `mcp store <dir>`) through `CLAUDE_SECURESTORAGE_CONFIG_DIR`. That variable
  is undocumented, so `doctor` checks your `claude` still knows it.
- `/login` and `/logout` are turned off in those sessions (`/logout` would delete everyone's MCP logins), and
  `claude auth login|logout` / `setup-token` are refused there. A guard runs before each launch and at session
  start and end. It removes any account login it can and saves the MCP logins in a private file on Linux
  or in the Keychain on macOS.
- A deleted store stays deleted until you run `sessionhopper mcp restore` or sign in again. The next sign-in
  replaces the backup. A new store folder starts empty. Use `sessionhopper mcp clear` to delete both the
  store and its backup. Restart open sessions to drop any logins
  they still hold, also the ones that were open while you updated from 1.34.0 or older.
- On a Mac, the backup holds up to about 4 KB of sign-ins (often 2 to 4 servers). With more sign-ins
  there is no backup. If the store is deleted in that case, sign in again.
- A profile without a token keeps its own MCP logins, even with sharing on. A token profile loses claude.ai
  connectors and Remote Control, so keep a profile that needs those on its normal login and out of sharing.
- Sessions with a non-empty `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, or `ANTHROPIC_BASE_URL` keep their own MCP logins.
- `login --token` asks you to sign in in a **private browser window**: a window already signed in to another
  account makes a token that works but bills that account. It then compares usage and reset times with your
  other profiles and warns if two look like the same account (Claude Code shows no email for a token login).

## Warm-up (opt-in, experimental)

Off by default. Claude's 5-hour window starts with the first message you send after the last one ended. With
warm-up on, AgentsSessionHopper sends one tiny message (`claude -p` on Haiku, no tools, no MCP, no hooks, no
saved transcript, the same probe as the usage refresh) for a Claude account whose window has ended, so the
next window starts before you do. A window's start is rounded down to 10 minutes: a ping at 07:41 opens
07:40–12:40. A ping inside an open window does not move it. Never on API-key or gateway profiles.

- **When it sends.** A planned start: shortly before the time you usually start (learned per weekday from your
  first prompt after a 3-hour quiet gap, minus a lead of 2 hours; or a fixed time you set). And a reset-follow:
  while you are working, right after a window ends, if a new window would not still be open at the next planned
  start. Both only when the weekly window is under the profile's park threshold, no 5-hour window is open, no
  session on that profile is busy, a weekly sample exists, and the daily cap (4 by default, 6 at most) is not
  reached. A ping that runs on extra usage pauses warm-up on that profile. Two planned
  sends in a row with no prompt in between (a vacation) pause the planned ones until you prompt again.
- **Setup.** Settings → Warm-up, or `sessionhopper warmup on [<profile>]`. Use `warmup set dry-run on` to preview:
  the log says "preview: would send" and nothing is sent. `sessionhopper warmup status` shows each profile's plan
  and why it is not sending. `warmup now <profile>` sends one by hand; it is refused while the 5-hour window is
  open, the profile is paused, auto-paused or off for a while, its weekly window is at the park threshold, or it is
  on extra usage.
- **When it helps.** Your work starts when the window of a busy account is about to run out and the next one
  would otherwise begin only when you do.
- **When it cannot help.** An account held back by its weekly limit. A sleeping Mac (the app keeps the Mac awake
  up to 30 minutes before a due send, but not with the lid closed and it never wakes it; Linux and servers:
  `sessionhopper warmup tick` from cron). Team and Enterprise accounts (no 5-hour window reported; warm-up turns
  itself off for them for 24 hours).
- **It does not raise any limit.** Each window keeps the same allowance; warm-up only moves where windows start.
- **Terms.** Anthropic's Consumer Terms forbid automated access except with an API key or where Anthropic
  explicitly permits it. Claude Code's headless mode is Anthropic's own automation path, and signed in with a
  plan `claude -p` still draws from your subscription limits (Anthropic's planned split of `claude -p` from plan
  limits is paused, not cancelled; if it resumes, this mechanism ends). Plan limits assume ordinary individual use, and nothing
  from Anthropic speaks to warm-up pings. Timing the window is a purpose they have not endorsed. The chance of
  action is low and the cost would be high (an account). That is why it is off by default and labelled
  experimental. Your account, your call.
- **Privacy.** While warm-up is on, ASH keeps the time of each day's first prompt (after a 3-hour gap, 90 days),
  never the prompt text, folder or session id. `sessionhopper warmup forget` deletes them. Nothing leaves your Mac
  except the ping itself (the daily usage report holds only warm-up on/off and a send count). Full reference: [wiki: Warm-up](https://github.com/roypadina/AgentsSessionHopper/wiki/Warm-up).

<div align="center">
<img src="docs/screenshots/settings-warmup.png" alt="Settings, Warm-up page: the switch, when to send (smart or fixed, lead, scheduled job), per-account Default/On/Off with status, and safety limits" width="520">
</div>

### Cloud backup: a scheduled job on the account

A scheduled job in claude.ai runs on Anthropic's side, so it fires even when your Mac is asleep. One per account.
It is unverified that a scheduled run opens the 5-hour window; `warmup status` tells you whether the last slot did
("matched", or "window began HH:MM, not at the scheduled time").

**Let ASH create it** (Settings → Warm-up → Create cloud job…, or the CLI):

```bash
sessionhopper warmup cloud create work                     # its warm-up time, else 06:00, every day, delivery both
sessionhopper warmup cloud create work time 05:30 days mon,tue,wed,thu,fri delivery scheduled
sessionhopper warmup cloud list work                       # the stored id and the account's jobs, live
sessionhopper warmup cloud off work                        # disable it, back to local delivery
```

Be aware of how this works:
- ASH runs one `claude -p` on that profile (Sonnet) that calls Claude Code's own `RemoteTrigger` tool, with the
  `schedule` skill to find the account's cloud environment. On an account with none, that skill may create one. Claude Code adds the login itself; ASH reads no token.
  The run skips Claude Code's permission prompt (`--permission-mode bypassPermissions`, for create and off) because `-p` cannot answer one; only those tools exist in that child.
- That tool is **not in Anthropic's public docs** and may change or go away; then create fails and you fall back
  to the manual steps below.
- Each create, list or off costs one small `claude -p` request on that account.
- The job: "reply ok" on Haiku, no repository, no connectors, no tools asked for
  (the server still stores its own default tool list), your local time zone (`CRON_TZ=`).
- **There is no delete.** `cloud off` disables the job; delete it at `claude.ai/code/routines`.
- **`sessionhopper warmup off` (and the Settings switch) does not stop a cloud job.** It keeps firing on claude.ai until
  `warmup cloud off`; `warmup off` reminds you while any profile still has one.
- A profile with a stored job refuses a second create; `--replace` turns the old one off first.
- If a create run ends before its result is read, a job may exist anyway: run `warmup cloud list` before trying again.

**Or create it yourself:**

1. Sign in to that account in claude.ai, or start an interactive `claude` on that profile.
2. Create a scheduled task: the web UI at `claude.ai/code/routines`, or `/schedule` in an interactive Claude Code
   session. A task with no repository, only a schedule, is fine.
3. Prompt: something tiny and self-contained, for example "Reply ok." Pick the smallest model offered.
4. Schedule: at least 1 hour apart; pick your usual start minus about 2 hours. Preset schedules use local time;
   a bare 5-field cron is UTC unless you prefix it with `CRON_TZ=`.
5. Tell ASH the same time: `sessionhopper warmup set <profile> delivery both scheduled-time 06:00`
   (`both` = ASH also sends its own planned ping; whichever lands first opens the window, the other lands inside
   it harmlessly. `scheduled` = ASH sends no planned ping and only keeps its own pings clear of that time.
   Optional: `scheduled-days mon,tue,…`).

Scheduled runs use your subscription usage like any session.

## How it works (and what it never does)

- `sessionhopper` starts the **official, unmodified `claude`** with the profile's configuration folder
  and `--settings` that add a status line and a few hooks for that session only. No settings file is
  written. Claude Code's traffic is never changed, proxied or inspected.
- **Usage** comes from the documented
  [status-line input](https://code.claude.com/docs/en/statusline) (`rate_limits`), and limit stops
  from the documented [`StopFailure` hook](https://code.claude.com/docs/en/hooks) (`error: "rate_limit"`).
  A refresh reads the `rate_limit_event` that `claude -p --output-format stream-json` prints.
- **A move** waits until the turn and any background jobs finish (the hooks and the conversation
  transcript must both agree), background jobs at most 10 minutes; then it restarts `claude --resume <id>` under the next profile. An idle
  session comes back silently; one that was cut off, or that was told to wind down for the move, gets a short continue prompt (the cut-off one can be replaced
  with your own: `sessionhopper config prompt`). Moving needs every profile to share one `projects/` folder, where Claude Code
  keeps conversations. Profiles added by the app do; `doctor` checks.
- **It never reads, copies or sends** your Claude login or Claude Code's Keychain items. Login always
  happens in Claude Code's own flow. The one exception is opt-in [shared MCP logins](#shared-mcp-logins-opt-in):
  there it reads and rewrites the shared store (on macOS a Claude Code Keychain item), removes an account
  login that landed in it, and copies the MCP logins to a local backup
  (on a Mac only up to about 4 KB, see there); nothing is sent anywhere.
  `login --token` takes the token you paste, deletes the throwaway Keychain item Claude Code may leave, and
  sends one tiny request per Claude profile to check the token and the account. The only secrets it handles are ones you give it with `sessionhopper
  profiles key`: an API key (OpenRouter, Anthropic or a gateway), or on a server a `claude setup-token` for a profile. Each is kept in
  its own Keychain item (macOS) or a private file (Linux) and handed only to that profile's `claude` (and, with API-key spend
  turned on, an OpenRouter key also to OpenRouter's own key-usage endpoint). The optional Anthropic Admin key for spend is the one other secret.
  To show which account a profile is, it reads the login email Claude Code keeps in the profile's
  `.claude.json` (`~/.claude.json` for the default profile, `oauthAccount.emailAddress`). That is not a
  credential. It only displays it (menu-bar panel, Settings, and `sessionhopper status` and `profiles list` with
  `--show-private`) and never sends it anywhere itself; remove it before you paste that output publicly.
- **Network use.** The app sends bug reports and feature requests when you submit them, and one anonymous usage report a day in release builds (you can turn it off). The app checks GitHub for releases when you ask it to or enable automatic checks. (The optional skill install runs Claude Code's own `claude plugin install`,
  which downloads it from GitHub.) Alerts you send to ntfy go to the server and topic you set, and only there.
  API-key spend is opt-in too (Settings → General → API-Key Spend): when you turn it on, every 15 minutes the app asks OpenRouter for each OpenRouter profile's spend with that profile's own key, and asks api.anthropic.com for the last 30 days per key with an Anthropic Admin key you give it (kept in its own Keychain item).
  To refresh usage it runs `claude`: one tiny `claude -p` on Haiku per profile, a request to Anthropic on that account that uses a little of its usage and can start an idle account's 5-hour window. It runs by itself for a profile not seen for 6 hours, or when you click Refresh / run `sessionhopper refresh`.
  Local warm-up (opt-in) uses the same probe. Creating, listing or turning off a cloud warm-up job uses Claude Code on that account.
- **It does not raise any account's limits.** With warm-up on (opt-in) it sends one small message so an account's
  5-hour window starts before you do; each window keeps the same allowance. Otherwise each account keeps its own
  and you decide when a conversation continues elsewhere. With session rules you may let an agent use `sessionhopper delegate`:
  the task then runs on another of your accounts and counts against that account's limits.

**Your part:** use it only with accounts that are yours, never shared with anyone. Each account is
subject to Anthropic's Consumer Terms, Usage Policy and Claude Code usage rules, which Anthropic may
change at any time. If you run it for a bot or service, check Anthropic's terms for your use case.

## Privacy

The app uses the network for updates, configured ntfy alerts, optional API-key spend, reports you submit, and anonymous usage data you can turn off (see below). The CLI also sends configured ntfy alerts. Both use Claude Code for usage refresh, login checks, warm-up, cloud jobs and the optional skill install. State lives in `~/Library/Application Support/AgentsSessionHopper/`
(Linux: `~/.local/state/agents-session-hopper/`)
(profile list, last-known usage percentages, the switch log). Preferences are in the defaults domain
`com.padina.agents-session-hopper`. Optional `install-hooks` edits a profile's `settings.json` only when
you run it, keeps a backup, and `uninstall-hooks` restores it.

On the Mac, `notices.jsonl` keeps notification titles and their timeline on this device for 7 days by default.
Change the number of days in Settings › General or clear the history from its window. Profile names are kept as
you wrote them. Folder paths, session IDs, resume commands, login emails and ntfy topics are not kept. Usage alerts keep their reset line. Other alerts
keep a short description of the kind of alert. The history and its retention setting are excluded from usage reports.

### Usage data and bug reports

Release builds of the Mac app only; the CLI and the Linux build never send anything.

**Usage data (on by default).** Once a day the app sends one anonymous report, so I can see which versions and features are used and what to fix next. The report never holds profile names or labels, folders, keys, prompts, commands, ntfy servers or topics, or anything that identifies you. It holds:

- a random ID made on your Mac (not tied to you, your Mac or your Apple ID), the day, the app version and build, the macOS major version (for example 27), Apple Silicon or Intel, and your language;
- how long ago the app was installed, in ranges (0, 1, 2–7, 8–30, 31–90, 91+ days);
- which of my other apps are installed on this Mac: only their names, checked against a fixed list of my apps (for example MeetAlert or PullPing);
- which features are on: booleans, choices and count ranges (0, 1–2, 3–5, 6–10, 11+), such as how many subscription and API-key profiles you have, auto-move, park before paid usage, wait for reset, the pay-per-use rule, default thresholds, move now at the hard limit, extra usage, custom priorities, whether a profile is paused, phone alerts on/off, warm-up on/off, pop-up styles default or custom, whether a continue prompt, session rules, a hand-off or wake command or a shared MCP store is set (just yes or no, never the text), the menu-bar mode, a keyboard shortcut set, and open at login; also Idle Guard and its idle time, the weekly hold (off, default or changed, per profile or not), per-profile thresholds and extra-usage priority set, the warm-up choices (mode, planned start, follow resets, preview, keep awake, limits default or changed, per-profile or cloud), alert rules counted, the pop-up style per alert kind, profile labels set, shared MCP or plugins, which API-key kinds you have, hold every session, how many menu-bar profiles you chose, grouped alerts, move notifications and spend display ([the full list](Sources/AgentsSessionHopper/UsageSettings.swift), `UsageSettings.snapshot`);
- how the app was installed (Homebrew, downloaded into Applications, or elsewhere; found from Homebrew's folder names and links, no file is read) and its update settings (when to tell you about versions, automatic checks on or off, automatic install on or off, and whether you skipped a version);
- counts since the last report: launches, launches after a run that did not quit normally (a crash, force quit or power loss), Settings, the Guide and What's New opened by you, moves that kept a conversation going, warm-up sends, Move All and pauses, pop-ups shown, and which button you chose on the feedback and Ko-fi cards.

The complete list of fields is one function: `UsageData.report` in [UsageData.swift](Sources/AgentsSessionHopper/UsageData.swift). The report goes through a small relay I run on Cloudflare, which stores it and forwards it to [TelemetryDeck](https://telemetrydeck.com) (EU-hosted, built for privacy). Neither stores your IP address. The first report waits at least 24 hours after you install or update to a version that has the switch.

**Turn it off:** The Welcome window, Settings → General → Usage Data, or `defaults write com.padina.agents-session-hopper usageDataEnabled -bool false`. Off deletes the random ID and any counts not yet sent, and nothing more is sent.

**Bug reports and feature requests** you send from the app go through the same relay (which stores them too) and become public GitHub issues. They hold what you type, how many seconds the form was open (an anti-spam check) and, ticked by default (untick to leave them out), the app and Mac details shown under the checkbox: app and macOS version, Apple Silicon or Intel, how many subscription and pay-per-use profiles you have, and whether auto-move, phone alerts and warm-up are on. The event log is never attached. Source builds (without the release relay) open GitHub in your browser instead and send nothing.

## Updating

In Settings → About → Updates, choose when a pop-up tells you about a new version: **When it is out**, **Once a week** or **Never**. A new version always shows in Settings and the menu. Turn off **Check for new versions every day** to stop the checks. Check for Updates… is also available in the About window. When an update is ready, choose Install Update from the menu to read what changed and install it. An in-app update needs no `xattr`
step. Homebrew users can also run `brew upgrade --cask agents-session-hopper`. The CLI updates with the app. Running terminal sessions keep the version they started with until their next start; to have them switch in place, start them with `SESSIONHOPPER_LIVE_UPDATE=1` (opt-in, 1.32.0 and later): after an update a running session moves to the new version within about a minute, without restarting the conversation or Claude Code.

## Build from source

Requires Xcode or the Xcode command line tools (Swift 6).

```bash
git clone https://github.com/roypadina/AgentsSessionHopper.git
cd AgentsSessionHopper
swift test                        # unit + integration tests (fake `claude`, no real sessions)
Scripts/qa.sh fast                # switch QA suite: unit + integration, summary by scenario ID (docs/qa/switch-test-plan.md)
Scripts/package_app.sh            # dist/AgentsSessionHopper.app, CLI in Contents/Helpers/
Scripts/package_linux.sh          # dist/sessionhopper-linux-x86_64.tar.gz, built in Docker (swift:6.4-jammy)
```

**Testing.** `Scripts/qa.sh fast` runs the whole unit and integration suite against a fake `claude` and prints a summary per
scenario ID (PASS, XFAIL for a known open bug, XPASS when one got fixed, FAIL); it also checks that every scenario in
[docs/qa/switch-test-plan.md](docs/qa/switch-test-plan.md) has a test. `Scripts/qa.sh full` adds the slow tests (run it before a
release); `ASH_QA_LIVE=1 Scripts/qa.sh live -- <dir> <dir>` is the opt-in tier with the real `claude` (spends real usage).

On Linux itself: `swift test` and `swift build -c release --static-swift-stdlib --product sessionhopper`.

Live tests with the real `claude` (a few cents of usage; temp state, your own config untouched). Usage is
mocked with `SESSIONHOPPER_MOCK_LIMITS=<dir>` (`<dir>/<profile>.limits.json` overrides what sessions
report), so every hand-off can be forced:

```bash
swift build
Scripts/live/run-swaps.sh ~/.claude ~/.claude-work [--openrouter-key-file F]          # `run`, headless
Scripts/live/interactive-swaps.py ~/.claude ~/.claude-work [--openrouter-key-file F]  # a real TUI session
```

See [CONTRIBUTING.md](CONTRIBUTING.md).

## Uninstall

```bash
sessionhopper uninstall-hooks --profile <name>   # only if you ran install-hooks
brew uninstall --zap --cask agents-session-hopper
```

Your Claude Code profiles and conversations are untouched. If you saved an Anthropic Admin key for API-key
spend, remove it in Settings first, or afterwards: `security delete-generic-password -s agents-session-hopper-anthropic-admin -a admin`.

## Companion app

[Agents Monitor](https://github.com/roypadina/AgentsMonitor) watches usage limits for Claude Code and
Codex accounts from the menu bar. The two apps are independent.

## Feature requests and contributions

The quickest way is from the app: **Report a Bug…** or **Request a Feature…** in the AgentsSessionHopper menu. No GitHub account needed; your report becomes a public GitHub issue, so leave out anything private.

Or on GitHub: have an idea for AgentsSessionHopper? [Request a feature](https://github.com/roypadina/AgentsSessionHopper/issues/new?template=feature_request.yml) and say what you're trying to do; that matters more than the exact feature. Found a bug? [Report it](https://github.com/roypadina/AgentsSessionHopper/issues/new?template=bug_report.yml).

Code is welcome too: small, focused pull requests, and an issue first for anything bigger. See [CONTRIBUTING.md](CONTRIBUTING.md).

Tipped on [Ko-fi](https://ko-fi.com/roypadina)? Add your Ko-fi name to the request and it goes to the front of my queue. It's a thank-you, not a purchase: no promise on what ships or when.

## More Mac apps by Roy

Free, open-source Mac menu-bar apps and terminal tools, all on one site: **[apps.roypadina.synology.me](https://apps.roypadina.synology.me/)**.

- [Agents Monitor](https://apps.roypadina.synology.me/apps/agents-monitor/) — See your Claude Code and Codex usage limits before you hit them.
- [agentctl](https://apps.roypadina.synology.me/apps/agentctl/) — Find and resume any Claude Code or Codex session from one terminal menu.
- [claude-jam](https://apps.roypadina.synology.me/apps/claude-jam/) — Share one real Claude Code session with other humans.
- [Agent Reminders](https://apps.roypadina.synology.me/apps/agent-reminders/) — Reminders that bring your agent sessions back (beta).

## Support

If this app saves you time, a coffee keeps the next one coming:

[![Support me on Ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/roypadina)

Once in a while, AgentsSessionHopper asks too. A small receipt card shows up about 10 seconds after you close the menu-bar window, only within 12 hours after a hop kept a conversation going and when nothing needs you: no profile in use is on pace to reach the suggest threshold within the hour, and nothing was logged in the last 2 minutes. It only appears after more than 10 hops (about 3 weeks), and at most 3 times a year. "Ask me in 2 weeks" snoozes it, and "Nope, don't ask again" keeps it away until the next major version, and for at least 90 days. If an AgentsSessionHopper window opens or a session hits a limit while the card is still open, it closes and counts as a snooze; one left unanswered for 5 minutes, or when you step away, fades and counts as a snooze too. It never shows next to a limit or an error, never takes keyboard focus, and its counts stay on your Mac.

## License

MIT © Roy Padina
