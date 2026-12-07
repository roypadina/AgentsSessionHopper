# Warm-up (opt-in, experimental)

Off by default. Claude's 5-hour window starts with the first message you send after the last window ended.
With warm-up on, AgentsSessionHopper sends one tiny message for a Claude account whose window has ended, so the
next window starts before you do.

## What it sends

One `claude -p` on that profile, the same probe as the usage refresh: Haiku, no tools, no MCP, no settings or
hooks, no saved transcript, stdin `reply ok`. Never on API-key or gateway profiles.

A window's start is rounded down to 10 minutes: a ping at 07:41 opens 07:40–12:40. A ping inside an open window
does not move it.

## The rule

A send happens only when every guard passes:

- warm-up is on for the profile, and the profile is not paused
- the weekly window is under the profile's park threshold, and a weekly sample exists (a new profile gets one from
  the usage refresh; an expired one counts as 0%, the weekly window has reset)
- no 5-hour window is open. A status-line sample with no 5-hour window counts as unknown, for at most 5 hours
  after that sample
- no busy session on that profile
- fewer than the max sends in the last 24 hours (default 4, hard cap 6). A failed send counts when its reply
  carried a 5-hour reset (it reached Anthropic)
- no back-off after a failure (5, then 15, then 60 minutes)
- the profile is logged in (not logged in: off for 6 hours)
- the reply holds a 5-hour window (Team and Enterprise do not: off for 24 hours)

Two triggers:

1. **Planned start.** Between the planned send time P and the usual start plus 1 hour (usual start = P + lead),
   once per slot.
2. **Reset-follow.** A session is busy, or a prompt came in the last 2 hours, and a new window would not still be
   open at the next planned slot.

**Vacation.** Two planned sends on different days with no prompt since the earlier one pause the planned sends
until your next prompt.

