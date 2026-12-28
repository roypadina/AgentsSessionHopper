# Troubleshooting

Start with:

```bash
sessionhopper doctor
```

| Symptom | Fix |
|---|---|
| "cannot be opened" / the CLI is killed on first run | `xattr -dr com.apple.quarantine /Applications/AgentsSessionHopper.app` |
| The menu-bar icon is missing | A full menu bar can hide it. Open AgentsSessionHopper again from Applications or Raycast: Settings appears. |
| `sessionhopper` processes use gigabytes of memory (Activity Monitor) | Versions before 1.31.0 grew for as long as a session ran. Update, then restart each running session (`/exit`, then resume it): a running session keeps the version it started with. `sessionhopper doctor` lists the sessions that hold too much, each with its resume command. |
| `claude not found` | Install Claude Code; the app also looks in `~/.local/bin`, `/opt/homebrew/bin`, `/usr/local/bin`. |
| A profile asks to log in again after import | For `~/.claude`, leave `CLAUDE_CONFIG_DIR` unset (`sessionhopper profiles export-config-dir default off`), or turn it on if you always launched it with the variable set. |
| "projects/ not shared by: X" | Sessions cannot move to or from X. Move X's `projects/` contents into the shared folder `doctor` names, then replace X's folder with a link to it. Close sessions first. |
| Usage shows "–" | The profile has had no session since launch, or the plan has no usage windows (only Pro and Max report them). |
| No suggestion appears | Another profile must be under the threshold; a held session is never moved; check `sessionhopper status`. |
| "No conversation found with session ID" after a move | The profiles do not share `projects/`; see above. |
| "session … is open in another process" | The conversation runs in another terminal or VS Code panel. End it there, or go on there. |
| "config.json cannot be read" | The file has a mistake at the place the message names. Correct it, or rename it to start with new settings; nothing is saved until then. |
| A queued move never happens | Run `sessionhopper status`: it shows what the move waits on. A turn that is still running holds it; so do background jobs, for 10 minutes at most. `sessionhopper switch --now` moves at once. |
| `status` says a session is stalled | After a move, Claude Code did not start (45 s) or did not take the continue prompt (90 s). One that did not start is started once more by itself, which gets past a one-time notice such as "Claude in Chrome". Still stalled: look at its terminal, it may wait for an answer (for example whether to trust the folder), or exit it and run `sessionhopper --resume <id>`. The event log has a `stalled` event for each try. |
| My status line disappeared | Run `sessionhopper doctor`; if you used `install-hooks`, `uninstall-hooks --profile X` restores it. |
| Hooks do nothing | Managed settings with `disableAllHooks` or `allowManagedHooksOnly` turn them off; the app cannot work there. |
| A moved session shows "This session belongs to another account" and does nothing | Recent Claude Code versions (seen from 2.1.339) ask before a conversation continues on another `/login` account. AgentsSessionHopper 1.25.2+ turns that question off for every `claude` it starts; a session started before the update keeps asking on every move until you exit it and run `sessionhopper --resume <id>`. On screen now: pick **Exit Claude Code** and resume it with `sessionhopper --resume <id>`, rather than `Copy to <account> and continue`, which makes a copy with a new id. |

## Warm-up sent nothing

Run `sessionhopper warmup status`: it names the reason per profile.

- off: warm-up is off for the profile (`warmup on <profile>`), or paused (self-check, or you paused the profile).
- weekly limit: the weekly window is at or over the profile's park threshold.
- no weekly usage sample yet: run `sessionhopper refresh`, or wait for the usage refresh.
- auto-paused: a later session showed another 5-hour window twice, or a ping ran on extra usage (`warmup on <profile>`).
- window open, or unknown: a 5-hour window is open, or a recent sample had none (unknown holds for up to 5 hours).
- busy session on that profile.
- cap: max sends per 24 hours reached.
- back-off after a failure (5, 15, then 60 minutes), not logged in (off 6 hours), or no 5-hour window in the reply
  (Team or Enterprise, off 24 hours).
- Mac asleep: the app cannot send in sleep. A missed planned send goes out on wake while its interval lasts.
- preview: `dry-run` is on; the log says "preview: would send".
- learning: smart mode has under 3 learned days for that weekday and no fallback `time`.

More in [Warm-up](Warm-up).
