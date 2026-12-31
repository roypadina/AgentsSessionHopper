# Changelog

All notable changes to AgentsSessionHopper are documented here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.36.0] - 2026-12-31

### Added
- Choose when a pop-up tells you about a new version: when it is out, once a week or never. The menu and Settings always show it, with the changes of every version you missed.
- Drag alert pop-ups to move them, or snooze an alert for 15 minutes, an hour, or four hours.
- See a summary in What’s New after catching up on two or more releases.

## [1.35.0] - 2026-12-30

### Added
- The Welcome window includes the switch to share anonymous usage data.
- Settings › Profiles and `sessionhopper profiles export` can save a Claude profile list for another computer. File import previews the changes, lets you opt in to settings and paid extra usage, and offers Undo Import. `profiles import --dry-run` says when the file asks for paid extra usage, also with `--json`. Sign-ins, keys, and history stay on the original computer.
- `sessionhopper profiles key <name> --remove` removes a default stored key or token for a name that is no longer in the profile list and has no running session.

### Fixed
- A bug report or feature request you have typed but not sent is back when you open the window again after a quit, an update or a crash. It is kept only on this Mac.
- `status --json` shows only the start of the ntfy topic, as `alerts status` does. The field stays; the whole topic is in Settings › Alerts.
- The menu-bar window cuts a long profile name only when its row has no free room, and then in the middle.

## [1.34.2] - 2026-12-29

### Fixed
- The text about network use was incomplete: Settings › Alerts called ntfy alerts the only requests besides the update check. Settings, Setup, the help and the wiki now name everything the app and the command use the network for.
- When the settings file cannot be read, the app says so at once, and sends no usage data until it can.
- Quitting, updating or logging out waits up to 30 seconds for a cloud job change or a skill installation to finish. If a result is not known by then, the log says what to check.
- A choice in the app keeps what a cloud job or the command saved a moment before.
- A move at the end of a turn no longer waits for a slow check of the shared MCP logins.
- Installing or removing the hooks keeps your own hooks and status line, also when two profiles share one folder.
- Runs started from an open terminal session use the intended Claude sign-in after a profile is removed.
- Warm-up keeps a `CLAUDE_CODE_OAUTH_TOKEN` from your shell with its profile when you reorder the profiles.
- `alerts status` shows only the start of the ntfy topic.

## [1.34.1] - 2026-12-29

### Changed
- Shared MCP logins you deleted stay deleted. `sessionhopper mcp restore` puts them back from the backup, `sessionhopper mcp clear` deletes them and the backup. Restart sessions that were open during the update.

### Fixed
- Programs that start Claude Code with `--no-session-persistence` can overlap two runs of the same conversation again. Nothing of such a run is saved, so the second one is no longer refused.
- A run on a Claude profile started inside an API-key session uses that profile's account, not the API key. A run that names the API-key profile stays on the key.
- Shared MCP logins: a session with an `ANTHROPIC_*` key or address of its own keeps its own logins, the store folder is checked before every use, and an open session stays on its store until it moves or is started again.
- `sessionhopper mcp store <dir>`: a new folder starts empty, and each folder has its own backup. A profile's folder can no longer be picked.
- Shared MCP logins are handled more carefully on a Mac. Only up to about 4 KB of them (often 2 to 4 servers) can be backed up; `sessionhopper mcp status` says when there is no backup.
- A `CLAUDE_CODE_OAUTH_TOKEN` from your shell stays with its profile when you reorder the profiles.
- `sessionhopper login --token` checks the new token alone, and a new API-key profile starts without an earlier profile's setup-token.
- The guide, Welcome, Setup and README now say that the VS Code side panel moves by itself at a limit, without asking.

## [1.34.0] - 2026-12-28

### Changed
- A usage alert's second line now says when the limit starts again, for example "Starts again at 05:00, in about 2 hours", instead of repeating its title. Phone (ntfy) messages say the same.