**Self-check.** If a later session sample (at least 10 minutes after a verified send, before that window's end)
shows a different reset twice, warm-up pauses that profile by itself. `sessionhopper warmup on <profile>` clears
it. A reply that shows extra usage in use (`isUsingOverage`, or overage allowed while the plan's status is not)
is never a start: warm-up logs it and pauses that profile the same way.

**Send now.** `sessionhopper warmup now <profile>` sends one ping by hand. It is refused while the profile's
5-hour window is open, the profile is paused or auto-paused, its weekly window is at or over the park threshold,
it is off for a while (not logged in, no 5-hour window), it runs on extra usage, or 6 sends went out in the last 24 hours.

## Modes

| Mode | Planned send time |
|---|---|
| `smart` (default) | The learned start for that weekday minus the lead (default 2 hours, 30–270 minutes). |
| `fixed` | `time` on `days`. |

Smart learns from the first prompt after a 3-hour quiet gap. A day runs 04:00–04:00, and a start counts when it
falls between 04:00 and 14:00. Per weekday it looks at the last 6 dates of that weekday since warm-up began:

- under 3 dates: learning. It uses `time` if you set one, else sends nothing planned
- at least max(2, half of the dates) with a start: learned (the median)
- otherwise: "usually off" that weekday

## Delivery

Per profile, with a global default:

| Delivery | What happens |
|---|---|
| `local` (default) | ASH sends. |
| `scheduled` | You made a scheduled job in claude.ai for that account. ASH sends no planned ping and only keeps its own pings clear of that time. Set `scheduledTime` (HH:MM) and optionally `scheduledDays`. |
| `both` | ASH sends its planned ping and the job runs too. Whichever lands first opens the window; the other lands inside it harmlessly. |

`followResetsWhenScheduled` (default on) decides whether local reset-follow pings still happen in `scheduled`
mode.

For `scheduled` and `both`, `warmup status` shows whether the last scheduled slot started a window: "matched"
(the window start is within 10 minutes of it), "window began HH:MM, not at the scheduled time", or "not seen
yet". ASH does not create the scheduled job.

## Cloud backup: a scheduled job on the account

A scheduled job runs on Anthropic's side, so it fires when your Mac sleeps. Create one per account. It is
unverified that a scheduled run opens the 5-hour window: watch `warmup status`.

1. Sign in to that account in claude.ai, or start an interactive `claude` on that profile.
2. Create the task in the web UI at `claude.ai/code/routines`, or run `/schedule` in an interactive Claude Code
   session. A task with no repository, only a schedule, is fine.
3. Prompt: tiny and self-contained, for example "Reply ok." Choose the smallest model offered.
4. Schedule: the minimum interval is 1 hour. Preset schedules use local time. A bare 5-field cron is UTC unless
   you prefix it with `CRON_TZ=`. Pick your usual start minus about 2 hours.
5. Set the same time in ASH, one job per account:

```bash
sessionhopper warmup set work delivery both scheduled-time 06:00
sessionhopper warmup set work scheduled-days mon,tue,wed,thu,fri   # optional
```

Scheduled runs draw from your subscription usage like any session.

## The Mac app, sleep, Linux

- The app checks every 60 seconds, at start and 15 seconds after wake. A planned send missed in sleep goes out on
  wake while its interval lasts.
- It keeps the Mac from idle sleep (not lid close) up to 30 minutes before a due send (`keepAwake`, default on).
  It never schedules a wake.
- The 6-hour automatic usage refresh is gated: for a warm-up profile whose window is not open, it skips the probe
  while a new window would still be open at the next planned slot. Manual Refresh is unchanged.

On Linux and servers run `sessionhopper warmup tick` every 5 minutes.

```cron
*/5 * * * * sessionhopper warmup tick
```

```ini
# ~/.config/systemd/user/sessionhopper-warmup.service
[Service]
Type=oneshot
ExecStart=/usr/local/bin/sessionhopper warmup tick

# ~/.config/systemd/user/sessionhopper-warmup.timer
[Timer]
OnBootSec=2min
OnUnitActiveSec=5min
[Install]
WantedBy=timers.target
```

Enable with `systemctl --user enable --now sessionhopper-warmup.timer`. Adjust the path to `sessionhopper`.

## Settings, CLI, config

Settings → Warm-up: the switch; When (planned start delivery, smart or fixed, lead, fallback time, learned list,
scheduled job time and days, reset-follow); Accounts (Default, On or Off per Claude account, with status); Safety
(max per day, preview only, keep awake). Every command is in the [CLI reference](CLI-reference).

`config.json` takes an optional object; the same object inside a profile overrides it field by field:

```json
"warmup": {"enabled": false, "mode": "smart", "time": "08:00", "days": [2,3,4,5,6], "leadMinutes": 120,
           "followResets": true, "maxPerDay": 4, "dryRun": false, "keepAwake": true,
           "delivery": "local", "scheduledTime": "06:00", "scheduledDays": [2,3,4,5,6],
           "followResetsWhenScheduled": true}
```

All fields are optional; `days` counts 1 = Sunday.

## Log and alerts

Each send is an event of type `warmup` in the switch log (Settings → Log, `sessionhopper log`). Trigger is
`planned`, `reset`, `manual` or `self-check`; the detail is the result ("started the window until 12:40",
"already open until 09:00", a refusal, "preview: would send"). The alert kind `warmup` (off by default) fires for
a send that started a window and for a self-pause: `sessionhopper alerts set <profile|all> warmup mac on`.
`sessionhopper doctor` prints one line per warm-up profile with its plan.

## Files

In the state folder, recorded only while warm-up is on:

| Path | What |
|---|---|
| `warmup.json` | sends, back-off and pauses per profile |
| `warmup-starts.jsonl` | one `{"t": epoch}` per day's first prompt after a 3-hour gap, kept 90 days |
| `activity` | empty file; its modification time is the last prompt |

No prompt text, folder or session id is stored. `sessionhopper warmup forget` deletes the learned starts. Nothing
leaves your Mac except the ping itself.

## Terms

Anthropic's Consumer Terms forbid automated access except with an API key or where Anthropic explicitly permits
it. Claude Code's headless mode is Anthropic's own automation path, and signed in with a plan `claude -p` still
draws from subscription limits (Anthropic's planned split of `claude -p` from plan limits is paused, not
cancelled; if it resumes, this mechanism ends). Plan limits assume ordinary individual use. Nothing from
Anthropic speaks to warm-up pings, and timing the window is not a purpose they endorse. The chance of action is
low and the cost would be high, which is why warm-up is off by default and labelled experimental. See
[Privacy and terms](Privacy-and-terms).

## Troubleshooting

Warm-up cannot help an account held back by its weekly limit, or a Mac that sleeps through the send time. For a
send that did not happen, see [Warm-up sent nothing](Troubleshooting#warm-up-sent-nothing).
