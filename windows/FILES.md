# Files that several processes share

State folder: `%LOCALAPPDATA%\AgentsSessionHopper` (`SESSIONHOPPER_STATE_DIR` overrides it). Users of it: one supervisor per session, the hooks and
the status line of every session (one process per call), the command line, the app.

**For all of them**
- Written with `Replace` (new file, then an atomic rename) unless the table says append. A reader never sees half a file.
- Opened so that others may read, write, rename and delete meanwhile.
- Busy is not missing, and it has two faces: `IOException` and, at the very moment of a replace, `UnauthorizedAccessException`. Try again for up to 2 seconds, then fail with an error. A hook that fails prints nothing and exits 0.
- A lock is a file of its own that is never renamed or deleted, except `sessions/<id>.lock`. The system frees it when its holder dies. Never hold two,
  except `.limits-<p>.lock` inside `.warmup.lock`, and any of them while `sessions/<id>.lock` is held.

| File | Writes | Reads | How |
|---|---|---|---|
| `config.json` | command line, app | all | Read, change, replace. The last writer wins, as on the Mac. One that cannot be decoded is never replaced: `Load` for what the user asked for, `Known` for what already runs |
| `app.json` | app | app | Windows only: the app's own choices (UserDefaults on the Mac). Replace |
| `events.jsonl` | all | app, command line | Append. Pruning old lines rewrites it: both take `.events.lock` |
| `alerts.jsonl`, `alerts-memory.json` | supervisor, hooks, app | app | Under the lock Swift uses in `Alerts.locked` |
| `profiles/<p>.limits.json`, `<p>.seen.json` | status line, refresh, warm-up, `run` | all | Read, change and replace under `.limits-<p>.lock` |
| `profiles/<p>.models.json`, `.extra-spent`, `.signed-out`, `.statusline.json` | one step each | all | Replace or remove, no lock |
| `warmup.json` | app, `warmup tick`, `warmup now` | app, command line | Under `.warmup.lock`, not waiting: busy means another one is at it |
| `warmup-starts.jsonl` | hooks | warm-up | Append |
| `activity`, `guard-last` | hooks, supervisor | warm-up, supervisor | Only the change time counts |
| `hold-all`, `sessions/<id>.hold` | command line, app, launch | supervisor | There or not there |
| `sessions/<id>.lock` | supervisor, panel | supervisor, panel | The right to run that conversation, and to remove the files of that session. Taken before anything is started. After `/clear` and `/resume` the one of the new conversation is held too. Its holder removes it once it has let go; Windows refuses that when somebody else has got it meanwhile |
| `sessions/<id>.json` | supervisor, panel | all | Replace. `pid` with `pidStart` say who; a dead one's files are cleaned by the next start of that session. `resume` is the conversation it is on now |
| `sessions/<id>.busy .jobs .crons .interrupted .limited .login-failed .started .leaving` | hooks | supervisor | The order of the hook's writes matters (`busy` goes last on a stop) |
| `sessions/<id>.current` | hooks | all | Which conversation, when it is not `<id>`. Written under `.conversation.lock`, after another look at the token |
| `sessions/<id>.launch` | supervisor | hooks | A hook with another token than this one changes nothing. Written under `.conversation.lock` |
| `sessions/<id>.pending`, `.ctl` | command line, app, supervisor | supervisor | The supervisor takes it with `Take` to `<id>.taken`, then looks at what it really took. Another one than it decided on goes back, unless a newer one is there. A cancel and `hold on` take it to `<id>.cancelled`: only one gets it |
| `sessions/<id>.suggest .suggest-shown .warned` | supervisor, hooks, app | hooks, app | Replace or remove |
| `sessions/<id>.guard` | supervisor, hooks, command line | all | Read, change and replace under the lock Swift uses in `GuardStore` |
| `sessions/<id>.wake`, `.woke`, `.waiter` | supervisor, waiter | waiter, supervisor | The waiter takes `wake` with `Take` to `woke`: only one can |
| `sessions/<id>.settings.json` | supervisor | Claude Code | Windows only: what the Mac passes on the command line |
| `secrets/<name>` | command line, app | all | Encrypted for this user |
| `shell-setup.json` | command line, app | command line, app | Windows only: PATH and the shells' files as they were before the setup. Written before anything is changed, removed when all is back. Under `.shell-setup.lock` |