### Fixed
- One conversation can no longer be opened twice at the same moment, in a terminal or a VS Code panel: the second start is refused and takes nothing from the first.
- After `/resume` inside Claude Code, a move goes on with the conversation you are in, not the one you left. The same after a `/clear` that could not be noted.
- A session never moves to a profile that does not share its history, where it would have started empty. `switch` to one is refused and says why.
- Your first prompt is not sent again after a move when options follow it on the command line.
- VS Code panel: after a limit the turn is really done again on the next account instead of the panel staying silent. A forked conversation moves as itself, a turn Claude Code started by itself is not cut, and a second message sent during a turn is not lost.
- Sharing a profile's history that was cut off (crash, power cut, quit) is finished the next time, so no conversation stays hidden in the backup folder. Of two copies of a conversation, the longer one that continues it wins.
- A `config.json` that cannot be read is no longer replaced by the next change: nothing is saved over it, the message names the place in the file, and running sessions keep the settings they had.
- `hold on` also stops a move or a park the app queued in the same moment, and "Cancelled" is only said when the move really did not begin.
- A new Claude profile no longer runs on the key or token an earlier profile of the same name left behind, and settings copied into it come without the other profile's usage hooks.
- The ntfy access token is only sent to the server it was stored for. Another server needs its own token.
- A damaged move request no longer blocks automatic moves, and a clock that is set back no longer holds a move.
- A conversation whose first message has a big picture is listed again, control characters in titles are not run by the terminal, and one damaged line no longer hides the whole log.
- Pop-ups can be read in full: a row of several alerts wraps instead of being cut at one line, an opened row shows its text once with no empty space under it, the arrow shows only when there is more to see, and long profile names, session titles and messages wrap in single pop-ups too.
- An idle session that redraws its status line no longer puts old usage numbers over newer ones, which made a full account look free and moved sessions there and back (#88, thanks @Dor-Sarel). After a limit reset on the account's page, the lower number still comes through.
- A move that was queued automatically is checked again when it is about to run, and dropped if the account has filled up meanwhile. Moves you ask for always run.
- A session that hits its limit while a move is queued now logs the limit, and an automatic move picks the account again instead of using the old choice.

## [1.33.0] - 2026-12-27

### Changed
- **A new look**, shared with the author's other menu-bar apps, in light and dark: a card for each profile, a ring of their states in the header, and each alert of a group on its own card. Pop-ups keep their shapes and sizes; Island is now a small tab in the same colours instead of black.
- Settings has its pages in a sidebar, with long explanations folded behind More. Setup and the Add a profile sheet match.

### Fixed
- With no room on any account, a long reset time could push an account's name out of the Handoff list.
- The Guide and What's New windows use the app's own colours.

## [1.32.7] - 2026-12-25

### Fixed
- A Claude Code plugin that keeps a monitor running for the whole session no longer holds every move: that monitor starts again by itself in the moved session, so it does not count as background work. A monitor the agent started itself still does.

## [1.32.6] - 2026-12-23

### Fixed
- After an account move, a session no longer hangs on a one-time Claude Code notice that waits for a key, such as "Claude in Chrome" (shown the first time a profile logged in with `/login` runs with `--chrome`). If Claude Code has not started 45 seconds after a move, the session is started once more on the same profile with the same continue prompt, and the notice does not come back. Before, this was only logged as `stalled`. A screen that comes back at every start still waits for you and shows as stalled in `sessionhopper status`.

## [1.32.5] - 2026-12-22

### Fixed
- A session you hold on a paused API-key profile (paused to keep other sessions off it) is no longer asked to move. The card said the profile "is near its usage limit (100%)", although an API key has no plan limit.
- The move question and the move alert for a paused profile now say "is paused" instead of "is near its usage limit (100%)".
- If AgentsSessionHopper quits or your Mac shuts down while the Ko-fi card is open, the card waits two weeks before it can come back. It could return after the next move to another profile.

## [1.32.4] - 2026-12-22

### Changed
- Usage data (when on) also says how the app was installed (Homebrew or download), Sparkle's update settings, launches and whether the last run quit normally, how often Settings, the Guide and What's New are opened, and more of your settings as on/off, choices or counts (never profile names, folders, keys or commands). README › Privacy lists every field.

### Fixed
- Usage data reported the menu-bar mode as "default" when none was saved; it now reports what the menu shows.
- The support card's warm-up line fits on its receipt. It was too wide, so the receipt spilled past both sides of the card.

## [1.32.3] - 2026-12-17

### Fixed
- A profile that is not logged in is never picked any more. A new profile added without logging in has no usage yet, and "usage unknown" counted as room: with every other profile full, new sessions started there and only showed Claude Code's login screen. Now a start, an account move, `sessionhopper run`, `delegate` and the VS Code panel check the login first, skip a profile that is not logged in, and remember it until it is (a login made anywhere counts at the next launch). The first Claude profile in the list is the exception: it may run on a `CLAUDE_CODE_OAUTH_TOKEN` from the environment, which other callers cannot see, so it is checked at each start and move but never remembered or shown as not logged in.
- Starting on a profile you named (`-P`, `--only`, `--hold`, or `run`/`delegate -P`) that is not logged in now stops at once with `<profile>: not logged in (sessionhopper login <profile>)` instead of opening a session that never starts.
- `sessionhopper status`, `sessionhopper profiles list`, `status --json` (`signedOut`) and the menu-bar window show a profile that is not logged in as "not logged in".
- The support card no longer counts a profile that is not logged in as room or as a profile in rotation.

## [1.32.2] - 2026-12-15

### Changed
- What's New now ends with a "Fixes in this update" page that lists the bug fixes of each release, starting with the fixes from 1.32.1.

## [1.32.1] - 2026-12-15

### Fixed
- An account move now resumes a session in the folder it was started in, never in a sub-folder the agent `cd`-ed into. A session resumed by a version before 1.31.1 could be left running in such a sub-folder and reopened there at every move, without the tools and plugins that load only in the start folder. With live update on, such a session goes back to its start folder at its next move; otherwise at its next restart.
- `sessionhopper --resume` also finds the start folder when every line of the conversation was written after a `cd` into a sub-folder (for example a `/compact` there). Before, it reopened in that sub-folder.

## [1.32.0] - 2026-12-14

### Added
- Live update (opt-in, start a session with `SESSIONHOPPER_LIVE_UPDATE=1`): when AgentsSessionHopper is updated (Sparkle, Homebrew or a new Linux tarball), a running session switches to the new version in place within about a minute. The conversation and the running Claude Code are not restarted, and moves keep working. A session started on an older version still needs one restart to get the feature. An update to a version that cannot take over is left alone; that session keeps running the version it started with.

## [1.31.1] - 2026-12-14

### Fixed
- With `sessionhopper config gateway manual`, a usage limit no longer sends a session to an API-key profile on its own. When the account that hit its limit was the last Claude account left for that session (the others had already stopped it, had its model used up, or are logged out), a terminal session could queue a move to the API-key profile ("move without asking") or offer one, the VS Code panel moved there, and `sessionhopper run` retried there. Now the session stays on its account and shows the limit note; it only moves to, or asks about, a Claude account. Asking for the API-key profile yourself (`-P <profile> --only`, `sessionhopper switch`) still works.
- `sessionhopper --resume` and `--continue`, run in the folder a session was started in, now keep it there, even when the session later `cd`-ed into another folder (for example a repo it worked in before a `/compact`). Before, it reopened in that later folder, without the tools and plugins that load only in the start folder.

## [1.31.0] - 2026-12-14

### Added
- Weekly hold: Settings › Hand-off › Weekly Hold (or `sessionhopper config weekly-block <percent>|off`) holds an account once its weekly usage is at or above the percent. A held account is never picked for a move, a suggestion, a new session or a hop until its weekly window resets, and the account list shows "Held: weekly 92% ≥ 90% · resets Tue 01:06" (also in `sessionhopper status`). Off by default; each account can have its own percent or "never hold" (`sessionhopper profiles weekly-block <name> <percent>|off|default`). A move you choose yourself still goes ahead, with a warning. While every Claude account is held, sessions go to an API-key profile if `sessionhopper config gateway` allows it (`last`, the default, or `order`; never `manual`). The VS Code panel cannot wait for a reset, so when every Claude account is held and no API-key profile takes over, a new panel conversation still starts on the first account.
- Each Claude profile's row in the menu-bar window shows its claude.ai limit resets (Settings › Usage, such as a free Fable reset): how many are left and the first use-by date, with "not usable now" while none of them can be used yet. It reads Agents Monitor's usage check, so it needs an Agents Monitor version that reads them; using one stays in Claude Code (`/limit-reset`).
- While a limit reset can be used now, the profile row adds "Run /limit-reset in Claude Code on this profile". The app never uses a reset itself.
- **A "High memory use" alert, and a memory check in `sessionhopper doctor`.** The `sessionhopper` process behind each terminal session now looks at its own memory once a minute, also while the session is parked. Past 500 MB (a healthy one stays under 50 MB) it shows a "High memory use" pop-up, once, on by default (Settings › Alerts, or `sessionhopper alerts set <profile|all> memory mac off`). `sessionhopper doctor` lists every running session whose process holds too much (VS Code panel sessions too), each with the command that resumes it. The Ko-fi tip card does not show right after this alert.
- When several alerts are stacked in one pop-up, the header has a **Dismiss All** button that clears every alert, and each row has its own X (VoiceOver: "Dismiss" and the alert's title) that works without opening the row. On a move question it does what "Not now" does: it asks again later. Dismissing the last row closes the pop-up.

### Fixed
- **The `sessionhopper` process behind each session no longer grows without limit ([#79](https://github.com/roypadina/AgentsSessionHopper/issues/79)).** It kept in memory everything it looked at while it watched a session: every check for a file that was not there, every read of the conversation's transcript. A quiet session's process grew by about 0.1 GB an hour; one in a long turn, or waiting to move, by 4 to 7 GB an hour. After a day with many sessions open, Activity Monitor showed 2 to 10 GB for each `sessionhopper`. Now it stays near 5 MB however long the session runs. The same fix covers a session parked until a reset, the idle guard's background hook, `sessionhopper run` (a 41 MB stream used to cost 1.6 GB of memory, now 3 MB), the VS Code panel, and `sessionhopper sessions` or `--resume <name>` over many conversations (400 of them: 156 MB, now 6 MB). **A session that is already running keeps the old version until you restart it** (`/exit`, then resume it). Restart every session that was started before the update; `sessionhopper doctor` lists the ones that already hold too much.
- Update windows opened from the menu-bar window (Check for Updates…) now close it right away, like every other window opened from it.
- The menu-bar window now closes itself on any click outside it, when Settings or another window opens, and when you switch to another app.

## [1.30.2] - 2026-12-13

### Added
- Every pop-up now shows the app's icon and name at its top left, so you can tell which app it comes from. The Capsule and Island pop-ups are wider to make room for it.

### Fixed
- A session that ends right after it starts no longer leaves a stray temporary file in the app's sessions folder.

## [1.30.1] - 2026-12-13

### Fixed
- **The menu-bar window no longer opens lower after a card goes away.** On macOS 27 the window grew when a move question (or another card) appeared in it, but never shrank when the card left, so the list sat in the middle of a taller window with an empty gap under the menu bar. The window now shrinks back to its content and keeps hanging from the icon. Earlier fixes only kept the window's top edge in place, which was never what moved.
- **Every row in the menu-bar window is readable.** The window is 13 points wider, so "7d 100%" no longer shows as "7d 10…" and a longer account name such as "second-team" fits.
- **Report a Bug… and Request a Feature… send from inside the app again, and the anonymous daily usage data is back.** The 1.30.0 build was made without its report address, so reports opened GitHub in the browser instead.
- **The Ko-fi tip card closes when a call starts.** It already never showed during a call; now one already on screen fades away within 15 seconds of the mic turning on (it asks again later).
- **VoiceOver reads the tip card's count with its date** ("… hops since" and the date), as the card shows it.

### Removed
- **The old code that held the menu-bar window's top edge in place.** Its logs showed it never moved the window; the gap came from the height, which the fix above now corrects.

## [1.30.0] - 2026-12-12

### Added
- **Idle guard: a session that goes quiet with its request unfinished is woken.** When an interactive session sits idle for 20 minutes (Settings → General → Idle Guard, or `sessionhopper config guard-idle <min>`, 2 to 240 minutes) and the agent has not said it is finished or waiting for you, the guard sends it a short automatic message: carry on if work is left, run `guard done` if not, and if it asked you a question, do not act on it and run `guard wait`. The first check comes after the idle time plus up to a quarter of it (at most 2 minutes), so many sessions do not fire at once. It checks at most three times per request, with different wording each time, then stops and shows a "session may be stuck" alert (on Claude Code older than 2.1.345: one relaunch check, no alert). Each check costs one turn. On Claude Code 2.1.345 or newer the check goes through a background hook, so your unsent text and any `/loop` stay untouched; on older versions it restarts Claude Code on the same account instead (an unsent draft is lost). It never runs while a turn, a background job or a scheduled task is going, while a move is queued, on a held or paused profile, at or over your suggest threshold, on extra usage or on an API-key profile, after a limit stop, or after you stopped a turn with Esc. It only starts counting on a new request from you, not on scheduled-task fires or background reports (a message from another session re-arms it).
- **`sessionhopper guard done|wait|on|off|status`.** The agent runs `guard done "<what>"` when all work is finished and `guard wait "<what you need>"` when it waits for you; either silences the guard until your next request. `guard off` / `guard on` switch it for one session, `guard status [--json]` shows it, and `status` now shows `guard: done (…)` per session (`status --json`: `guardState`). `config guard on|off` switches it (on by default): turning it off and the idle time apply at once, turning it on applies from a session's next start or move. `config guard-idle <min>` takes 2 to 240.
- **A "Session may be stuck" alert** (kind `guard`, Mac pop-up on by default) when the guard gave up after three checks.

### Changed
- The daily usage report also says which of my other apps are installed on the same Mac (app names from a fixed list, nothing else), so I can see which apps are used together.

### Fixed
- **The menu-bar window stays under the menu bar when a card goes away.** It keeps the top edge it opened with on every resize; before, it could be left lower on screen after a card was dismissed.
- **The Ko-fi card stays away while a session may be stuck**, and a move that ends with the work finished counts as a conversation kept going.
- **A move question that is no longer true is taken back.** A suggestion to move (near the limit, paused, or back up to a better profile) used to stay on screen after the numbers changed, for example after the profile it points to filled up. The engine now withdraws it as soon as it no longer applies, and replaces it when another profile fits better. A "Not now" still holds while the same question applies. Questions about a limit or login stop are left alone.
- **Going back up no longer reads like a usage warning.** When a session runs on pay-per-use, extra usage or a fallback account and a better profile has room again, the question now says "<profile> has room again. Continue this conversation on <profile> instead of <current> (pay per use)?" instead of "<current> is near its usage limit (0%)". It is only asked while that profile has room under its suggest threshold.
- **An idle session moved to another account now gets its scheduled tasks back.** Before, a move of a session that was not busy dropped a self-paced `/loop` and wakeups, and the session never woke again. If it had scheduled tasks, it now gets one short prompt to re-create the missing ones, on every move (not only after a park).

## [1.29.0] - 2026-12-12

### Added
- **Report a Bug…** and **Request a Feature…** in the menu (right-click the icon, or the ⋯ menu): write it in the app and it becomes a GitHub issue, no GitHub account needed. You choose whether to include the app and Mac details (versions, how many profiles, auto-move, phone alerts and warm-up on/off).
- Now and then, after a move kept a conversation going and the panel closes, a small card asks whether anything is broken or missing. "Don't Ask Again" stops it for good.
- Anonymous usage data, sent once a day (app and macOS version, which features are on, counts such as moves and pop-ups shown). Turn it off in Settings → General → Usage Data. Details in the README.

### Changed
- After you send a bug report, the Ko-fi card waits until the next version or 30 days.
- Tipped on Ko-fi? Add your Ko-fi name to a feature request and it goes to the front of the queue.

## [1.28.0] - 2026-12-11

### Fixed
- **The Ko-fi card no longer shows right after a move that stalled or failed.** A move counts as kept going only once the new Claude Code has run for 100 s without stalling, a fallback after a crashed relaunch never brings the card, and the card waits while any session is stalled.
- **A status line command that exits without reading its input no longer kills `sessionhopper statusline`.** Writing the input to a command that had already exited raised SIGPIPE and ended the whole process (the status line vanished for that tick). The write now just fails quietly.
- **A session that was stopped for a while now gets its self-paced loops and wakeups back when it continues.** After a park (waiting for a usage reset or a pause) Claude Code did not restore a self-paced `/loop` or wakeups, and the session came back idle. If the session had scheduled tasks, it now gets one short prompt to re-create the missing ones. Known issue: an idle session moved to another account still loses them.
- **`switch` to a logged-out account is refused up front.** The move used to end the running Claude Code first and only then find the new account not logged in. Now `sessionhopper switch <profile>` says "not logged in" at once and the session keeps running. A login check that takes over 15 seconds is no longer read as logged out.
- **`switch --now` right after Esc no longer tells the agent to redo the step you stopped.** The session still counted the stopped turn as running, so the move cut it and the new Claude Code was asked to redo it. A turn you ended with Esc is now treated as finished.
- **Closing the terminal during an account move now ends the session.** A SIGTERM or SIGHUP that arrived while the move checked the new account's login was lost: the session started on the new account anyway and ignored your control commands. The signal is now passed on to the new Claude Code, or the move stops.
- **A switch or cancel sent while a move is under way now does what it says.** A `switch` sent while the old Claude Code was still shutting down was dropped, and a `switch --cancel` in that window said "Cancelled" while the move still happened. Once a move has started, `switch --cancel` now says there is no pending move, and a `switch` sent meanwhile runs after the move.
- **A move whose new Claude Code exits before it starts no longer ends the session.** The session now falls back to the next account with room instead of closing; the failed account is skipped for an hour.
- **A late hook of the old Claude Code no longer blocks the next move.** After a move, a hook that the killed Claude Code still sent (a finished turn, a new prompt, a start) could mark the new launch busy or running a job, so the next queued move waited for nothing. Each launch now carries its own token and hooks from an earlier launch are ignored.
- **Reset times now read "reset at 14:20 (5M)".** Alerts, `sessionhopper status` and the menu-bar rows say "reset at" before the time, followed by how long is left: minutes under 100 (`90M`), else hours (`~3H`).
- **"On paid extra usage" is now said only when your plan is really spent.** The `extra` event and the paid-usage alert fired as soon as an account passed its hard threshold (97% by default), while the session still ran on the plan and nothing was billed. They now fire at 100%; moving off the account near the limit is unchanged.
- **A queued account move is now logged and shows what it waits for.** Queuing or cancelling a move writes a `queued` or `cancelled` event, and `sessionhopper status` (and `status --json`, new keys `pendingSince`, `waitingOn` and `stalledSince`) shows how long the move has waited and whether it waits on the turn or on background work.
- **No more ping-pong after a limit or login stop.** A session that hit a limit the usage sample did not show could bounce straight back to that account, each lap on paid extra usage. That account is now skipped for the session until its next known reset, at most an hour, or until you move there yourself. A session you move to an account by hand now stays there for 10 minutes (before, only below the hard limit, but for the whole launch), unless it hits a limit there or you pause that account.
- **A finished background agent no longer holds a queued account move, and a stuck one holds it for at most 10 minutes.** A move that waited on background jobs could wait for ever. It now ends when Claude Code reports the agent finished, or after 10 minutes, and the continue prompt lists the jobs as of the cut, marked as possibly out of date when they are. A usage-limit or login stop never waits on jobs.
- **After a queued account move, the session now carries on by itself.** The agent is told to wind down and end its turn early, and it used to sit idle after the move; it now gets a short prompt to continue. Subagents no longer use up that notice, so the main agent now hears it.
- **A relaunch that never starts is now reported, and its continue prompt is no longer lost.** If Claude Code did not start (45 s) or did not take the prompt (90 s) after an account move, `sessionhopper status` shows the session as stalled and the event log gets a `stalled` event. The prompt stays owed until a turn starts and is sent again on the next move.
- **Pressing Esc no longer leaves a queued account move waiting.** Claude Code sends no end-of-turn signal when you stop a turn with Esc, so the session stayed "busy" and a queued move waited for the next normal turn. The supervisor now clears the busy flag once the transcript shows a later, finished record (your Esc, or the reply) and the transcript has been quiet for 20 s; a turn that started later is never cut.

## [1.27.0] - 2026-12-10

### Changed
- **Several pop-ups at once now arrive as one group; click a row to open it.** Two or more alerts show as one card under the menu bar: a header ("3 alerts"), a row per alert, newest first, up to 5 rows plus "+N more" (Open Menu Bar Window). Each row shows the alert, the folders and the move (Work → Personal), and keeps its buttons; a row opens in place on a click, and nothing moves when you point at it. At-limit and no-room rows start open. A single pop-up looks and works as before.
- **Settings → Alerts → Alerts in a group**: Click to expand (the default) or Always expanded, with a Preview of three sample alerts.
- News in a group closes by itself only after its row has been on screen for 12 seconds, never while waiting under "+N more", and not while you point at the group.
- A What's New page, "Several alerts arrive as one group", and the Guide's "Alerts as pop-ups" page mentions groups.

### Removed
- The stack of separate pop-ups that pushed each other down when one opened.

## [1.26.1] - 2026-12-10

### Changed
- What's New after updates is always on; the Settings switch is gone.

## [1.26.0] - 2026-12-09

### Added
- **Pop-up alerts.** Alerts, and the question whether to move a session, now appear as AgentsSessionHopper's own pop-up at the top of the screen instead of macOS notifications. Every button is kept (Move at turn end, Not now, Hold, OK), and so are the per-profile, per-kind on/off settings in Settings → Alerts. VoiceOver announces each one. News (moved, warm-up, test) closes by itself after 12 seconds, unless you point at it or click it.
- **Handoff**, the new default for moves, usage warnings, hit limits and no room. It shows the session, the account it leaves and the account it goes to, each with its usage bar. When no account has room, it shows every account's reset time.
- **Island, Capsule and Hairline**, three smaller styles. Island is a dark tab under the menu bar, Capsule a one-line pill and Hairline a flat card. Island and Capsule open when you point at them or click them. Critical alerts always open fully.
- **Settings → Alerts → Pop-up Style**: choose a style for each case, with a Preview button for each and Restore Defaults. The defaults are Handoff for moves and limits, Island for warm-up and Capsule for paid usage.
- A Guide page, "Alerts as pop-ups", and two What's New pages.

### Changed
- The Ko-fi card no longer shows while an alert pop-up is open, or in the 2 minutes after one opened or closed. A new alert closes an open card.
- The alerts log records where a moved session went, so the Handoff pop-up can draw both accounts.

## [1.25.2] - 2026-12-09

### Fixed
- Moving a session to another account no longer stops at Claude Code's "This session belongs to another account" dialog (recent Claude Code versions, seen from 2.1.339). The session used to wait there, sending nothing, while AgentsSessionHopper reported the move as done. Every `claude` it starts now has `CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG=1`, so the conversation continues in place with the same session id. This holds for profiles signed in with `/login` and for profiles that run on a setup-token. Sessions already running keep the old behaviour until you exit them and start them again (`/exit`, then `sessionhopper -c` or `sessionhopper --resume <id>`).
- If someone picks "Copy to … and continue" in that dialog, AgentsSessionHopper now follows the copy, the same way it follows `/clear`. Before, its next move resumed the original conversation, without anything done after the copy.

## [1.25.1] - 2026-12-09

### Fixed
- Times in warm-up messages and status lines say the weekday only when they fall on another day than the moment they describe, not today's date (the warm-up tests failed on every day but one).

## [1.25.0] - 2026-12-08

### Added
- The AgentsSessionHopper Guide: a short paged tour of the menu-bar window, profiles, starting Claude Code with `sessionhopper`, confirming a move, full plans and extra usage, and moving, holding or pausing by hand. It opens once on a fresh install, after the Welcome window; open it any time with AgentsSessionHopper Guide in the icon's right-click menu, the ⋯ menu, About or Settings → General. Skip closes it on any page.
- What's New after updates: when an update brings new features, a short What's New window shows them, once. A launch at login opens nothing; the right-click menu marks "What's New in AgentsSessionHopper" as New until you open it. Turn it off in Settings → General → Show What's New after updates. The `sessionhopper` command line never opens either.

### Changed
- The Ko-fi card waits while the Guide is open and for a day after the Guide or What's New opened by itself.

## [1.24.0] - 2026-12-07

### Added
- `sessionhopper warmup cloud create|list|off <profile>` and Settings → Warm-up → Create cloud job… / Turn off: ASH creates the claude.ai scheduled job for an account's planned warm-up start. One `claude -p` on that profile calls Claude Code's own `RemoteTrigger` tool (Claude Code adds the login; ASH reads no token). That tool is not in Anthropic's public docs and may change; each call costs one small request on the account; there is no delete (`off` disables the job, delete it on claude.ai). `warmup status` and `--json` show each profile's job id and time. The run skips Claude Code's permission prompt (`--permission-mode bypassPermissions`, for create and off) because `-p` cannot answer one; only those tools exist in that child. `warmup off` does not stop a cloud job (it reminds you); `warmup cloud off` does.

## [1.23.0] - 2026-12-07

### Added
- Warm-up (opt-in, experimental, off by default; [wiki](https://github.com/roypadina/AgentsSessionHopper/wiki/Warm-up)): when a Claude account's 5-hour window has ended, one tiny `claude -p` starts the next window before you do. Smart mode learns your usual start per weekday; fixed mode uses a time you set. Guards: weekly limit and a weekly sample, open window, busy session, daily cap, back-off, vacation pause, and a self-check that pauses a profile whose pings do not start the window or run on extra usage. `warmup now` is refused while the window is open, the profile is paused, weekly-full or off for a while, or it is on extra usage.
- `sessionhopper warmup [status|on|off|default|set|now|tick|forget]`; `tick` is for cron or a systemd timer on Linux and servers.
- Settings → Warm-up tab: switch, planned start, per-account Default/On/Off with status, and safety limits (max per day, preview only, keep awake).
- Delivery modes `local`, `scheduled` and `both`: pair ASH with a claude.ai scheduled job on the account as a cloud backup; `warmup status` shows whether the scheduled slot started a window.
- Alert kind `warmup` (off by default) for a send that started a window and for a self-pause.
- `sessionhopper doctor` prints one line per warm-up profile with its plan. Each send is a `warmup` event in the log.
- The Ko-fi receipt shows "5-hour windows started early since <date>" once warm-up has started a window (it never triggers the card).

### Changed
- The 6-hour automatic usage refresh skips a warm-up profile whose window is not open while a new window would still be open at the next planned slot. Manual Refresh is unchanged.
- The Settings window is wider so ten tabs fit.

### Fixed
- The menu-bar panel stays under the menu bar after it gets shorter (for example when you dismiss a move suggestion); before, it could hang lower on the screen until the app was restarted.

## [1.22.2] - 2026-12-06

### Fixed
- The on-wake command no longer inherits the environment of the terminal or agent session the app was opened from (for example `ZMX_SESSION`, `GHOSTEX_*`, `TMUX`), which could make its `ghostex` or `tmux` commands act as that session. It now gets a minimal login environment.

## [1.22.1] - 2026-12-05

### Fixed
- The menu bar icon no longer has a hover tooltip. On macOS 27 a menu-bar tooltip could get stuck and show up later in the middle of the screen, away from the icon. VoiceOver still reads the icon's state.
- The menu-bar window stays attached to the menu bar. When its content got shorter (a suggestion card went away), the window could float well below the bar.

### Changed
- The Ko-fi support card stays away after a session runs on an account's paid extra usage, like after a move onto an API key: no tip ask next to a fresh bill.

## [1.22.0] - 2026-12-04

### Added
- Extra usage per account (Settings → Extra Usage, `sessionhopper profiles extra <name> on|off [--priority n]`): allow or forbid each account's paid extra usage and give it its own priority on the same scale as plans and API keys. Example: plan A → plan B → plan C → extra usage of A → extra usage of B. A session on extra usage stays there until something better has room; a usage-limit stop marks that account's extra usage used up until its plan resets. The Order of Use list shows the result.
- A launch in a terminal when no profile has room shows a menu: wait for the reset (default), start on a chosen profile anyway and hold it there, or quit. Scripts and agents (no terminal, or `SESSIONHOPPER_NO_MENU=1`) keep the old behaviour.
- The `paid` alert also fires when a session (or a `sessionhopper run` turn) goes on with a Claude account's extra usage (once per account until its plan resets).
- `sessionhopper config on-wake "<command>"`: the menu-bar app runs the command, not waited for, 10 seconds after the Mac wakes from sleep, with `SESSIONHOPPER_EVENT=wake` (for example to tell your agents to resume their work). `off` removes it.

### Changed
- One card in the menu-bar window per account and question, and at most one notification per account, however many sessions ask it ("Continue these 8 conversations on personal?"); the card's buttons answer for all of them. A question that went away can notify again when it comes back.
- Settings: new Extra Usage and Prompts tabs; Hand-off keeps moving, holding and the thresholds (global and per account). The global "Park before paid usage" switch left the window: each account's extra-usage choice replaces it (`config park` still sets the default for accounts that never chose).

## [1.21.0] - 2026-12-03

### Added
- `sessionhopper --hold <profile>` (with `--resume <id>` or a new session): starts on that profile even when it is full or paused, and holds the session there: no park, no automatic move. Past the plan limit Claude Code may bill extra usage if the account allows it.
- A parked session prints the matching `--hold` command, to force it onto its profile instead of waiting.

## [1.20.1] - 2026-12-03

### Changed
- API-key profile rows in the menu-bar window: the full profile name (no empty usage bar beside it), a dollar icon instead of the dashed "no usage" circle, and the spend amount where Claude profiles show their usage, with its period ("last 30 days", "this month · $x today") underneath. VoiceOver reads the spend instead of "usage unknown".
- The Ko-fi card's "since" date shows the year when it is from an earlier year.

## [1.20.0] - 2026-12-03

### Added
- API-key spend in the menu-bar window, next to "Pay per use" (opt-in: Settings → General → API-Key Spend). OpenRouter profiles show today and this month (UTC), read with the profile's own key. Anthropic API profiles show the last 30 days: actual cost up to yesterday 00:00 UTC plus an estimate for yesterday and today from token counts; this needs an Anthropic Admin key of the key's organization, kept in the Keychain. Checked every 15 minutes and on Refresh.

### Changed
- The Ko-fi card's "Profiles in rotation" counts your Claude accounts only, not API-key profiles, and the card is not offered right after an API-key profile spent more.

## [1.19.0] - 2026-11-26

### Added
- A `paid` alert when a session moves onto a pay-per-use (API key) profile, also when you moved it yourself (an automatic move there gives this alert instead of `switch`). A Mac notification by default; `sessionhopper alerts set <api-key profile> paid ntfy on` sends it to ntfy too. Sessions moving there together give one alert, then it stays quiet for 10 minutes. Settings → Alerts and `sessionhopper alerts` show the `paid` row on API-key profiles only.
- The `on-switch` command also gets `SESSIONHOPPER_FROM_LABEL` and `SESSIONHOPPER_TO_LABEL`, the profile labels you see; `SESSIONHOPPER_FROM`/`_TO` stay the profile names.

### Changed
- `sessionhopper profiles` and `status` show a labelled profile as `label (name: x)`, so the name you type in commands is not mistaken for its kind.

## [1.18.2] - 2026-11-24

### Fixed
- A `SESSIONHOPPER_CLAUDE_BIN` that points to a file that is gone no longer stops every session from starting. A long-running app that starts terminals (a terminal server, tmux) can keep an old value after you removed it from your shell setup; sessionhopper now prints one warning line and uses the normal `claude` instead. It still fails when no `claude` can be found at all.
- `sessionhopper doctor` warns about such a value and, on Linux, names the parent process that still carries it (for example the terminal server), so you know what to restart.

## [1.18.1] - 2026-11-24

### Fixed
- Sessions started through the `sessionhopper-shim` link (cmux, Ghostex, JetBrains) ran the real `claude` for every hook and every status line refresh: each one was a paid `claude -p` run with its own transcript, and the hooks timed out after 10 s. The hooks, status line, `$SESSIONHOPPER_BIN` and alerts now name the `sessionhopper` binary behind the link, and a shim called as `hook`, `statusline` or `alerts deliver` answers itself, so the hooks and status line of sessions started before this update stop calling `claude` without a restart. Restart those sessions to fix `$SESSIONHOPPER_BIN` (used by `sessionhopper` commands the agent runs) as well.

## [1.18.0] - 2026-11-23

### Added
- One plugin set for all your profiles: `sessionhopper profiles share-plugins <name...>|--all` points a profile at the first profile's plugins folder through Claude Code's documented `CLAUDE_CODE_PLUGIN_CACHE_DIR` (written into that profile's `settings.json`, so a `claude` started without sessionhopper uses it too). Installs, versions, marketplaces and their cache exist once, so they cannot drift. Each launch makes the profile's plugin on/off list equal to the first profile's (a plugin turned on elsewhere and installed is added there first). Turn plugins on or off on the first profile or with `sessionhopper plugins enable|disable`: a change made on a sharing profile is changed back at its next launch (the sync names each key it changes). The base stays the profile the others point at, also after you reorder profiles. `share-plugins` reformats the profile's `settings.json` and keeps a copy of it in sessionhopper's `backups` folder first. `unshare-plugins` undoes it; the profile's own plugins folder is left untouched.
- `sessionhopper plugins <claude plugin args>` (e.g. `plugins update --all`, `plugins install x@m`) runs once on the first profile under a lock, then syncs the on/off lists; `plugins status` and `plugins sync`; `doctor` checks the setup.

## [1.17.1] - 2026-11-23

### Fixed
- `sessionhopper login <profile> --token` and `sessionhopper login <profile>` no longer hang with a blank screen: Claude Code's sign-in screen now runs in the terminal's foreground process group, where it can take over the terminal.

## [1.17.0] - 2026-11-23

### Added
- Pause a profile: for 30 minutes, 1 or 4 hours, until its 5-hour or weekly reset, or until you resume it (right-click a profile row, the ⋯ menu, the right-click menu, or `sessionhopper profiles pause <name> <30m|2h|1d|forever|5h-reset|weekly-reset>` / `profiles unpause <name>`). A paused profile counts as full: nothing starts or moves there, and its sessions move off at their turn end (asked, or by themselves with "Move without asking"); they park only when no other profile has room.
- Move one profile's sessions in one click: each profile's sessions menu starts with "Move All N To".
- Session rules (Settings → Hand-off, `sessionhopper config rules --file F`): your own instructions, given to every session at its start.
- `sessionhopper delegate [--model M] "<task>"`: hands one self-contained `claude -p` task to another of your accounts that still has that model and prints the answer (for example a Fable task while this account's Fable or Opus limit is spent). It counts against that account's own limits. Profiles where that model is spent, and pay-per-use profiles unless named with `-P`, are skipped.
- Session names (`/rename`, else Claude Code's own title) next to their ids in the sessions menu and in `sessionhopper status`.

### Fixed
- A limit that covers one model only (Claude Code's `seven_day_opus`, `seven_day_sonnet`, …) no longer marks the whole profile full in `run`; only that model is skipped there until its reset.

## [1.16.0] - 2026-11-22

### Added
- Shared MCP logins (opt-in): `sessionhopper mcp share on <profile...>` lets profiles that run on a setup-token share one MCP login store, so each MCP server (Atlassian, Slack, Notion, …) is logged in once for all of them while each profile stays on its own Claude account. `/login` and `/logout` are off in those sessions; a guard keeps the store free of account logins and restores the MCP logins after a logout. `mcp status` and `doctor` show what is shared (names only). Linux and macOS.
- `sessionhopper login <profile> --token`: makes a `claude setup-token` in a throwaway folder, takes a paste that spans several lines, checks the token works before storing it, and warns when it looks like another profile's account.
- Alerts on your Mac and through ntfy (Settings → Alerts, `sessionhopper alerts`): sessions moved off a profile (and where to), no profile has room, usage warning and usage critical. Each kind is on or off per profile and per channel; usage alerts can wait for a session here on that profile. Many sessions moving at once give one alert, and a profile stays quiet until it frees up. The old per-park notification is now the "No profile has room" alert (on by default). ntfy: `alerts ntfy <server> [<topic>]` (topic also on stdin), `alerts ntfy token|fallback < file`, `alerts ntfy off` (forgets both); each send is a line in `ntfy.log` in the state folder.
- Thresholds per profile: a profile can have its own suggest and park percentages (Settings → Hand-off → Per Profile, `sessionhopper profiles thresholds <name> <suggest> <park> | default`). Moves away from it, parking, alerts and whether it has room as a target all use them.
- Move All Sessions To: every live session moves to one profile at its turn end (⋯ menu, right-click menu, `sessionhopper switch <profile> --all`).
- Settings → General → Menu Bar: show the fullest profile in use, every profile in use, the profiles you pick, or nothing next to the icon.
- `--resume` accepts a unique start of a session id (4 or more characters).

### Fixed
- `sessionhopper profiles key` joins a setup-token the terminal wrapped over several lines instead of rejecting it, and for a Claude profile checks that it is a setup-token.
- A `sessionhopper` started inside another profile's token session no longer hands that profile's token to the first profile.

## [1.15.1] - 2026-11-22

### Fixed
- `sessionhopper run` no longer hangs when the caller keeps stdin open, such as a `--input-format stream-json` caller that writes its message and keeps the pipe open for control messages. `run` used to read stdin to the end before it started `claude`; it now passes the input to `claude` as it arrives and keeps a copy, so a retry on the next profile after a usage limit gets the same input again. A turn that fails on a limit, credits or login now closes that `claude`'s input, so it ends and the retry starts without waiting for the caller. `run` stays one turn per call: a retry sends everything the caller wrote since the start.

## [1.15.0] - 2026-11-22

### Added
- Anthropic API key profiles (`sessionhopper profiles add <name> --anthropic`, or Settings → Profiles → + → Anthropic API key): the same `claude`, billed to a Claude Console API key, used like an OpenRouter profile when no Claude account has room (#43).
- Profiles for any Anthropic-compatible gateway (`--gateway <url>`, or Other gateway in the app), for example LiteLLM in front of an OpenAI key (#43).
- "Your credit balance is too low" (Anthropic) and `insufficient_quota` (OpenAI behind a gateway) count as an out-of-credit key, like OpenRouter's 402.

### Changed
- The Ko-fi card no longer follows a move onto a pay-per-use profile and never shows while a session runs on one. Its title now says since when hops are counted, and the receipt row reads "App price".

## [1.14.0] - 2026-11-19

### Changed
- Settings redesign, closer to System Settings. Profiles is a real list: select a row, drag to reorder (the list order is still the fallback order), double-click or press Return to rename in a small sheet, + and − under the list, right-click for Rename, Move Up, Move Down and Remove. Each row shows the display name in bold, the login email, then the profile name and folder.
- Every Settings pane is sized to its content instead of one fixed size, with help text in section footers and titled sections (Suggestions, Paid Usage, Continue Prompt, Keyboard Shortcut, Setup, Command Line).
- The Log pane says "No Hand-offs Yet" when the log is empty.
- Renaming to a name or label another profile already uses now says so instead of silently keeping the field open.

## [1.13.0] - 2026-11-19

### Added
- Rename a profile's display name (Settings → Profiles → Rename, or `sessionhopper profiles label <name> <text>|--clear`). The profile's name, used by aliases and `-P`, never changes. The label shows in the menu-bar window, session menus, notifications, Settings, `profiles list` and `status` (`status --json`: `config.profiles[].label`, when set).
- Settings notes that the profile list order is also the fallback order.

## [1.12.0] - 2026-11-19

### Added
- Each Claude profile now shows its login email (read from Claude Code's `.claude.json` for that profile, `~/.claude.json` for the default one; not a credential): under the name in the menu-bar panel and in Settings, in `sessionhopper profiles list` and `status`, and as `emails` in `status --json`.

## [1.11.3] - 2026-11-15

### Fixed
- No longer takes focus back from another app you clicked into right after opening a window.

## [1.11.2] - 2026-11-15

### Fixed
- On macOS 14 and later, Settings, About, Welcome and Setup windows opened from the menu bar come to the front and stay there, instead of opening behind the app you were using.
- The menu-bar panel now brings AgentsSessionHopper to the front when it opens (click or shortcut), which should stop a menu in the panel from closing on its first click.
- Check for Updates… brings the update window to the front.

## [1.11.1] - 2026-11-14

### Fixed
- In-app updates: 1.11.0 kept the previous build number, so Check for Updates on 1.10.0 said it was up to date. 1.11.1 has a higher build number, so the update is offered again. No other changes.

## [1.11.0] - 2026-11-14

### Added
- Ko-fi support card: after a hop kept a conversation going (still running on the new profile 30 seconds later, or a
  `run` turn served by another profile after a retry), the next time you close the menu-bar window with nothing
  needing you (no suggestion, pending move, parked session or error, the profiles in use under the suggest threshold
  and not on pace to reach it within the hour), a small receipt card may ask for a tip about 10 seconds later, only
  within 12 hours of the hop and never within 2 minutes of a logged event. It waits until 7 days after you install
  or update to this version, and until more than 10 hops (about 3 weeks of normal use) were counted since this
  version. It asks at most 3 times a year and once per hop, only when you used the Mac in the last 10 seconds, and
  never while you are typing, a menu or an AgentsSessionHopper window is open, a mouse button is held down, a usage
  refresh runs, the screen is locked or the microphone is in use; a park, limit stop or failed run since the hop
  cancels it. "Ask me in 2 weeks" snoozes it, a tip keeps it quiet for 180 days, and "Nope, don't ask again" keeps
  it quiet until the next major version, and for at least 90 days. A card still open when an AgentsSessionHopper
  window or update prompt opens, a session parks or hits a limit, or the Mac sleeps or locks, closes and counts as a
  snooze; one left unanswered for 5 minutes, or 2 minutes without input, fades and counts as a snooze too. The card
  never takes keyboard focus, and the same three choices head the right-click menu while it shows, for keyboard and
  VoiceOver users. Hold ⌥ in the right-click menu for "Show Support Prompt Now" to preview it. Its count (hops since
  this version) stays on your Mac, in the app's preferences; nothing is sent.

## [1.10.0] - 2026-11-11

### Added
- Refresh button in the menu-bar window (⌘R) and `sessionhopper refresh [profile...] [--stale]`: fresh usage for every
  Claude profile from one tiny `claude -p` on Haiku per profile (no tools, no MCP, no saved transcript).
- The app refreshes any Claude profile whose usage is over 6 hours old by itself (checked every 10 minutes).

### Fixed
- An idle profile kept usage numbers for days. A limit reset on the account page went unseen, so sessions moved to
  that profile were sent straight back by the old 97% sample.

## [1.9.1] - 2026-11-06

### Fixed
- Task lists move with a session again: `profiles share` (and `profiles add`) also link `tasks/`, where Claude Code
  now keeps them (`todos/` before). `doctor` checks only the folders the first profile has, so it no longer reports
  `todos` as not shared after Claude Code stopped using it.
- `profiles share` no longer says "links elsewhere" for a link to a folder it has just created in the first profile.
- The Linux CLI runs on glibc 2.35 or newer (Ubuntu 22.04+, Debian 12+). 1.8.1 and 1.9.0 needed glibc 2.43 and did
  not start on Ubuntu 24.04.

## [1.9.0] - 2026-11-05

### Added
- **Messaging across accounts**: `sessionhopper profiles share <name>` also links `sessions/`, Claude Code's list of
  running sessions, so `@name`, `/peers` and messages between sessions reach sessions on every account. `doctor`
  shows it per profile. It relies on undocumented Claude Code behaviour.
- **Cancel a pending move**: `sessionhopper switch --cancel [--session <id>]`, and **Cancel Move** in a session's menu.
  It drops a move you confirmed too; before, `hold` dropped only the moves the engine queued.

### Fixed
- `profiles share` now sees the sessions running on a profile whose `sessions/` folder is a link, and with a
  shared list it counts only that profile's own sessions (from each process's `CLAUDE_CONFIG_DIR`).

## [1.8.1] - 2026-11-04

### Added
- **Check for Updates…** in the menu-bar icon's right-click menu; it reads **Install Update X.Y.Z…** once an update has been found.

### Changed
- Settings → About now matches the About tab in the other apps: app icon, version, a **Check for Updates…** button, and the About, Welcome Guide and Ko-fi buttons.

## [1.8.0] - 2026-11-04

### Added
- Updates from inside the app, with your permission. The app asks once, on its second launch, whether to check for updates automatically; with your yes it checks once a day (downloading the release feed from GitHub, which sends nothing about you) and asks before installing a new version. Check by hand with **Check for Updates…** in the About window. Updates are signed and need no `xattr` step. The `sessionhopper` CLI and the Linux build are unchanged and never check.

## [1.7.0] - 2026-11-04

### Added
- A global keyboard shortcut opens the menu-bar window from any app: record it in Settings → General (none by default; no Accessibility permission needed).

### Changed
- The menu-bar window is short again: one row per profile with a usage bar and the one fact that matters next — when it switches at the current pace (and to which profile), when a full profile is free again, or that it is ready. Both windows and the reset time are in the row's tooltip.
- Sessions moved into a menu on their profile's row (each session a submenu with its moves and Hold). The recent hand-offs list is gone from the window; it is in Settings → Log and the new More menu (⋯), which also holds About, Ko-fi and Quit.

### Fixed
- Right-click → Open did nothing on macOS 27; it opens the menu-bar window again.

## [1.6.0] - 2026-11-03

### Added
- Settings → Profiles: add an OpenRouter profile (name, key stored in your Keychain, model names, credit reset), set each profile's priority, and remove a profile from the list (right-click).

### Changed
- Settings → Profiles shows what each row is (folder, or OpenRouter · pay per use), whether its login or key is there, and explains priorities.

## [1.5.0] - 2026-11-03

### Added
- VS Code side panel: set the Claude Code extension's `claudeCode.claudeProcessWrapper` to `sessionhopper` and every panel conversation runs as a supervised session: picked by the same rules, shown in `status` and the app with live usage, and moved like a terminal session. A turn that hits a usage limit runs again on the next profile without the panel noticing; `switch`, `hold`, "move without asking" and priorities apply, also while the conversation is idle.
- Profile priorities: `sessionhopper profiles priority <name> <n>` (lower is preferred; Claude 1, OpenRouter 10 by default). A better priority with room always wins and a session on a worse one moves back up as soon as one frees up; equal priorities never trade places before the current profile reaches its limit (also for `sessionhopper run`, which keeps the profile that served the last turn).

## [1.4.2] - 2026-11-03

### Fixed
- `sessionhopper doctor` no longer warns "no usage sample yet" for an OpenRouter profile, which never reports usage windows; it says when the profile counts as full instead.

## [1.4.1] - 2026-11-03

### Fixed
- `sessionhopper doctor` no longer warns that `CLAUDE_CODE_OAUTH_TOKEN` is used on every profile: since 1.4.0 it goes to the first Claude profile only.

## [1.4.0] - 2026-11-03

### Added
- Several Claude accounts on a server: a profile can hold its own `claude setup-token` (`sessionhopper profiles key <name> < file`; Keychain on macOS, systemd credential or private file on Linux). A `CLAUDE_CODE_OAUTH_TOKEN` in the caller's environment is kept for the first Claude profile only, never given to the others or to an OpenRouter profile. `doctor` says which login each profile uses.
- `sessionhopper config on-switch "<command>"`: a command run on every move, limit stop and park, with `SESSIONHOPPER_EVENT`, `_FROM`, `_TO`, `_REASON`, `_DETAIL` and `_SESSION` set.

### Fixed
- On Linux, a `claude` started by `sessionhopper run` ends when `sessionhopper` is killed (a caller's timeout), instead of running on.
- No colour codes on stderr when it is not a terminal or `NO_COLOR` is set.
- The Linux tarball carries no macOS metadata (GNU tar printed "Ignoring unknown extended header keyword").

## [1.3.0] - 2026-11-03

### Added
- OpenRouter profiles: `sessionhopper profiles add <name> --openrouter [--model alias=name]` runs the same unmodified `claude` against OpenRouter with your own API key. Pay per use, so it is used only when no Claude profile has room; a session on it is offered the way back once one has. Out of credit (402) = full until the next daily (or `--resets weekly|monthly`) reset.
- `sessionhopper profiles key <name>` stores that key: macOS Keychain, or on Linux a private file (or the systemd credential `$CREDENTIALS_DIRECTORY/<name>`). Never on a command line or in `config.json`.
- `sessionhopper run -- <claude -p args>`: one non-interactive turn for bots and services. Picks the profile, records usage from `claude`'s own `rate_limit_event` output, and on a limit failure runs the same turn again on the next profile. Exit 75 when no profile can take it.
- `sessionhopper config gateway last|order|manual`: when OpenRouter profiles are used. Default `last`: Claude subscriptions always first.
- The switch log records which profile served each `run` (`sessionhopper log`).
- Live tests with the real `claude`: `Scripts/live/run-swaps.sh` and `Scripts/live/interactive-swaps.py` move one conversation across every profile, forced by mocked usage (`SESSIONHOPPER_MOCK_LIMITS`).
- Linux x86_64 build of the `sessionhopper` CLI (no menu-bar app): `Scripts/package_linux.sh`, state in `~/.local/state/agents-session-hopper/`. CI builds and tests on Linux too.

## [1.2.1] - 2026-11-03

### Fixed
- `sessionhopper doctor` no longer reports `todos` and `file-history` as "not shared" on profiles where they are correctly linked to the first profile.

### Changed
- README: a short demo of a hand-off at the top, and the app is no longer called beta.

## [1.2.0] - 2026-10-30

### Added
- **A Welcome window on first launch** (and under Settings > About > Welcome Guide…): why the app exists, where
  the icon is, how to start Claude Code with it, and Open at Login. Set Up Profiles… opens the setup window,
  which no longer opens by itself or on every launch.
- Opening AgentsSessionHopper again from Applications or Raycast shows Settings, so a hidden menu-bar icon is
  never a dead end.
- Release Hold in a session's Move… menu (and Hold), the missing undo for the Hold button.
- A real app menu while Settings, About or the setup window is open (Dock icon, Cmd-Tab, Settings… Cmd-,).
- The panel's Settings gear answers to Cmd-, and Settings… in the right-click menu shows it.
- No profiles yet: the panel offers Set Up Profiles… instead of a Terminal command.

### Changed
- Each profile row in the panel has two lines: usage on top, the reset time and sample age below, full width
  instead of cut off. A profile's state is a symbol (ok, near, full, no data), not a color alone.
- With more than 8 live sessions the Sessions list scrolls, so About and Quit stay on screen.
- Open at Login handles the "Allow in Login Items" and "move to Applications" states and follows a change made in
  System Settings.
- The right-click item "Switch log…" is now "Show Hand-off Log"; the panel's Quit reads "Quit AgentsSessionHopper"
  (Cmd-Q), and its About button is just "About". Section titles are no longer in capitals.
- VoiceOver: the menu-bar icon reads the fullest profile's percent and whether a profile is full or a session needs
  you; profile and session rows read as one item each, and a session's menu names its folder.

### Fixed
- A hand-off with no trigger no longer ends in an empty "()" in the recent list.

## [1.1.0] - 2026-10-29

### Added
- **A session summary when a session ends.** After Claude Code's own resume hint, `sessionhopper` prints
  what the session is, not just its id: its name, what it is about, the last three prompts you typed,
  how it ended (last turn finished or cut off, the profile, moves this run), when it started and was last
  used, its folder, the id and the resume command. A parked session shows it too, above the resume lines.

### Fixed
- Sessions whose first prompt comes after large attachments (over 256 KB into the transcript) now show
  in `sessionhopper sessions` and `--resume`'s picker; the first 1 MB is read.

## [1.0.1] - 2026-10-29

### Fixed
- **A session moved (or resumed after a wait) before its first prompt no longer dies.** Claude Code saves a
  conversation only once it has a prompt, so `--resume` failed with "No conversation found". The session now
  starts again under the same id on the new profile.

## [1.0.0] - 2026-10-28

First stable release: out of BETA.

### Removed
- The BETA labels: the version no longer carries "BETA" in the app, the About and setup windows, the
  popover, `sessionhopper --version`, the README and the wiki.

### Added
- **Wait for a reset instead of stopping.** When a park leaves no profile to run on without paid usage,
  the session now waits for the first known usage-window reset (plus a minute, so it never lands before
  the account itself reset) and then carries on by itself. Nothing runs while it waits, so nothing is
  billed. Without "move without asking" it waits for its own profile; a move you confirm meanwhile
  (`sessionhopper switch <profile> --session <id>`, or the app) is taken at once. Ctrl-C stops waiting.
  No reset time known, or `sessionhopper config wait off`: it exits with code 2 as before. The app sends
  one notification per park and shows waiting sessions.
- **How old the usage numbers are, and when they reset**, on every surface: the park list, the "skipped"
  line at start, `sessionhopper status` and the app's profile rows (e.g. `5h 98% · resets 18:00 ·
  sampled 3 h ago`; the age shows once a sample is over 10 minutes old).
- **The limit is named.** A usage-limit stop shows Claude Code's own words for it in the suggestion and
  the notification, so a model's own limit (fixable with `/model`) is told apart from the account window.
- **Login check before a move.** The target profile's login is checked with Claude Code's own
  `claude auth status` (as `doctor` does); a profile that is not logged in is skipped instead of
  landing the session on a login screen.
- `doctor` warns when `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN` or `CLAUDE_CODE_OAUTH_TOKEN` is set
  (sessions bill that key on every profile and report no usage limits, so hand-offs never trigger), and
  when a profile has no usage sample yet (it counts as having room).

### Changed
- A gateway spend limit (`rate_limits.spend_limit`, behind a Claude apps gateway) now counts like a usage
  window: past the park threshold of it is paid usage, so the session parks or moves instead.

## [0.2.1] - 2026-10-27

Still **BETA**.

### Fixed
- **A move onto a profile whose Claude login expired no longer leaves the session dead.** A login error
  at the end of a turn (`authentication_failed`, `oauth_org_not_allowed`, `account_on_hold`) is handled
  like a usage-limit stop: with "move without asking" the session moves on to the next profile and
  resumes with a "login expired" continue prompt; otherwise you are asked, and told to log that profile in.
- **A profile you move a session to yourself is respected**: no threshold suggestion or automatic move
  away from it a moment later. The park threshold still protects against paid usage.
- A turn that ended on an API error counts as finished for a pending move.

## [0.2.0] - 2026-10-25

Still **BETA**.

### Added
- **Setup window** that sets up the whole multi-account setup, one click per step, showing what each
  step changes first: profiles and logins, shared history, the `claude` alias, the shim link for cmux
  and JetBrains, the Claude skill in every profile, and a final check. Run it again from Settings →
  General.
- **Share history for profiles you already had** (`sessionhopper profiles share <name>`): links
  conversation history, todo lists, `/rewind` checkpoints, CLAUDE.md, agents, commands and skills to the
  first profile. Existing folders are moved to a backup and merged (the newer file wins), never deleted;
  refuses while `claude` runs on that profile.
- **`sessionhopper shell install | remove | status`**: one marked `alias claude=… shim` line in your shell's
  startup file (zsh, bash, fish or tcsh), after a backup; a symlinked startup file is edited at its
  target, and your own `claude` alias or function is never overridden. `shell link-shim` creates
  `~/.local/bin/sessionhopper-shim`.
- **`sessionhopper plugin install | status`**: installs the `agents-session-hopper` Claude skill into every
  profile with Claude Code's own `claude plugin install`.
- **Continue prompt editor** in Settings → Hand-off (with Reset to built-in).
- Supervised sessions are told at start that they run under AgentsSessionHopper and on which profile.
- `doctor` shows whether `todos/` and `file-history/` are shared and whether the shell alias is set.

### Changed
- New profiles also share `todos/` and `file-history/` with the first profile.

## [0.1.8] - 2026-10-25

Still **BETA**.

### Fixed
- **A move no longer cuts off a reply that is still being written.** Besides the hooks' turn state, the
  engine now checks that the conversation transcript ends with Claude's reply before ending `claude`.
- **A session that was cut off anyway now always resumes with the continue prompt**, also when the hooks
  missed the turn (the transcript shows a turn that never got its reply).
- `sessionhopper --version` and `-v` print the version instead of starting a session; the version shown
  everywhere now comes from one place.

### Added
- **Your own continue prompt**: `sessionhopper config prompt` shows it, `--file F` sets yours,
  `--reset` restores the built-in one. Placeholders `{reason}` `{jobs}` `{crons}` `{from}` `{to}`.
- The continue prompt lists scheduled tasks (`CronCreate`, `/loop`) that were active and asks the
  agent to re-create only the ones Claude Code did not restore.
- `doctor` warns when Claude Code is older than 2.1.145 and lists `claude` sessions running without
  sessionhopper (they cannot move).

## [0.1.7] - 2026-10-25

Still **BETA**.

### Changed
- Releases are now signed with a stable identity, so permissions survive future updates. After this one update you may need to re-allow notifications once.

## [0.1.6] - 2026-10-24

Still **BETA**.

### Changed
- **Settings window uses the classic macOS preferences toolbar**: an icon and label per tab, the selected tab highlighted, and the window title follows the tab. Replaces the cramped tab strip.

## [0.1.5] - 2026-10-24

Still **BETA**.

### Fixed
- **Settings… and Switch log… now open the Settings window**, from the right-click menu and from the popover's gear button. macOS 14+ ignores the old way of opening it. Switch log… opens on the Log tab.

## [0.1.4] - 2026-10-24

Still **BETA**.

### Added
- **Right-click (or control-click) menu** on the menu-bar icon: Open, Settings…, Switch log…, Request a feature, Contribute, About, Support on Ko-fi, Quit. Left click still opens the popover.

## [0.1.3] - 2026-10-24

Still **BETA**.

### Fixed
- Profile discovery no longer offers other tools' folders such as `~/.claude-swap-backup`: a folder needs a Claude Code marker (`settings.json`, `projects/` or `.claude.json`; `sessions/` alone no longer counts), and names containing `backup`, `swap`, `bak` or `tmp` are skipped.

## [0.1.2] - 2026-10-23

Still **BETA**.

### Added
- **Resume picker.** A bare `--resume` in a terminal shows a numbered list, 10 at a time (`m` for more); pick a number to continue that conversation.
- **Session names** in `sessions` and the picker (the name `/resume` shows), `sessions all`, `--all-dirs` for every folder, and `--sessions [n|all]` as a launch flag.
- **Resume by name:** `--resume "<name>"` finds the conversation with that name, here first, then anywhere.
- **Move now past the park threshold** (`config move-now on`, off by default): with "move without asking" on, a move or park past the park threshold happens at once, even mid-turn, so a long turn cannot run into paid usage. Held sessions are never cut into.
- The start message names the profiles that were passed over and their usage. `--account` works as an alias of `-P`.

### Fixed
- A caller's own `--settings` (cmux passes its hooks this way) is merged into ours instead of being passed as a second flag. Claude Code reads only one `--settings`, so either the usage status line and hooks or cmux's notifications were lost.

## [0.1.1] - 2026-10-23

Still **BETA**.

### Added
- About: request a feature / contribute. Two new buttons in the About window open the feature-request form and CONTRIBUTING.md; Ko-fi supporters' requests go to the front of the queue.

## [0.1.0] - 2026-10-23

First public release, **BETA**: not fully tested; real account hand-offs are new.

### Added

- Menu-bar app: usage per profile, a prompt (and notification with **Move at turn end** / **Not now** /
  **Hold**) when a session should move, live sessions, recent hand-offs.
- Settings: launch at login, notifications, menu-bar %, suggest threshold, opt-in move without asking,
  park before paid usage, profile order, add/import profiles with Claude Code's own login, command-line
  setup, switch log (90 days).
- First-run guide with what the app does and never does.
- `sessionhopper` CLI: supervised sessions (start, resume, continue), confirmed hand-off at turn end,
  `switch`, `hold`, `status`, `profiles`, `login`, `config`, `log`, `doctor`, optional
  `install-hooks` / `uninstall-hooks`, and `shim` for cmux and IDEs.
- Usage from Claude Code's status-line input; limit stops from the `StopFailure` hook. No network
  requests, no credential access.

[Unreleased]: https://github.com/roypadina/AgentsSessionHopper/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/roypadina/AgentsSessionHopper/releases/tag/v0.1.0
