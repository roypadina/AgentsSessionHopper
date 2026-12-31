# Alerts

AgentsSessionHopper can tell you, on your Mac and on your phone, when something happens to your profiles:

| Kind | When |
|---|---|
| `switch` | Sessions left a profile on their own (usage limit, login, threshold) and continue on another one. Names both. |
| `no-room` | No profile has room: a session waits for a reset or stopped. On by default as a Mac pop-up. |
| `usage-warning` | A profile passed the suggest threshold (85% by default). |
| `usage-critical` | A profile passed the park threshold (97% by default). |
| `paid` | A session moved onto a pay-per-use (API key) profile (instead of `switch`), or a session runs on a Claude account's extra usage at 100% (allowed in Settings → Extra Usage; one alert per account until its plan resets). On by default as a Mac pop-up. Set on the API-key profile (`alerts set <api-key profile> paid ntfy on`) or All Profiles. Sessions moving there together give one alert, then 10 minutes of quiet. A session that starts there gives none. |
| `guard` | The idle guard checked a session three times and got no answer: it may be stuck. Mac pop-up on by default. |
| `memory` | A terminal session's `sessionhopper` process holds more than 500 MB (a healthy one stays under 50 MB). Each one looks at its own memory once a minute, also while parked, and says so once. Mac pop-up on by default. `sessionhopper doctor` lists every session that holds too much, VS Code panel sessions too. |
| `warmup` | A warm-up send started a 5-hour window, or warm-up paused a profile after its self-check. Off by default. See [Warm-up](Warm-up). |

A move you asked for yourself (menu, pop-up, `switch`) is not an alert, except `paid`: money is spent either way.

## Where they go

- **Mac**: a pop-up from the menu-bar app (it must be running), in the style chosen for its kind in Settings → Alerts → Pop-up Style.
- **ntfy**: a push to [ntfy](https://ntfy.sh) on ntfy.sh or your own server, sent by `sessionhopper` itself,
  so it works on Linux servers too.

```bash
sessionhopper alerts ntfy https://ntfy.sh < topic.txt  # the topic on stdin (or as a 2nd argument); or your own server
sessionhopper alerts ntfy token < token.txt            # optional access token (Keychain / private file)
sessionhopper alerts ntfy fallback < url.txt           # optional 2nd topic URL, used only when a post fails
sessionhopper alerts test                              # a test alert on every channel set up
sessionhopper alerts ntfy off                          # stop, and forget the token and fallback
```

The token and the fallback URL are kept in the Keychain (macOS) or a private file (Linux). The token is sent only to the
server that was set when you stored it: after a change of the server, store the new one's token. The topic itself
sits in plain `config.json` in the state folder: on ntfy.sh, where the topic name is the only lock, keep that
folder private. Each push holds the alert text (profile names, usage percent), this machine's short host name
and the path of its send log; anyone who knows a public topic can read them. Every send attempt is one line
in `ntfy.log` in the state folder (`topic=primary` or `topic=fallback`, never the topic name).

In the app: Settings → Alerts. It applies as you type; clear the topic to turn ntfy off.

## Pop-up styles (Mac)

Since 1.26.0, Mac alerts and the question whether to move a session are AgentsSessionHopper's own pop-up at the
top of the screen, not macOS notifications. The buttons are the same as in the menu-bar window. News (moved,
warm-up, test) closes by itself after 12 seconds, unless you point at it or click it. VoiceOver announces each one.
Drag a pop-up to move it. **Snooze** sends an alert away for 15 minutes, 1 hour or 4 hours; it comes back if it still applies.

| Style | Looks like | Default for |
|---|---|---|
| Handoff | The session, the account it leaves and the one it goes to, each with its usage bar; with no room, every account's reset time | moved, usage warning or move question, limit hit or login expired, no room |
| Island | A small tab under the menu bar, light or dark like your Mac | warm-up |
| Capsule | A one-line pill | paid usage, session may be stuck, high memory use |
| Hairline | A flat card | — |

Settings → Alerts → Pop-up Style picks a style for each case, with a Preview button and Restore Defaults.
Island and Capsule stay small until you point at or click them; critical alerts always open fully. An alert that
carries no accounts (test, warm-up, paid usage, a usage alert with no move question) shows only its text in Handoff.
The choice is saved as `alertStyles` in `config.json`.

### Several alerts at once (since 1.27.0)

Two or more pop-ups at once arrive as one group: a single card under the menu bar with a header ("3 alerts") and a
card per alert, newest first, up to 5 rows plus "+N more" (Open Menu Bar Window). Each row shows the alert, the
folders and the move (Work → Personal), with the alert's first button on the row and the rest inside it. Click a
row to open it in place; nothing moves when you point at it, and no other window moves. At-limit and no-room rows
start open. Settings → Alerts → Alerts in a group picks Click to expand (default) or Always expanded, and its
Preview shows three sample alerts. News in a group closes by itself 12 seconds after its row is on screen, not
while it waits under "+N more" or while you point at the group. A single pop-up keeps its style and opens on hover
as before. The group setting is kept by the app, not in `config.json`.

The group header has **Dismiss All**, which clears every alert, and each row has an X that closes it without opening
it. On a move question the X does what Not now does: it asks again later. Dismissing the last row closes the pop-up.

## Per profile, per kind, per channel

Every kind is switched on or off for each profile, as a Mac pop-up and as an ntfy push. A box under
**All Profiles** sets it for every profile; a profile's own box overrides it.

```bash
sessionhopper alerts set all switch mac on ntfy on
sessionhopper alerts set work usage-critical ntfy on
sessionhopper alerts set personal all mac off ntfy off
sessionhopper alerts                                   # the table of what goes where
```

**Only with a session here** (`active-only`, on by default) holds usage alerts back while no session on
this Mac runs on that profile. An account you also use somewhere else can fill up without anything here
being affected, and that should not wake you.

## One alert, not twenty

Five sessions on one profile hitting its limit together move one after another. They give **one** alert,
and that profile then stays quiet for moves until its full window resets. "No profile has room" stays
quiet until the first profile frees up. A usage alert comes once per profile, window and level, and after
a critical one the warning does not follow. The memory sits in the state folder under a lock, so every
session, hook and the app share it.

`sessionhopper alerts log` lists what fired and where it went.
