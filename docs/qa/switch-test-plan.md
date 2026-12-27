> **Where this lives.** Tests: `Tests/SessionHopperIntegrationTests` (`Switch*Tests`, harness in `Harness.swift`, helpers in `QACase.swift`) and `Tests/SessionHopperCoreTests`.
> **Runner:** `Scripts/qa.sh fast|full|live` (it scrubs the environment, prints PASS / XFAIL / XPASS / FAIL per scenario ID, and fails on any FAIL or XPASS).
> Slow tests need `ASH_QA_SLOW=1` (`qa.sh full`); parallel workers: `ASH_QA_WORKERS` (default 4). The scenario map is section 7.
> XFAIL = an open bug that still fails as expected; XPASS = it started to pass, so remove its `knownBug` wrapper.
> Release gate: `qa.sh full` green, every P0 GUARD passes, every open P0 XFAIL named in the release notes.
> The plan below was written before the suite existed; where it names other script or variable names, use the ones above.

# AgentsSessionHopper: switch lifecycle QA test plan

## How to run

- `Scripts/qa.sh fast` after every change (unit + integration against the fake `claude`; about 4 minutes with 4 workers; CI sets `ASH_QA_WORKERS=2`).
- `Scripts/qa.sh full` before a release (adds the slow tests, `ASH_QA_SLOW=1`).
- `ASH_QA_LIVE=1 Scripts/qa.sh live -- <profile dir> <profile dir>`: opt-in, spends real usage on the given profiles; runs the scripts in `Scripts/live/`.
- Rule: every new switch bug gets a scenario ID and a test (wrapped in `knownBug` until it is fixed), and a row in section 7. The runner fails on a plan ID with no test (unless `deferred`) and on a test ID that is not in the plan.


- Baseline: worktree `ash` at v1.27.0 (2487a3f). Evidence: field observations and a full read of the engine.
- Purpose: the permanent regression suite for "a session moves to another account and keeps working". Every scenario has an ID. Every new switch bug gets a new ID and a red test before its fix.
- Nothing in this plan was executed. "Today" lines for `XFAIL-C` come from field observation; for `XFAIL-S` they come from reading the code or the Claude Code docs and must be confirmed by the first run.

## 0. How to read this plan

**Scope.** Supervised interactive sessions (`Supervisor.swift`): queue, turn end, hand-off, relaunch, resume. `sessionhopper run` (`OneShot.swift`) and the IDE panel (`PanelWrapper.swift`) have their own move code and their own tests (`RunTests` 10, `PanelTests` 5). They are outside the deep catalogue; section 2.19 lists only the gaps seen while reading.

**Scenario header.** One greppable line:

`#### <ID> | <P0|P1|P2> | <layer> | <status> | <title>`

| Field | Values |
|---|---|
| Layer | `unit` = pure `SessionHopperCore` call, no process. `it` = built CLI against the bash stub `claude` (`Harness.swift`). `it-slow` = same, over 10 s, env-gated. `live` = opt-in, real `claude`, temp state dir. |
| Status | `GUARD` = correct today, must stay. `XFAIL-C` = fails today, bug confirmed by field observation. `XFAIL-S` = expected to fail today, suspected from code or docs. `DECISION` = asserts the recommended default of an open product decision (PD-n, section 4.3); fails today unless the scenario says otherwise. `CONTRACT` = records a Claude Code fact the stub imitates; it tests the stub's honesty, not ASH. |
| Priority | `P0` = reproduces a confirmed incident class or guards a core promise (the move fires, the work resumes, no ping-pong, the session never dies from a move). `P1` = suspected bug with real impact, or an important guard. `P2` = edge. |

**Timing words** (stub tier, `SESSIONHOPPER_POLL=0.05`): tick = 0.05 s. eval = 0.5 s (`evalInterval = max(4 × poll, 0.5)`, Supervisor.swift:47). `soon` = within 3 s, polled. `quiet` = 2 s (4 evals) with nothing happening, measured from a sync point, used only for "must not happen" asserts.

**Rule for every expectation.** A test encodes the correct product behaviour, not today's behaviour. Where the right behaviour is a product choice, the scenario is `DECISION` and names its PD.

**Baseline note.** The saved `baseline-tests.log` shows `SessionHopperCoreTests` green (192 tests). The integration target (77 tests: HandOff 30, CLI 25, Run 10, Shim 7, Panel 5) is not in the saved tail. Confirm it ran green before adding to it.

---

## 1. Model of the switch lifecycle

### 1.1 Who acts

| Actor | How it acts |
|---|---|
| User | CLI or menu-bar app: `switch [profile]` (confirm), `switch --now`, `switch --cancel`, `switch <p> --all`, `hold on/off`, pause, config. In Claude Code: prompt, Esc, `/clear`, `/exit`. |
| Claude Code (child) | Hooks injected with `--settings` (`LaunchPlan.hookEvents`, LaunchPlan.swift:6): `SessionStart`, `UserPromptSubmit`, `PostToolUse`, `Stop`, `StopFailure`. Status line: usage samples. Exit code. Transcript file. |
| Supervisor (one per session) | Watch loop every tick; policy evaluation every eval; ends the child; resolves a target; relaunches `claude --resume <id>`. |
| Other sessions | Same profile files (`profiles/<p>.limits.json`, last writer wins), same `events.jsonl`. |

Documented Claude Code facts the model rests on:

- `Stop` "does not run if the stoppage occurred due to a user interrupt". API errors fire `StopFailure` instead.
- `UserPromptSubmit` also fires when a scheduled task or `/loop` iteration fires, when a background subagent reports back, and on a message from another session.
- Hook input carries `agent_id` and `agent_type` when the hook fires inside a subagent.
- `Stop` and `SubagentStop` both carry `background_tasks[]` and `session_crons[]`, scoped to the parent session. `session_crons` are "session-scoped scheduled wakeups".
- A `Stop` hook of another plugin (or `/goal`) can block the stop; Claude Code then keeps working and the next `Stop` has `stop_hook_active: true`.

### 1.2 Where each piece of state lives

Per session, `sessions/<id>.<ext>` (Environment.swift:129-168). "Relaunch wipe" = `turnFiles` removed right before every spawn (Supervisor.swift:187).

| File | Written by | Read by | Meaning | Cleared by |
|---|---|---|---|---|
| `json` | supervisor at each launch and when parked | `Sessions.live`, `liveIDs` | live record: supervisor pid, child pid, profile, resume id | supervisor exit (`defer`); never after SIGKILL |
| `busy` | hook `UserPromptSubmit` | `idle()`, `status` | a turn is running | hook `Stop`, `StopFailure`; relaunch wipe |
| `jobs` | hook `Stop` (running or pending `background_tasks`) | `idle()`; copied into `killed` | background work **as of the last Stop** | next `Stop` that lists none; relaunch wipe |
| `crons` | hook `Stop` (`session_crons`) | relaunch prompt | scheduled wakeups as of the last Stop | next `Stop` that lists none; relaunch wipe |
| `pending` | `Control.requestMove` (confirm); `evaluate` (auto, park, paused); `onLimit` (limit_stop, login_stop) | watch loop, hook notice, `status`, park wait | a move or park to do at the next idle point | relaunch wipe; cancel; hold (engine ones); park start; target = current |
| `ctl` | `requestMove(now)`; `evaluate` urgent (hard, park) | watch loop each tick; park wait | do it now, even mid-turn | read and removed by the watch loop |
| `warned` | hook notice, first hook after a pending appears | hook notice | the agent (or user) was told once | cancel; relaunch wipe |
| `suggest`, `suggest-shown` | `evaluate`, `onLimit`, park, cancel (dismissed) / hook | app, `status`, hook | an open question for the user | `requestMove`; relaunch wipe |
| `hold` | `hold on`, `--hold`, launch menu "force" | `evaluate` | pinned to its profile | `hold off`; supervisor start |
| `killed` | `end()` when the session is not idle | relaunch prompt (cut + job list) | what a move cut off | relaunch wipe |
| `interrupted` | hook `StopFailure` | watch loop (turn is over), relaunch (`died`) | last turn died on an API error | `UserPromptSubmit`, `Stop`; relaunch wipe |
| `limited`, `login-failed` | hook `StopFailure` | watch loop, then `onLimit` | a limit or login stop to handle | `onLimit` |
| `current` | hook `SessionStart` with source `clear` or `fork` | relaunch (`--resume` id), `status` names | conversation id after `/clear` | supervisor start and exit |
| `waiting` | park | `status`, app | parked until this epoch | end of the wait |

Shared: `hold-all`, `config.json`, `events.jsonl`, `profiles/<p>.limits.json` (status line), `profiles/<p>.extra-spent` (`onLimit`), `alerts*.json`.

### 1.3 States (supervisor's view of one session)

| State | Definition today |
|---|---|
| Launching | spawn in progress; turn files wiped |
| Running-Idle | child alive, no `busy`, `jobs` empty |
| Running-Busy | `busy` exists |
| Idle+Jobs | no `busy`, `jobs` not empty |
| +MoveQueued | `pending` exists (flag on top of the three above) |
| +CutRequested | `ctl` exists |
| LimitStopped | `limited` or `login-failed` seen in this launch (`limitHit`) |
| Ending | SIGTERM sent; waiting up to `killGrace` (10 s), then SIGKILL |
| Resolving | no child; choosing the target, login pre-check (`claude auth status`, up to 15 s) |
| Parked | no child; waiting for a reset or a user move; or exit 2 |
| Exited | supervisor gone |
| *(missing)* Relaunched-not-started | the new child exists but has not reported `SessionStart` or taken its prompt. Today this state does not exist. |

### 1.4 Transitions today, with the guard that decides

| # | From | Event [guard] | To | Notes |
|---|---|---|---|---|
| 1 | Launching | spawn ok | Running-Idle | `userTarget` = named target of a `now`/`confirm` move (Supervisor.swift:200) |
| 2 | Running-Idle | `UserPromptSubmit` | Running-Busy | notice delivered if `pending` and not `warned` |
| 3 | Running-Busy | `Stop` | Running-Idle or Idle+Jobs | `jobs`, `crons` rewritten here only |
| 4 | Running-Busy | Esc | Running-Busy | no hook fires. **Gap.** |
| 5 | Running-Busy | `StopFailure` | LimitStopped (rate_limit, login errors) or Running-Idle | `busy` cleared, `interrupted` set |
| 6 | any Running | user confirm | +MoveQueued | not logged. **Gap.** |
| 7 | any Running | eval [policy suggest] | same | `suggest` + event |
| 8 | any Running | eval [autoMove, not urgent, no pending, not the user's target] | +MoveQueued | trigger auto or paused |
| 9 | any Running | eval [park, not urgent, no pending, no limit hit in this launch] | +MoveQueued(park) | |
| 10 | any Running | eval [urgent: past hard, `moveNowAtHard`, no `ctl`] | +CutRequested | ignores `pending`, `userTarget`, cooldowns. **Gap.** |
| 11 | any Running | user `--now` | +CutRequested | |
| 12 | +MoveQueued | tick [`idle()` and (`interrupted` or transcript finished)] | Ending | all pending kinds, park and limit_stop included, need empty `jobs` (Supervisor.swift:238) |
| 13 | +CutRequested | tick [target is not the current profile] | Ending | `killed` written when busy or jobs exist |
| 14 | Ending | child exit, or grace then SIGKILL | Resolving | the request file is still on disk here |
| 15 | Resolving | named target, else hold profile, else `pick(excluding: current)` | Launching | |
| 16 | Resolving | [target login dead] | Resolving | target becomes "anywhere"; the child is already gone |
| 17 | Resolving | [nothing found] or park request | Parked | waits when a reset time is known, else exit 2 |
| 18 | Parked | reset passed, or a user move | Launching | |
| 19 | LimitStopped | `onLimit` [pending exists] | +MoveQueued(limit_stop) | trigger rewritten |
| 20 | LimitStopped | `onLimit` [autoMove, not held, pick found] | +MoveQueued(limit_stop) | no block recorded for the profile that just refused |
| 21 | LimitStopped | `onLimit` [else] | Running-Idle + suggestion | park stays off for the rest of the launch |
| 22 | Launching | prompt added iff `launches > 0` and (`killed` or died or transcript unfinished) | | Supervisor.swift:180 |
| 23 | any | child exits by itself | Exited | supervisor returns the child's code, also right after a move |
| 24 | any | SIGTERM, SIGHUP | Exited | forwarded to the child, if one is registered at that instant |
| 25 | Launching | *(nothing)* | | nobody checks that the new child came up or that the prompt started a turn. **Gap.** |

### 1.5 Invariants

The suite exists to keep these true. Each scenario names the invariant it protects.

| ID | Invariant |
|---|---|
| INV-1 Liveness | A queued move runs within one tick plus the kill grace once the session is really idle. "Really idle" means: no turn is running by the evidence (hooks and transcript together), and no background job is known from a signal that is still fresh. |
| INV-2 Bounded wait | A queued move never waits on background jobs longer than `JOB_WAIT` after the turn ended, and never on a `busy` flag that the transcript contradicts for longer than `BUSY_STALE`. When the bound passes, the move runs or the block is reported. |
| INV-3 No lost work | After every relaunch where work was cut, the turn died, the agent was told to wind down, the transcript shows an unfinished turn, or scheduled wakeups existed: a continue prompt is passed **and** a turn start is observed. The obligation survives further relaunches until a turn start is observed. If none is observed in `TURN_WATCHDOG`, it is reported as stalled. |
| INV-4 No unwanted work | A clean idle hand-off with no notice and no schedules carries no prompt. A turn the user interrupted is never redone. |
| INV-5 No ping-pong | After the engine moved a session off P because of a limit or login stop, no engine move returns it to P before P's block ends. In any 5 minutes a session makes at most 3 engine-initiated moves; past that the engine asks. |
| INV-6 User intent wins | A target the user named is not left by an engine move within `USER_TARGET_GRACE`, except after a `StopFailure` there or a pause of it. A user's queued target is never replaced by an engine target. After a cancel there is no move, or the CLI says it was too late. |
| INV-7 Visible | Every request, queue, replace, cancel, drop, block, stall, relaunch failure and move is in `events.jsonl` with the session id. `status` shows a queued move with its age and what it waits for. The CLI never reports success for a request that is then dropped. |
| INV-8 Never kill for nothing | The child is ended only when the destination is known to be launchable (exists, logged in, shares history). If the relaunch fails, the session returns to the profile it came from. A session never ends because a move failed. |
| INV-9 Turn safety | A non-urgent move never cuts a running turn. Only `now` and `hard` cut in. A held session is never cut in or moved automatically. |
| INV-10 Money | No automatic move lands on a pay-per-use profile under `gateway manual`. Park-before-paid cannot be defeated by stale state (jobs, a past limit stop, launch-time copies of the config). An extra-usage switch takes effect at the next evaluation. |
| INV-11 One attentive owner | One supervisor per conversation. A stale registry entry never blocks a resume. After any signal there is either a supervised child or a clean exit, never a child whose supervisor no longer listens. |
| INV-12 State hygiene | Turn files are wiped at relaunch only after what they say is carried forward. A file written by the previous child after the wipe is ignored. |
| INV-13 True claims | The continue prompt states only what the engine knows: the real reason, and a job list that is current or marked as possibly out of date. |

---

## 2. Scenario catalogue

Stub vocabulary (`emit`, `emit_sub`, `usage`, `usage_at`, `tx`, `turn_ok`, `submit_owed`, `wait_file`, `mark`) and Swift helpers (`h.start`, `h.waitFor`, `h.quiet`, `h.argv(n)`, `h.prompt(n)`, `assertResumed`, `assertSilent`, `knownBug`) are defined in section 3. `launch n` = the n-th start of the stub for that session. Default setup unless a scenario says otherwise: two profiles, `default` and `work`, sharing `projects/`; a third is `spare`.

### 2.0 Already covered (do not duplicate)

| Existing test | Pins | Area |
|---|---|---|
| `HandOffTests.testNewSessionStartsOnFirstProfileAndExitsWithClaudesCode` | first launch args, exit code, summary, record removed | launch |
| `testConfirmedMoveWaitsForTurnEnd` | confirm waits for `Stop`; notice text delivered; same id; first prompt not replayed; `--model` kept; events. **Line 62 asserts no continue prompt after the notice: that is bug class 1. Flip it with W-01.** | Q, W |
| `testNoMoveWithoutConfirmationByDefault`, `testMoveWithoutAskingIsOptIn` | suggest only by default; auto move opt-in | Q |
| `testAutoMoveWaitsForTheReplyEvenWhenHooksMissTheTurn` | transcript mid-tool blocks a move when `busy` is missing; silent resume after the reply | T |
| `testCutOffShownByTheTranscriptResumesWithTheUsersOwnPrompt` | `--now` with unfinished transcript: own template, cut reason | R |
| `testParkBeforePaidUsageAtTurnEnd`, `testParkNowAtHardWhenNothingHasRoom`, `testOnlyParksWithoutLaunchingWhenFull` | park at turn end, park now, park at launch | H, O |
| `testHeldSessionIsNotParked`, `testHeldSessionIsNotCutInAtHard`, `testHoldStartsOnFullProfileAndHoldsIt` | hold blocks park and hard cut-in; `--hold` | O |
| `testLimitStopAsksThenResumesWorkOnConfirm`, `testLimitStopMovesAtOnceWhenOptedIn` | limit stop: ask or move, limit prompt, events | L |
| `testLoginFailureMovesOnWhenOptedIn`, `testLoginFailureAsksByDefault` | login stop path | L, F |
| `testExplicitTargetIsNotUndoneByAutoMove` | `userTarget` blocks the non-urgent auto move | L |
| `testSwitchNowCutsInAndListsRunningJobs`, `testBackgroundJobsDelayAConfirmedMove` | `--now` lists jobs from the last Stop; jobs delay a confirm until a Stop clears them | J, H |
| `testMoveNowAtHardCutsInMidTurn` | hard cut-in with the cut prompt | H |
| `testExtraUsageAllowedRunsOnPastThePlan`, `testExtraUsageNotAllowedParksWithGlobalParkOff`, `testLimitStopOnExtraUsageMarksItUsedUp` | extra usage paths | O, L |
| `testFullAtLaunchWaitsForTheResetThenStarts`, `testAllFullMidSessionWaitsAndMovesWhereRoomComesBackWhenOptedIn`, `testWaitStaysOnItsProfileWithoutConsentButTakesAConfirmedMove` | park wait, reset, confirm during a wait | H, K |
| `testMoveSkipsAProfileWhoseLoginIsDead` | auto move skips a dead login, event detail | F |
| `testMoveBeforeTheFirstPromptStartsTheSameSessionAgain` | no transcript: `--session-id` again | F |
| `testStartSaysWhichProfilesWereSkipped`, `testSigtermIsForwardedToClaude` | start message; SIGTERM forwarded | S |
| Unit: `HookTests` (17), `ResumePromptTests` (8), `PolicyTests` (23), `PriorityTests` (4), `ExtraUsageTests` (10), `PauseTests` (5) | hook file effects, `turnFinished` table, prompt text, pure policy | all |

`HandOffTests.swift` has 30 tests (not 31).

### 2.1 Q: queue and pending lifecycle, visibility

#### Q-01 | P0 | it | GUARD | A confirmed switch on an idle session moves at once, silently
- Setup: launch 1 plays one full turn (`emit UserPromptSubmit; tx user; turn_ok; mark idle`).
- Trigger: after `idle`, the test runs `switch work --session <sid>`.
- Expect: launch 2 `soon`; `h.argv(2)` starts `--resume <sid>` under the `work` dir; `assertSilent(2)`; events end with `switch` default to work, trigger `confirm`, source `cli`; CLI stdout contains "when this turn ends". Protects INV-1, INV-4.

#### Q-02 | P0 | it | XFAIL-C | Every queued move is logged when it is queued
- Setup: launch 1 busy (`emit UserPromptSubmit`, no `Stop`).
- Trigger: (a) `switch work`. (b) separately, auto-move on and `usage 90`.
- Expect: within 1 s, while there is still one launch, `events.jsonl` has a `queued` event with `to`, `trigger` (`confirm` / `auto`), `source` (`cli` / `engine`) and the session id. A replaced or cancelled move logs `cancelled` with a `detail` (`user`, `replaced`, `hold`, `stale`).
- Today: a move is logged only when it executes (logging gap; Session.swift:93-95; Supervisor.swift:153, :305, :310, :344). Protects INV-7.

#### Q-03 | P0 | it | XFAIL-C | A waiting move says what it waits for
- Setup: `emit Stop` with one running job, then `switch work`. Second variant: busy turn instead of a job.
- Expect: `status --json` shows for the session `pending.to == "work"`, `pendingSince` (epoch) and `waitingOn` = `"jobs"` (variant: `"turn"`). Plain `status` says "waiting" and names the job.
- Today: only "moving to work at turn end" (main.swift:196): no age, no reason. This class was found only by reading `sessions/*.pending` by hand. Protects INV-7.

#### Q-04 | P1 | it | GUARD | The engine never replaces a user's queued target (non-urgent path)
- Setup: three profiles, auto-move on, busy turn. `switch spare`, then `usage 90` (the engine would pick `work`).
- Trigger: `turn_ok`.
- Expect: launch 2 runs on `spare`; exactly one `switch` event, trigger `confirm` (guards at Supervisor.swift:298, :304, :309). Protects INV-6.

#### Q-05 | P1 | it | XFAIL-S | An urgent engine move honours the user's queued target
- Setup: as Q-04 plus `moveNowAtHard`. Busy turn, `switch spare` queued.
- Trigger: `usage 98`.
- Expect: the cut-in lands on `spare`. It never lands on `work`.
- Today: the urgent branch writes `ctl` to its own pick without looking at `pending`; the user's pending is then wiped at relaunch (Supervisor.swift:281-285, :187). Protects INV-6.

#### Q-06 | P1 | it | GUARD | `switch --cancel` before the turn ends: no move
- Setup: busy turn, `switch work`, then `switch --cancel`.
- Expect: stdout "Cancelled: session … won't move to work at turn end."; after `turn_ok` and `quiet` there is one launch; `pending` and `warned` are gone; `suggest` has `dismissed: true`.

#### Q-07 | P1 | unit | XFAIL-S | A cancelled or dropped move is retracted for the agent
- Setup: pending exists; a main-thread `PostToolUse` delivers the wind-down notice; then `Control.cancelMove` (variant: `Control.setHold(on: true)` on an engine `auto` move).
- Expect: the next main-thread hook returns `additionalContext` that says the move is off and to carry on normally; once.
- Today: `handle` returns nil. The agent was told to stop early, the move never happens, and nothing resumes it (Session.swift:103-111, :127-129; HookHandler.swift:120-138). Protects INV-3.

#### Q-08 | P1 | unit | XFAIL-S | A new move is announced again after the earlier one was dropped without a cancel
- Setup: pending A; hook delivers the notice (`warned`). Drop A through `setHold(on: true)` (engine move) or replace it with `requestMove` to B.
- Expect: the next hook returns the notice again, naming B.
- Today: `warned` is cleared only by cancel and by the relaunch wipe, so the second move is silent and the user line still names A (Session.swift:95, :127-129; Supervisor.swift:239-240; HookHandler.swift:122).

#### Q-09 | P1 | it | DECISION | `switch` with no profile and nowhere to go is refused; the session keeps running (PD-12)
- Setup: `work` at 99% with no extra usage. Session idle on `default`, which has no usage sample.
- Trigger: `switch` (next profile with room).
- Expect: CLI exit 1, "no profile has room"; one launch after `quiet`; no `park` event.
- Today: accepted. At the idle point the child is ended, `pick` finds nothing and the session parks: exit 2 here, or a `park` event plus a restart on the same profile when `default` has a sample (Session.swift:93; Supervisor.swift:136-140, :383-384). Protects INV-8.

#### Q-10 | P2 | it | XFAIL-S | A queued named target that became unusable is dropped, not executed
- Setup: three profiles; busy turn; `switch spare` queued.
- Trigger: before `turn_ok`, one of: pause `spare`; remove `spare` from the config; `set_limits spare 99`.
- Expect: no relaunch after `turn_ok` and `quiet`; a `cancelled` event with the reason; a suggestion or a message.
- Today: a paused target is launched and left again (two relaunches); a removed one falls through to any profile (Supervisor.swift:127-136).

#### Q-11 | P2 | it | XFAIL-S | A stale engine-queued move is withdrawn when its reason is gone
- Setup: busy turn. (a) auto-move on, `usage_at 90 <now+2>`: `auto` is queued. (b) `--only default`, `usage_at 98 <now+2>`: `park` is queued. (c) auto-move on, `usage 90`: `auto` is queued.
- Trigger: (a) and (b): wait until the window has reset. (c): `config auto-move off`. Then `turn_ok`.
- Expect: the `pending` file is gone before the `Stop`; no move and no park after `quiet`.
- Today: `evaluate` returns early when a pending exists and never removes one (Supervisor.swift:272, :298-310).

#### Q-12 | P2 | it | GUARD | Requests that make no sense are refused by the CLI
- Setup: a session idle on `default`; `work` exists; `spare` is paused.
- Trigger: `switch default`; `switch nosuch`; `switch spare`.
- Expect: each exits 1, with "session already runs on default", "unknown profile 'nosuch'", "spare is paused" plus the unpause hint (Session.swift:88-92). No `pending` file; one launch. Outside a session without `--session`: `CLITests.testSwitchOutsideASessionNeedsAnId`.

#### Q-13 | P2 | unit | XFAIL-S | A `--session` prefix that matches two live sessions is refused
- Setup: two records with ids `aaaa1111-…` and `aaaa2222-…`, pid = the test process.
- Expect: `Sessions.find("aaaa")` is nil (or `requestMove` throws "ambiguous"); an empty string matches nothing.
- Today: the first match wins; `""` matches the first session (Session.swift:76-78).

#### Q-14 | P2 | it | GUARD | `hold on` drops an engine-queued move and keeps a user-confirmed one
- Setup: auto-move on; busy turn. Run 1: `usage 90` (the engine queues `auto`). Run 2: `switch work` (the user confirms).
- Trigger: `hold on`, then `turn_ok`.
- Expect: run 1: `pending` gone at once; one launch after `quiet`. Run 2: `pending` stays; launch 2 follows the `Stop` (Session.swift:127-129).

#### Q-15 | P2 | it | XFAIL-S | A corrupt control file is removed and reported
- Setup: write `not json` into `<sid>.ctl` (second run: `.pending`).
- Expect: the file is gone within 2 ticks; a later urgent move (`usage 98`, `moveNowAtHard`) still happens.
- Today: an undecodable `ctl` is never removed and blocks every later urgent move (Supervisor.swift:233, :281). An undecodable `pending` blocks suggestions and auto moves (`pendingExists`, :272, :298).

### 2.2 T: turn-end detection

#### T-01 | P0 | it | GUARD | No move while a turn has just started
- Setup: transcript is `user`, `reply`. Then `emit UserPromptSubmit` (so `busy` is newer than the transcript's last record). `switch work`.
- Expect: still launch 1 after `quiet` (`mark alive`); the move happens only after `turn_ok`. This is the mirror of E-05: together they pin the stale-busy rule. Protects INV-9.

#### T-02 | P1 | it | XFAIL-S | A turn that goes on after `Stop` (blocking Stop hook, `/goal`) is not cut by a queued move
- Setup: `emit UserPromptSubmit; tx user; tx reply; switch work; emit Stop`. Then the stub keeps working as Claude Code does when another Stop hook blocks: after 0.2 s `tx tool_use; emit PostToolUse`, after 1 s `mark alive-in-continuation`, then `tx reply; emit Stop ',"stop_hook_active":true'`. Env `SESSIONHOPPER_STOP_SETTLE=0.5`.
- Expect: `alive-in-continuation` exists; launch 2 comes only after the second `Stop`.
- Today: the first `Stop` clears `busy`, the transcript ends in `end_turn`, and the move fires on the next tick (HookHandler.swift:66-73; Supervisor.swift:238). The work the other hook asked for is cut and, with the transcript at a finished point, resumed with no prompt. Protects INV-9, INV-3. Needs LV-10 for the exact record order.

#### T-03 | P1 | unit | XFAIL-S | Main-thread tool activity after `Stop` marks the turn busy again
- Setup: `handle(UserPromptSubmit)`, `handle(Stop)`, `handle(PostToolUse)` without `agent_id`.
- Expect: `busy` exists. With `agent_id` (a background subagent still working) it does not.
- Today: `PostToolUse` only delivers notices (HookHandler.swift:64-65).
- Note: one acceptable mechanism for T-02; drop it if the fix goes another way.

#### T-04 | P1 | it | GUARD | After `/clear` a move resumes the new conversation
- Setup: `emit SessionStart ',"source":"clear"'` with a new session id; create that transcript; play one turn under the new id.
- Trigger: `switch work`.
- Expect: launch 2 has `--resume <new id>`; the record's `resume` is the new id. (Unit `testOtherConversationIgnoredAndClearFollowed` covers only the hook.)

#### T-05 | P2 | it | XFAIL-S | After `/clear` the turn-end check reads the new conversation's transcript
- Setup: as T-04, but the new transcript ends in `tool_result` and no `UserPromptSubmit` was emitted for it (hooks missed the turn). `switch work`.
- Expect: no move until the new transcript shows the reply.
- Today: `watch` was given the launch-time id and checks the old, finished transcript (Supervisor.swift:120, :208, :238, :263-265).

#### T-06 | P1 | it | GUARD | A turn that died on a non-limit API error is over: the queued move fires and the relaunch carries a prompt
- Setup: `switch work` queued in a busy turn; `tx api_error; emit StopFailure ',"error":"overloaded"'`.
- Expect: launch 2 `soon`, with a `[sessionhopper]` prompt (wording: R-06).

#### T-07 | P2 | unit | GUARD | `turnFinished` table, added rows
- Setup: transcripts built from the unit fixtures of `ResumePromptTests`.
- Expect: finished for: each interrupt marker ("[Request interrupted by user]", "[Request interrupted by user for tool use]") after a tool call; a reply followed by a truncated last line; an empty file; a reply followed by a user text that starts with `<` or `/`. Extends `testTurnFinishedFromTranscriptTail`.

#### T-08 | P2 | unit | XFAIL-S | `turnFinished` looks past a long tail of records that decide nothing
- Setup: `user`, `tool_use`, `tool_result`, then 600 KB of attachment or progress lines.
- Expect: false (unfinished).
- Today: nothing recognisable in the last 512 KB means "finished" (Transcripts.swift:124-146).

### 2.3 J: background jobs, teammates, stale job lists

#### J-01 | P0 | it | XFAIL-C | A job that never ends cannot hold a queued move forever
- Setup: `emit Stop` with `{"id":"t1","type":"teammate","status":"running","description":"reviewer"}`. No further hooks. Env `SESSIONHOPPER_JOB_WAIT=1`.
- Trigger: `switch work`.
- Expect (PD-2 default): launch 2 within 3 s; its prompt lists `teammate t1 - reviewer`; `assertResumed(2)`. Minimum for any PD-2 answer: within 3 s either launch 2 exists or a `blocked` event names the job.
- Today: `idle()` needs an empty `jobs`; `jobs` changes only on `Stop`; a teammate reports `running` for as long as it exists. A session waited over 28 h in the field (observed in the field; Supervisor.swift:238, :260; HookHandler.swift:67-69). Protects INV-2.

#### J-02 | P0 | it | XFAIL-C | A finished job stops blocking as soon as Claude Code reports it
- Setup: `emit Stop` lists subagent `a1` running. Then `emit SubagentStop ',"agent_id":"a1","background_tasks":[]'`. Env `SESSIONHOPPER_JOB_WAIT=60`, so only the event can unblock.
- Trigger: `switch work`.
- Expect: launch 2 within 1 s, silent.
- Today: `SubagentStop` is not registered and not handled; `jobs` held a finished subagent for minutes in a field observation ( LaunchPlan.swift:6; HookHandler.swift:58-85).
- Needs LV-04: what `SubagentStop` really carries in `background_tasks` at that moment is known from the docs only.

#### J-03 | P0 | unit | XFAIL-C | `SubagentStop` refreshes the job list and the engine listens to it
- Setup: `jobs` holds one line from an earlier `Stop`; `busy` exists (a turn is running).
- Trigger: `handle(SubagentStop)` with `background_tasks: []`, then with one running task.
- Expect: `jobs` is removed, then rewritten to that task; `busy` is untouched; `LaunchPlan.hookEvents` contains `SubagentStop`. This is one acceptable mechanism for J-02; drop it if the fix goes another way.
- Today: both fail (same refs as J-02).

#### J-04 | P0 | it | XFAIL-C | Mid-turn cut-in: the prompt lists what ran at the cut, not at the last turn end
- Setup: turn 1 ends with `Stop` listing subagent A. Turn 2: `emit UserPromptSubmit`; `emit SubagentStop` for A with `background_tasks` = [B running].
- Trigger: `switch work --now` while turn 2 runs.
- Expect: the prompt of launch 2 lists B and does not list A.
- Today: `end()` copies `jobs` from the previous turn's `Stop`: A is listed, B is missing. Observed in the field ( Supervisor.swift:358-360). Protects INV-13.
- Needs LV-04, as J-02.

#### J-05 | P0 | it | XFAIL-C | With no newer signal, an old job list is not presented as "still running"
- Setup: as J-04 but no `SubagentStop` at all between the `Stop` and the cut-in.
- Expect: `h.prompt(2)` does not contain "Background jobs that were still running:" followed by A. It either omits the list or introduces it as known at the last turn end and possibly out of date.
- Today: the plain header with the stale list (LaunchPlan.swift:107). Black-box string assert, compiles today.

#### J-06 | P0 | it | XFAIL-S | A limit-stop move is not blocked by the job list
- Setup: auto-move on. `emit Stop` with a running teammate. Next turn: `emit UserPromptSubmit; tx user; tx api_error; emit StopFailure ',"error":"rate_limit"'`.
- Expect: launch 2 on `work` within 3 s; limit prompt; the teammate is listed.
- Today: `onLimit` queues `limit_stop`, but line 238 needs `idle()` for every kind of pending. The turn can never reach a new `Stop` on a limited account, so the session is dead on that profile until someone runs `--now` (Supervisor.swift:238, :260, :344). Protects INV-1.

#### J-07 | P1 | it | XFAIL-S | A park is not blocked by the job list beyond the bound
- Setup: `--only default`, `waitForReset` off, `SESSIONHOPPER_JOB_WAIT=1`. `emit Stop` with a running job; `usage 98`; one more full turn whose `Stop` lists the same job; then `sleep 3; exit 0`.
- Expect: exit code 2 and a `park` event.
- Today: exit 0. The park pending needs `idle()`, so the session keeps working past the park threshold (same refs). Protects INV-10.

#### J-08 | P1 | it | XFAIL-S | A hook from the previous child that lands after the relaunch does not block the new launch
- Setup: launch 1 starts a detached subshell `( sleep 1.2; emit Stop ',"background_tasks":[{"id":"z","type":"shell","status":"running"}]' ) &`, then `switch work --now`. Variants: the late hook is `UserPromptSubmit` (sets `busy`) or `PostToolUse` with a pending (sets `warned`).
- Trigger: after 1.5 s the test runs `switch default --session <sid>`.
- Expect: launch 3 `soon`.
- Today: the late `jobs` (or `busy`) belongs to a dead process and blocks the new launch's move until its next `Stop` (Supervisor.swift:187; HookHandler.swift:48-73). Protects INV-12.

#### J-09 | P1 | unit | GUARD | Only running and pending tasks count as jobs
- Setup: `handle(Stop)` with tasks whose status is `running`, `pending`, `completed`, `failed`, `killed`, `mystery`, and one task without a status.
- Expect: `jobs` lists exactly the `running`, the `pending` and the status-less task. Extends `testTurnStateFollowsPromptAndStop`.

#### J-10 | P2 | unit | XFAIL-S | Job lines carry a description for every documented task type
- Setup: `describe` on a `workflow` task (`name`), a `monitor` and an `MCP task` (`server`, `tool`).
- Expect: the line contains the name, or server and tool.
- Today: only `description`, `command`, `agent_type` are read; the line ends in a bare "-" (HookHandler.swift:89-95).

#### J-11 | P2 | it | DECISION | Asking to move a session that leads teammates warns that they stop with the move (PD-2)
- Setup: `jobs` holds a `teammate` line. `switch work`.
- Expect: stdout adds one line naming the teammate count.
- Today: no warning.

### 2.4 E: Esc interrupt, no `Stop` hook

#### E-01 | P0 | it | XFAIL-S | Esc leaves no `Stop`: a move queued afterwards still fires
- Setup: `emit UserPromptSubmit; tx user; tx tool_use; tx interrupt`. No `Stop` (documented Claude Code behaviour). Env `SESSIONHOPPER_BUSY_STALE=0.5`.
- Trigger: wait 1 s, read `status --json`, then `switch work`.
- Expect: `status` shows `busy == false`; launch 2 within 3 s of the request; `assertSilent(2)` (the user stopped that turn).
- Today: `busy` stays, `idle()` is false, the move waits until some later turn ends normally (observed in the field; HookHandler.swift:59-63; Supervisor.swift:238, :260). Protects INV-2, INV-4.

#### E-02 | P0 | it | XFAIL-S | Esc during a turn that already has a queued move: the move fires
- Setup: busy turn, `switch work` queued, a `PostToolUse` delivers the notice, then `tx interrupt`, no `Stop`.
- Expect: launch 2 within 3 s, silent.
- Today: as E-01.

#### E-03 | P1 | it | XFAIL-S | Esc, then `switch --now`: no "redo the interrupted step"
- Setup: as E-01, then `switch work --now`.
- Expect: `assertSilent(2)`.
- Today: `end()` sees the stale `busy`, writes `killed`, and the relaunch tells the agent to redo the step the user stopped (Supervisor.swift:358-360, :180).

#### E-04 | P1 | it | GUARD | Esc, the next prompt completes: the queued move fires at that `Stop`
- Setup: E-02, then `emit UserPromptSubmit; tx user; turn_ok`.
- Expect: launch 2 right after that `Stop`.

#### E-05 | P1 | it | XFAIL-S | A lost `Stop` hook does not block: transcript finished and an older busy flag mean idle
- Setup: `emit UserPromptSubmit; tx user; tx reply; tx stop_summary`. No `emit Stop` (hook timed out or crashed). `SESSIONHOPPER_BUSY_STALE=0.5`. `switch work`.
- Expect: launch 2 within 3 s.
- Today: never. Rule to pin with T-01: a `busy` flag older than the transcript's deciding record is stale; a newer one is a turn that just started.

#### E-06 | P2 | it | XFAIL-S | An API error in the transcript with no `StopFailure` seen: the turn is over and the relaunch carries a prompt
- Setup: `emit UserPromptSubmit; tx user; tx api_error`. No hook. `switch work`.
- Expect: launch 2 within 3 s with a prompt (the turn died).
- Today: `busy` stays and the transcript says unfinished: blocked forever.

### 2.5 W: wind-down notice, and the subagent that consumes it

#### W-01 | P0 | it | XFAIL-C | Notice delivered, agent ends its turn, the move happens: a continue prompt is sent and a turn starts
- Setup: launch 1: `emit UserPromptSubmit; tx user; tx tool_use`; `switch work`; `emit PostToolUse` (the hook output holds `HookHandler.agentNotice`); `tx tool_result; tx reply; emit Stop`. Launch 2: `submit_owed`.
- Expect: `h.prompt(2)` is not nil; it is the wind-down variant (it does not contain "in the middle of your work" or "Redo the interrupted step"); `assertResumed(2)`.
- Today: no prompt. The agent was told "end your turn… the session resumes on the other account by itself" and then sits idle. 24 of 54 such moves were silent for 10 minutes or more (observed in the field; HookHandler.swift:19-25; Supervisor.swift:180; LaunchPlan.swift:98-99). `HandOffTests.testConfirmedMoveWaitsForTurnEnd` line 62 asserts the bug and must be flipped. Protects INV-3.

#### W-02 | P0 | it | GUARD | No notice delivered: the resume is silent
- Setup: `switch work` queued mid-turn, but no hook fires between the request and `Stop` (so `warned` never appears). Then `tx reply; emit Stop`.
- Expect: `assertSilent(2)`. With W-01 this pins the discriminator: `warned` for a non-park move at hand-off time. Protects INV-4.

#### W-03 | P0 | unit | XFAIL-C | A subagent's tool hook does not consume the notice
- Setup: pending exists. `handle(PostToolUse)` with `"agent_id":"a1","agent_type":"general-purpose"`.
- Expect: returns nil and `warned` is absent. The next `PostToolUse` without `agent_id` returns the notice.
- Today: the first hook of any kind gets the notice and sets `warned`. Observed in the field: a subagent received it, its parent never did (observed in the field; HookHandler.swift:64-65, :120-123).

#### W-04 | P0 | it | XFAIL-C | End to end: subagent hooks first, then the main agent gets the notice
- Setup: busy turn; `switch work`; three `emit_sub PostToolUse`; one `emit PostToolUse`; `tx reply; emit Stop`.
- Expect: the three subagent hook outputs are empty; the main one holds the notice; launch 2 follows with a prompt as in W-01.
- Today: the first subagent output holds the notice; the main agent hears nothing and the move waits for the natural end of a long turn.

#### W-05 | P1 | unit | GUARD | Park and pause notices go to the user only
- Setup: pending `park` (trigger `park`, then `paused`). One hook.
- Expect: `systemMessage` with the matching text; no `hookSpecificOutput` (HookHandler.swift:124-127).

#### W-06 | P1 | it | GUARD | A park needs no continue prompt when nothing was cut
- Setup: `--only default`, `SESSIONHOPPER_RESET_SLACK=0`. Busy turn; `usage_at 98 <now+3>`; one hook shows the user the park line; `turn_ok`. The session parks, waits, and comes back on `default`.
- Expect: `assertSilent(2)` (the agent was never told to stop early).

#### W-07 | P2 | unit | GUARD | The user-facing line names the target, or "the next profile with room"
- Setup: `pending` to `personal`, one hook; then `pending` to "-" (next with room), one hook.
- Expect: `systemMessage` contains "moves to personal when this turn ends", then "moves to the next profile with room when this turn ends" (HookHandler.swift:130).

#### W-08 | P1 | it | GUARD | A cancelled move forgets the wind-down notice
- Setup: auto move queued (or a pending to the session's own profile, dropped as stale); the notice is delivered (`warned`); (a) `hold on` / (b) the turn ends and the engine drops the stale move; later `hold off` and an idle `switch work --now`.
- Expect: `warned` is gone after the cancel; the relaunch is silent (`assertSilent(2)`, no "Carry on" prompt). Final review must-fix; mirrors `cancelMove`.

### 2.6 R: resume prompt, continuing after the move

#### R-01 | P0 | it | GUARD | Cut-in mid-turn: prompt with the cut reason, and the turn starts
- Setup: launch 1 `emit UserPromptSubmit; tx user; tx tool_use`; `switch work --now`. Launch 2: `submit_owed`.
- Expect: `assertResumed(2, reason: .cut)`: the prompt starts with `[sessionhopper] This conversation was moved`, is the last argv element, appears once; `busy` exists after launch 2; events end with `switch`, trigger `now`. This is the reference test for the "resumed" assertion (section 3.1).

#### R-02 | P0 | it | XFAIL-S | An owed prompt survives a relaunch that never started a turn
- Setup: three profiles. Launch 1 idle with one running job (`emit Stop` with `b1`); `switch work --now`. Launch 2 gets the prompt listing `b1` but plays a blocked start (no hooks). Then the test runs `switch spare --now --session <sid>`.
- Expect: `h.prompt(3)` is not nil and lists `b1`.
- Today: `killed` is wiped when launch 2 starts, the transcript looks finished, launch 3 is silent, and `b1` is never restarted (Supervisor.swift:175-187). Protects INV-3, INV-12.

#### R-03 | P0 | it | XFAIL-S | The same when Claude Code closed the dangling turn with "No response requested."
- Setup: three profiles. Launch 1 cut mid-turn (`tx tool_result` last). Launch 2 does `tx no_response` and does not submit. Then `switch spare --now`.
- Expect: `h.prompt(3)` is not nil.
- Today: `turnFinished` treats "No response requested." as "that one was handled" (Transcripts.swift:134-136), so launch 3 is silent. Needs LV-08 for when Claude Code writes that record.

#### R-04 | P0 | it | XFAIL-C | A relaunch that owes a prompt and starts no turn is reported as stalled
- Setup: R-01, but launch 2 plays a blocked start. Env `SESSIONHOPPER_TURN_WATCHDOG=1`.
- Expect: within 3 s a `stalled` event (session, profile, detail `no_turn`); `status --json` marks the session (`stalledSince`); plain `status` says so.
- Today: nothing. Three real sessions wrote nothing for 25 min, 70 min and 47 h after a relaunch; a fourth recorded the prompt and then made no request for 78 h (observed in the field). Protects INV-3, INV-7.

#### R-05 | P1 | it | DECISION | A stalled relaunch is retried once, then sent back, then left alone with an alert (PD-4)
- Setup: R-04 with every launch on `work` blocked.
- Expect: launches are `default`, `work`, `work` (retry), `default` (fallback); each relaunch carries the prompt; no fifth launch in `quiet`; events show `stalled` twice and a `switch` with trigger `fallback`.
- Today: two launches, no event.

#### R-06 | P1 | it | XFAIL-S | The reason text matches the cause
- Setup: T-06 (`StopFailure` with `overloaded`), auto move or a confirm.
- Expect: the prompt does not contain "usage limit" or "login expired".
- Today: any `interrupted` flag makes the prompt say "The last turn stopped on a usage limit" (Supervisor.swift:177, :183). Protects INV-13.

#### R-07 | P1 | unit | GUARD | Prompt composition
- Setup: `LaunchPlan.continuePrompt` with every combination of `loginFailed`, `limitStop`, jobs, crons, and an own template.
- Expect: the login text wins over limit, limit over cut; the job and cron blocks follow any reason; every placeholder of an own template is replaced; the result starts with `[sessionhopper] `. A job line built by `HookHandler.describe` holds at most 160 characters of description. Extends `ResumePromptTests`.

#### R-08 | P1 | it | XFAIL-S | A move before the transcript exists sends the first prompt again
- Setup: `no-transcript` flag; run with the first prompt "fix the flaky tests"; launch 1 runs `switch work --now`.
- Expect: launch 2 uses `--session-id <same id>` and its argv ends with "fix the flaky tests".
- Today: `relaunchArgs` drops the trailing prompt on every relaunch; with no transcript the task is lost (Supervisor.swift:164, :171; LaunchPlan.swift:57-61).

#### R-09 | P1 | it | GUARD | A plain `--resume` by the user of a cut-off conversation sends no prompt (PD-5 default)
- Setup: a transcript that ends in `tool_result`; no session files. Run `sessionhopper --resume <id>`.
- Expect: one launch, `assertSilent(1)`.

#### R-10 | P1 | it | DECISION | A supervisor that ended while a prompt was owed leaves a marker, and the next `--resume` delivers the prompt (PD-5)
- Setup: busy turn; launch 1 has the slow-exit trap; `switch work --now`; SIGTERM the supervisor at `term-seen` (it exits 143 with the work cut). Then run `sessionhopper --resume <id>`.
- Expect: the second run's launch carries the continue prompt, and stderr says that interrupted work is being continued.
- Today: `defer` removes every session file; a fresh supervisor never sends a prompt (`launches == 0`, Supervisor.swift:98, :180; code reading).

#### R-11 | P1 | it | GUARD | A second move before the prompt was taken still carries it when the transcript shows the cut
- Setup: three profiles. Launch 1 cut mid-turn (transcript ends in `tool_result`). Launch 2 blocked. `switch spare --now`.
- Expect: `h.prompt(3)` is not nil (transcript rule, Supervisor.swift:179).

#### R-12 | P1 | it | GUARD | The relaunch environment is the new profile's
- Setup: start the CLI with `CLAUDECODE=1` and `CLAUDE_CODE_SESSION_ID=x` in its environment; one full turn; `switch work`; on launch 2 `switch default`.
- Expect: `h.env(2)`: `CLAUDE_CONFIG_DIR` is the work dir; `SESSIONHOPPER_PROFILE=work`; `SESSIONHOPPER_SESSION_ID` unchanged; `CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG=1` (the 1.25.2 fix); no `CLAUDECODE`, no `CLAUDE_CODE_SESSION_ID`. `h.env(3)`: `CLAUDE_CONFIG_DIR` unset again; `SESSIONHOPPER_PROFILE=default`.

#### R-13 | P2 | unit | GUARD | `relaunchArgs` table
- Setup: `LaunchPlan.relaunchArgs` on `["fix the tests"]`, `["--model","opus"]`, `["--model","opus","fix"]`, `["--verbose","word"]`.
- Expect: the prompt is dropped in cases 1 and 3; `--model opus` is kept; case 4 keeps `word` (the documented shortcut, LaunchPlan.swift:55-56; the test names it as a known limit).

#### R-14 | P2 | it | GUARD | Turn files of the old launch are gone when the new one starts
- Setup: launch 1 leaves a suggestion (`usage 90`), a delivered notice (`warned`) and a cut (`switch work --now` mid-turn, so `killed` exists).
- Expect: when `up-2` appears, none of `suggest`, `suggest-shown`, `warned`, `killed`, `interrupted`, `busy`, `jobs`, `pending`, `ctl` exists for the session.

#### R-15 | P2 | it | GUARD | The caller's `--settings` hooks stay merged on relaunch
- Setup: run with `--settings '{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"echo caller"}]}]}}'`; one full turn; `switch work`.
- Expect: launch 2 has exactly one `--settings` flag; its value parses as JSON; `hooks.Stop` holds both `echo caller` and our `hook` command.

### 2.7 F: relaunch failure, dialogs, no transcript, dead login

#### F-01 | P0 | it | XFAIL-S | The relaunched Claude Code exits at once: the session goes back where it was
- Setup: launch 2 (on `work`) does `exit 1`. Launch 3: `sleep 0.5; exit 0`.
- Trigger: `switch work` on an idle session.
- Expect: launch 3 runs on `default` with `--resume`; an event `relaunch_failed` (from, to, exit code); stderr says why; the run ends with code 0.
- Today: the supervisor returns the child's code and the session is over (Supervisor.swift:208-217). Protects INV-8.

#### F-02 | P0 | it | XFAIL-S | An explicit move to a logged-out profile does not end the session
- Setup: `work` has the `logged-out` flag. Session idle on `default`, no usage sample.
- Trigger: `switch work`.
- Expect: one launch after `quiet`; the CLI or stderr says "work: not logged in"; no `park` event.
- Today: the child is ended first (Supervisor.swift:242), the pre-check then skips `work` (:142-148), `pick(excluding: current)` finds nothing, and the session parks with exit 2. With a usage sample on `default` it is a `park` event, a "No profile has room" alert and a restart on `default`. Protects INV-8.

#### F-03 | P1 | it | XFAIL-S | Every other profile is logged out: an automatic move leaves the session running where it is
- Setup: auto-move on, `work` logged out, every launch on `default` emits `usage 90`. Launch cap at `SN` 5.
- Expect: one launch after `quiet`; one message or event names the skipped profile; the engine does not try that profile again until its login state changes.
- Today: the child is ended, the pre-check fails, the session parks and restarts on `default`, and the same move is queued again: an end-and-restart loop with a `park` event each lap.

#### F-04 | P1 | it | XFAIL-S | A target that does not share `projects/` is refused before the child is ended
- Setup: `spare` created without the `projects` link; flag `honest-resume` (the stub then fails `--resume` there, as Claude Code does).
- Trigger: `switch spare`.
- Expect: CLI exit 1 naming `sessionhopper doctor`; one launch.
- Today: accepted; the session is killed and relaunched where the conversation does not exist (`doctor` warns, `requestMove` does not check: Session.swift:86-92).

#### F-05 | P0 | it | XFAIL-C | A relaunch that never reports `SessionStart` is reported as stalled
- Setup: idle move (nothing owed); launch 2 has the `no-boot` flag. Env `SESSIONHOPPER_START_WATCHDOG=1`.
- Expect: `stalled` event with detail `no_session_start` within 3 s; `status` marks the session. Since 1.32.6 (first part of PD-4): one more start on the same profile, no third; no extra `switch` event.
- Today: nothing. Covers the account dialog on supervisors older than 1.25.2, first-run onboarding, the folder trust question and the API-key approval (observed in the field).

#### F-05b | P0 | it | GUARD | A one-time start-up notice after a move does not hang the session
- Setup: launch 2 waits like Claude Code's "Claude in Chrome" notice (no hooks); the next start comes up. The move cut a turn.
- Expect: launch 3 on the same profile carries the same continue prompt and works; `stalledSince` is gone.

#### F-05c | P1 | it | GUARD | A second start that exits at once falls back to another profile
- Setup: launch 2 never starts, launch 3 exits 1.
- Expect: launch 4 runs on the profile the move came from, as in F-01.

#### F-05d | P1 | it | GUARD | A launch that writes its turn is not started again
- Setup: launch 2 sends no hooks but writes a turn to the transcript.
- Expect: a `stalled` event and no third launch.

#### F-06 | P1 | unit | DECISION | Pre-flight: a target never opened in this folder, or never set up, is flagged (PD-6)
- Setup: three target profile dirs whose `.claude.json` lacks the onboarding flag, lacks this folder's trust entry, or (gateway) lacks the key approval; a fourth that has them all.
- Expect: a pure check returns the missing item for the first three and nothing for the fourth. `switch` prints it as a warning; automatic picks skip such a profile and say why. Needs LV-06 first. No red test before the feature: the function does not exist.

#### F-07 | P1 | it | GUARD | A chain through a dead login still resumes the work
- Setup: auto-move on. Cut-in to `work`; launch 2 `submit_owed`, then `tx api_error; emit StopFailure ',"error":"authentication_failed"'`.
- Expect: launch 3 on the next profile with room (`default`) with the login-expired prompt; `assertResumed(3)`.

#### F-08 | P2 | it-slow | XFAIL-S | A slow `claude auth status` is not read as "logged out"
- Setup: `auth-delay` 16 s (the timeout is 15 s, Profiles.swift:141).
- Expect: the move lands on `work`.
- Today: the timeout returns status 124, the profile is reported "not logged in" and skipped.

#### F-09 | P2 | it | XFAIL-S | A spawn failure during a move says how to resume
- Setup: the test makes the stub non-executable after launch 1, then `switch work --now`.
- Expect: stderr holds `sessionhopper --resume <sid>`; exit code not 0.
- Today: "cannot start …" and exit 127, with no summary and no resume line (Supervisor.swift:192-197).

#### F-10 | P2 | it | GUARD | A gateway target without a key is skipped with its message
- Setup: a gateway profile with no key file is the only place left; `usage 98`, auto-move on, `waitForReset` off.
- Expect: stderr "no API key (…), skipping it"; the session parks (exit 2).

### 2.8 L: limit stop, ping-pong, invisible limits

#### L-01 | P0 | it | XFAIL-C | No ping-pong after a limit stop the usage sample cannot explain (urgent path)
- Setup: auto-move and `moveNowAtHard` on. `work`: limits file at 98%, `extraUsage` on. On `default` every launch plays `emit UserPromptSubmit; usage 17; emit StopFailure ',"error":"rate_limit"'`. On `work`: `usage 98; submit_owed; sleep 2.5; exit 0`. Safety stop: `[ "$SN" -ge 6 ] && exit 0`.
- Expect: exactly two launches; no `switch` event to `default` after the `limit` event; at most one `extra` event.
- Today: `onLimit` records nothing about `default`; on `work` the "go back up" rule sees `default` at 17%; past the hard threshold that is urgent; the session returns and is refused again. Five sessions made 25 round trips at about 10 s each, with 25 paid `extra` launches (observed in the field; Policy.swift:133, :159-166; Supervisor.swift:281-285, :327-345). Protects INV-5.

#### L-02 | P0 | it | XFAIL-C | The same with move-now off (turn-end path)
- Setup: L-01 with `moveNowAtHard` off; on `work` the stub completes a turn (`submit_owed; turn_ok`).
- Expect: two launches after `quiet`.
- Today: an `auto` move is queued and fires at the turn end (Supervisor.swift:303-306).

#### L-03 | P0 | it | XFAIL-C | A user's `--now` target is not undone by the urgent rule
- Setup: auto-move and `moveNowAtHard` on; `work` at 98% with `extraUsage` on; `default` at 10%.
- Trigger: `switch work --now`.
- Expect: two launches after `quiet`; no `switch` with trigger `hard` or `auto` away from `work`.
- Today: back on `default` 2 s later (observed in the field). `userTarget` guards only the non-urgent branches (Supervisor.swift:281-285 against :298, :304). Protects INV-6.

#### L-04 | P1 | it | XFAIL-S | A user's confirmed target stays the user's target when a limit stop takes over the queued move
- Setup: three profiles, auto-move on, `SESSIONHOPPER_JOB_WAIT=60`. `work` at 90%, `spare` at 10%. On `default`: `emit Stop` with one running job; then a busy turn, `switch work`, `tx api_error`, `StopFailure` rate_limit. On `work`: `usage 90; submit_owed; turn_ok`.
- Expect: launch 2 on `work` within 3 s; no third launch in `quiet`.
- Today: no move at all (J-06). The retag at Supervisor.swift:337-339 runs only in this job-blocked case, because the queued-move check (:238) comes before the limit check (:246). Once J-06 is fixed, the retag drops the `confirm` trigger, `userTarget` is not set (:200), and an auto move leaves `work` for `spare`.

#### L-05 | P1 | it | XFAIL-S | Burst guard: at most three engine moves in five minutes
- Setup: auto-move on. Every launch writes the other profile's limits to 10% (`set_limits`), then 90% for its own (`usage_at`): a flapping sample. Each write uses a later `resets_at` than the one before (for example base + 2 × `SN`, then + 1), so it stays a newer window under PD-8 and the fix for L-08 cannot mask this scenario. Safety stop at `SN` 8.
- Expect: at most four launches; then a suggestion and an event that says the engine stopped moving this session.
- Today: endless moves, one per idle point.

#### L-06 | P1 | it | XFAIL-S | Limit-stop handling ends with the next normal turn: park-before-paid works again
- Setup: `--only default`, `waitForReset` off. `usage 50`; `StopFailure` rate_limit (the engine asks). Then a normal turn. Then `usage 98` and another normal turn. Then `sleep 2; exit 0`.
- Expect: exit code 2 (parked at the turn end).
- Today: exit 0. `limitHit` is set once per launch and never cleared, so both park branches stay off (Supervisor.swift:229, :247, :286, :309). Protects INV-10.

#### L-07 | P1 | it | DECISION | Limit stop, nobody answers, the window resets: the session picks the work up by itself (PD-7)
- Setup: auto-move off, `--only default`, `SESSIONHOPPER_RESET_SLACK=0`. `usage_at 100 <now+3>`; `tx api_error`; `StopFailure` rate_limit.
- Expect: within 6 s a second launch on `default` with the limit prompt; `assertResumed(2)`.
- Today: a suggestion only. Seventeen limit stops then waited 10 to 96 h (observed in the field; Supervisor.swift:286, :309).

#### L-08 | P1 | unit | DECISION | A lower sample for the same window does not overwrite a higher one (PD-8)
- Setup: `StatusLineBridge.run` with 96% and `resets_at` R, then with 10% and the same R (an idle sibling session redrawing its status line).
- Expect: `LimitStore.read` still says 96. A sample with a later `resets_at` replaces it.
- Fixed for #88 (`LimitStore.report`): an unchanged redraw is ignored; a lower value counts only when the same session saw its own number fall (a limit reset). Field logs show the old numbers coming back.

#### L-09 | P1 | it | XFAIL-S | A profile added mid-session is used by the next decision
- Setup: auto-move on. `work`: 98% with `extraUsage` on. Launch 1 creates `spare` (with the `projects` link) and runs `profiles import`, then `usage 99`.
- Expect: two launches; launch 2 runs on `spare`.
- Today: `watch` keeps the launch-time `order`, so the engine picks `work`'s extra usage, relaunches, re-reads the config and moves again to `spare`. This matches an observed session: two moves in one second, the second to a profile created two days earlier (Supervisor.swift:118, :208, :248, :253).

#### L-10 | P1 | it | GUARD | `gateway manual`: no automatic move lands on an API-key profile
- Setup: profiles `default`, `work`, `gw` (key file present); `config gateway manual`; auto-move on; `work` at 98%. Variants: `usage 98` on `default`; `StopFailure` rate_limit on `default`.
- Expect: no launch ever starts with the `gw` environment; the session parks or asks. Protects INV-10.

#### L-11 | P1 | it | GUARD | A session the user moved onto an API-key profile stays there while plans have room
- Setup: L-10 profiles, plans with room. `switch gw --now`.
- Expect: two launches after `quiet`; no suggestion card to go back while `userTarget` holds.

#### L-12 | P1 | it | GUARD | Held session and a limit stop: it asks, it never moves
- Setup: auto-move on, `hold on`, `StopFailure` rate_limit.
- Expect: one launch; `suggest` with reason `limit`.

#### L-13 | P1 | it | GUARD | A model-only limit does not mark the account's extra usage as spent
- Setup: `default` with `extraUsage` on, `usage 100`, `StopFailure` with `error_details` "Opus weekly limit reached".
- Expect: `ExtraStore.spentUntil("default")` is nil (Supervisor.swift:326-332). The generic case is `testLimitStopOnExtraUsageMarksItUsedUp`.

#### L-14 | P2 | unit | GUARD | Policy is self-consistent: the profile `pick` just chose is not left for a third one
- Setup: pure `Policy` values over a grid: three profiles; usage nil, 50, 90, 98 each; extra usage on or off; priorities 1 or 2; auto-move on.
- Expect: with `t = pick(order, excluding: cur)` and the same limits, `evaluate(current: t, …)` is `.none` or names `cur`, never a third profile. A counter-example on the first run turns this into an `XFAIL-S` reproduction of that observed case in pure policy.

#### L-15 | P1 | it | GUARD | Limit stop with auto-move on and nowhere to go: one question, no loop
- Setup: auto-move on, `work` at 99% (no extra), `StopFailure` rate_limit on `default`.
- Expect: one launch after `quiet`; one `limit` and one `suggest` event.

#### L-16 | P1 | it | XFAIL-S | A limit stop is logged and handled even when a move was already queued
- Setup: `default` with `extraUsage` on and `usage 100` (it runs on extra usage). Busy turn; `switch work`; `tx api_error`; `StopFailure` rate_limit.
- Expect: a `limit` event from `default` before the `switch` event; `ExtraStore.spentUntil("default")` is not nil.
- Fixed for #88: the stop is handled before a queued move (a queued park still goes first and waits for the reset). Before: the queued-move branch ran first in the same tick and handed off; the relaunch wiped `limited`; `onLimit` never ran. No `limit` event, and the spent extra usage is not recorded, so the policy still counts it as available (Supervisor.swift:238-250, :187).

#### L-17 | P1 | it | GUARD | A park after a limit stop still waits for that profile's reset
- Setup: auto-move on; `work` logged out; launch 1 on `default` hits `StopFailure` rate_limit with a reset 3 s away.
- Expect: the move to `work` fails its login check, the session parks with "waiting for a reset: continues on default" and resumes on `default` after the reset.
- Guards 1.31.1: the park's `nextRoom` drops only manual gateways, never the profile the limit stop blocked (Supervisor.swift park).

### 2.9 H: hard and now cut-in

Covered already: hard cut-in with the cut prompt, held sessions not cut, park now (section 2.0). R-01 is the reference `--now` test.

#### H-01 | P1 | it | GUARD | `--now` on an idle session resumes silently
- Setup: one full turn, then `switch work --now`.
- Expect: launch 2 within 1 s plus the stub's exit time; `assertSilent(2)`; stdout "Moving session … to work now".

#### H-02 | P1 | it | DECISION | `switch --now` with no profile and nowhere to go is refused; nothing is killed (PD-12)
- Setup: `work` at 99%, no extra usage; busy turn on `default`.
- Trigger: `switch --now`.
- Expect: CLI exit 1; one launch after `quiet`; the turn goes on (`mark alive`).
- Today: the child is ended mid-turn, `pick` finds nothing, the session parks (Supervisor.swift:233-236, :136-140).

#### H-03 | P1 | it | GUARD | A child that ignores SIGTERM is killed after the grace time and the move completes
- Setup: launch 1 `trap '' TERM`; `SESSIONHOPPER_KILL_GRACE=1`; `switch work --now`.
- Expect: launch 2 between 1 s and 3 s after the request; the first stub pid is gone.

#### H-04 | P1 | it | DECISION | Going back up from allowed extra usage waits for the turn end (PD-9)
- Setup: auto-move and `moveNowAtHard` on. `default` at 99% with `resets_at` now+4. `work` at 98% with `extraUsage` on, so the session starts on `work`'s extra usage. Busy turn of 6 s, then `mark turn-finished; tx reply; emit Stop`.
- Expect: `turn-finished` exists; launch 2 on `default` after the `Stop`, trigger `auto`.
- Today: every "go back up" from extra usage counts as urgent, because being on extra usage means being past the hard threshold; the turn is cut (Policy.swift:133, :159-166).

#### H-05 | P1 | it | GUARD | Urgent park mid-turn, wait for the reset, relaunch: the cut work gets its prompt
- Setup: `--only default`, `moveNowAtHard` on, `SESSIONHOPPER_RESET_SLACK=0`. Busy turn (`tx tool_use` last), `usage_at 98 <now+3>`.
- Expect: a `park` event; after the reset launch 2 on `default`; `assertResumed(2, reason: .cut)`.

#### H-06 | P1 | it | DECISION | An explicit switch onto a profile past its park threshold is refused unless forced (PD-10)
- Setup: `work` at 98%, no extra usage, park-before-paid on, `waitForReset` off.
- Trigger: `switch work`.
- Expect: CLI exit 1 that names the usage and the force option; one launch.
- Today: the move happens, and the session is parked at the end of its first turn there (exit 2): `userTarget` does not guard the park branch (Supervisor.swift:307-310).

#### H-07 | P2 | it | GUARD | `hold on --all` stops urgent cut-ins for every session
- Setup: auto-move and `moveNowAtHard` on; `hold on --all`; busy turn; `usage 98`.
- Expect: one launch after `quiet`; a suggestion at most.

#### H-08 | P2 | it | GUARD | `--now` wins over a queued confirm to another target: one relaunch
- Setup: three profiles; busy turn; `switch spare`; `switch work --now`.
- Expect: launch 2 on `work` with the cut prompt; no third launch in `quiet`.

### 2.10 O: hold, pause, only, extra usage

#### O-01 | P1 | it | GUARD | Held: suggestion only; after `hold off` the auto move queues and fires
- Setup: auto-move on; `hold on`; `usage 90`; `quiet`; `hold off`.
- Expect: no `pending` while held; after `hold off` a `pending` with trigger `auto` within 2 evals, then launch 2.

#### O-02 | P1 | it | GUARD | Held plus a user confirm: it moves, and stays held on the new profile
- Setup: auto-move on; `hold on`; `switch work`. On `work`: `usage 90`.
- Expect: two launches after `quiet`; `hold` file still present; no `pending` on `work`.

#### O-03 | P1 | it | GUARD | Pausing the current profile moves the session at the turn end, never mid-turn
- Setup: auto-move and `moveNowAtHard` on; busy turn; `profiles pause default 1h`.
- Expect: `mark alive` after `quiet`; launch 2 after `turn_ok`; `switch` event trigger `paused`.

#### O-04 | P1 | it | GUARD | Paused and nothing else has room: park with the pause message, resume when the pause ends
- Setup: `--only default`; `SESSIONHOPPER_RESET_SLACK=0`; `pausedUntil` = now+3 set at a sync point; one hook; `turn_ok`.
- Expect: hook `systemMessage` with the pause text; stderr "parked: default is paused and no other profile has room"; launch 2 on `default` after the pause ends.

#### O-05 | P2 | it | GUARD | `--only`: no automatic move; an explicit `switch` still works
- Setup: `--only default`; auto-move on; `usage 90`; `work` has room.
- Expect: no `pending` after `quiet`; then `switch work` moves it.

#### O-06 | P1 | it | GUARD | `--hold P`: relaunches return to P unless the user names another target
- Setup: `--hold default` with `default` at 99%. `switch work --now`, then on `work` a plain `switch` (no profile).
- Expect: launch 2 on `work`, launch 3 on `default`.

#### O-07 | P1 | it | XFAIL-S | Extra usage switched off mid-session takes effect at the next evaluation
- Setup: `--only default`; `default` has `extraUsage` on; park-before-paid on; `waitForReset` off. `usage 99` (one `extra` event). Then `profiles extra default off`. Then one full turn; `sleep 3; exit 0`.
- Expect: exit code 2 (parked at the turn end).
- Today: exit 0. `watch` keeps the `Profile` values of launch time; `allowsExtra` and `priority` read them, so the session stays on paid usage until its next relaunch (Supervisor.swift:208, :273; Policy.swift:59, :67). Protects INV-10.

#### O-08 | P2 | it | XFAIL-S | A priority change mid-session takes effect at the next evaluation
- Setup: auto-move on; session started with `-P work`; then `profiles priority work 2`.
- Expect: an `auto` move back to `default` at the next idle point.
- Today: no move until a relaunch (same refs).

#### O-09 | P1 | it | GUARD | A better-priority profile frees up: the session moves back up at the turn end
- Setup: `work` has priority 2; `default` at 98% with `resets_at` now+3; auto-move on. The session starts on `work`. Busy turn across the reset, then `turn_ok`.
- Expect: no cut-in; launch 2 on `default`, trigger `auto`.

#### O-10 | P2 | unit | XFAIL-S | `hold on` also cancels an engine-queued limit-stop move
- Setup: record plus `pending` with trigger `limit_stop`, source `engine`. `Control.setHold(on: true)`.
- Expect: `pending` removed (a hold "cancels what the engine queued on its own").
- Today: only `park`, `auto`, `paused` are dropped (Session.swift:127).

#### O-11 | P1 | it | GUARD | "On paid extra usage" is claimed only when the plan is spent (100%)
- Setup: `default` with extra usage on, hard 97. Usage 98, then 100.
- Expect: at 98 no `extra` event and no `paid` alert (the session still runs on the plan); at 100 exactly one `extra` event.

### 2.11 M: several sessions, `--all`

Needs the multi-session harness (section 3.3): one scenario file, a `ROLE` variable per session, `SN` = launch number of that session.

#### M-01 | P0 | it | GUARD | `switch work --all`: idle, busy and waiting sessions each move at their own right moment
- Setup: A idle on `default`; B in a busy turn on `default`; C started with `--only spare` while `spare` is at 99% with a far reset (parked, waiting).
- Trigger: `switch work --all`.
- Expect: stdout "3 session(s) move to work when their turn ends."; A relaunches at once (silent); B after its `turn_ok`; C starts its first launch on `work`.

#### M-02 | P0 | it | XFAIL-C | `--all` with one session blocked by a teammate: the rest move, the blocked one is reported and bounded
- Setup: A idle; B idle with a `teammate` job from its last `Stop`; `SESSIONHOPPER_JOB_WAIT=1`.
- Expect: A moves at once. For B, `status --json` shows `waitingOn == "jobs"`; within 3 s B moves with a prompt that lists the teammate (or a `blocked` event names it).
- Today: nine sessions moved within a second and the tenth waited over 28 h with nothing to see (observed in the field).

#### M-03 | P1 | it | GUARD | `--all --now`: each relaunch gets the prompt its own state needs
- Setup: A busy mid-tool; B idle.
- Expect: `assertResumed` for A's launch 2 (cut reason); `assertSilent` for B's.

#### M-04 | P0 | it | XFAIL-C | Mass limit stop: every session leaves once and none returns
- Setup: L-01 configuration with three sessions on `default`.
- Expect: exactly three `switch` events `default` to `work`; none from `work` to `default` in `quiet`.
- Today: four sessions ping-ponged together until manual `now` moves stopped them (observed in the field).

#### M-05 | P1 | it | GUARD | One session's hold, queue or suggestion never touches another's
- Setup: auto-move on; A runs `hold on`; both see `usage 90`.
- Expect: B moves; A has one launch, no `pending`.

#### M-06 | P2 | it | GUARD | `--all` when every session is already on the target changes nothing
- Setup: two sessions, both on `work`.
- Trigger: `switch work --all`.
- Expect: stdout "No session to move: every live session is on work already."; no `pending` or `ctl` file; one launch each.

#### M-07 | P2 | it | GUARD | Ten sessions moving at once leave a clean log
- Setup: ten idle sessions on `default`.
- Trigger: `switch work --all`.
- Expect: within 10 s ten second launches on `work`; `events.jsonl` has ten `switch` lines and every line parses as JSON; each session's files hold only its own id.

#### M-08 | P2 | it | GUARD | `--all` moves held sessions too
- Setup: A held. `switch work --all`.
- Expect: A moves (the user named the target); its `hold` file stays.

### 2.12 C: crash, kill, stale registry, pid reuse

#### C-01 | P1 | it | GUARD | A SIGKILLed supervisor's session is not listed, not addressable, and skipped by `--all`
- Setup: SIGKILL the supervisor (its record and turn files stay on disk).
- Expect: `status --json` has no such session; `switch work --session <sid>` exits 1 "no live session"; `--all` does not create a `pending` for it.

#### C-02 | P1 | it | XFAIL-S | A stale record whose pid now belongs to another process does not block `--resume`
- Setup: hand-written record for conversation X with `pid` = the test runner's pid; X's transcript exists.
- Trigger: `sessionhopper --resume X`.
- Expect: one launch.
- Today: exit 1 "session X is open in another process. End it there first." (code reading; Session.swift:65; Supervisor.swift:83; Transcripts.swift:250). Protects INV-11.

#### C-03 | P1 | it | GUARD | A really live session cannot be resumed a second time
- Setup: a running session; a second `sessionhopper --resume <sid>`.
- Expect: the second exits 1 with the "open in another process" line; still one stub process.

#### C-04 | P2 | it | XFAIL-S | The same pid rule for Claude Code's own `sessions/<pid>.json`
- Setup: `<profile dir>/sessions/<test pid>.json` naming conversation X.
- Expect: `--resume X` starts (that pid is not a `claude`).
- Today: refused.

#### C-05 | P1 | it | GUARD | Leftover turn files of a dead supervisor do not act on a fresh `--resume`
- Setup: hand-written `X.pending` (to `work`), `X.busy`, `X.killed`; no record.
- Expect: launch 1 on the policy's pick; no move in `quiet`; `assertSilent(1)` (see PD-5 for the owed-work marker).

#### C-06 | P1 | it | GUARD | Child killed from outside: the supervisor exits with 128+signal and cleans up
- Setup: busy turn with an unfinished transcript; SIGKILL the stub pid from `pids`.
- Expect: exit code 137; stderr "ended mid-turn"; no `sessions/<sid>.*` file left.

#### C-07 | P2 | it | GUARD | `/exit` beats a queued move
- Setup: busy turn, `switch work` queued, the stub exits 0 without a `Stop`.
- Expect: exit code 0; one launch.

#### C-08 | P2 | it | DECISION | The session record carries the engine version, and old supervisors are flagged (PD-13)
- Setup: one running session; one hand-written live record (pid = the test runner) with no version.
- Expect: `status --json` shows `record.version` = `HopperInfo.version` for the first; `doctor` warns about the second ("started by an older build; restart it to get the fixes").
- Today: no field. Seven live supervisors still ran pre-1.25.2 behaviour after the fix shipped (observed in the field).

#### C-09 | P2 | it | GUARD | A normal exit removes every session file
- Setup: runs of this suite that end by the stub exiting (codes 0 and 3) and by a park (code 2).
- Expect: no `sessions/<sid>.*` file is left.

### 2.13 X: concurrency and races

J-08 covers late hooks. The stub's slow-exit trap (`trap 'mark term-seen; sleep 1; exit 0' TERM`) makes the in-flight window deterministic.

#### X-01 | P1 | it | GUARD | Two switches before the turn ends: the last target wins, one relaunch
- Setup: three profiles; busy turn; `switch work`; `switch spare`; `turn_ok`.
- Expect: launch 2 on `spare`; one `switch` event.

#### X-02 | P1 | it | XFAIL-S | A switch requested while a move is in flight is executed afterwards or refused, never dropped
- Setup: three profiles; launch 1 has the slow-exit trap; `switch work` on the idle session; at `term-seen` the test runs `switch spare --session <sid>`.
- Expect: either launch 3 on `spare` `soon`, or that second CLI call exits non-zero with "a move is in progress". Never exit 0 followed by nothing.
- Today: exit 0; the `pending` is wiped by the relaunch (Supervisor.swift:187). Protects INV-7.

#### X-03 | P1 | it | XFAIL-S | `switch --cancel` during an in-flight move does not claim success
- Setup: as X-02; at `term-seen` run `switch --cancel --session <sid>`.
- Expect: not both of: stdout contains "Cancelled", and launch 2 runs on `work`.
- Today: both. `pending` stays on disk while `end()` waits for the child, so cancel finds and removes it and prints "Cancelled" (Supervisor.swift:238-244; Session.swift:103-111). Protects INV-6.

#### X-04 | P2 | it | GUARD | Many hooks at once with a queued move
- Setup: `pending` exists; 20 `emit PostToolUse &` in parallel; `wait`.
- Expect: at least one output holds the notice; `warned` exists; every hook exits 0.

#### X-05 | P2 | it | GUARD | Cancelling an engine-queued move says that the engine may queue it again
- Setup: auto-move on; `usage 90` in a busy turn; `switch --cancel`.
- Expect: stdout contains "may queue it again" and "sessionhopper hold on".

#### X-06 | P2 | it | GUARD | A limit stop while a confirmed move waits: it leaves at once with the limit prompt
- Setup: busy turn; `switch work`; `tx api_error`; `StopFailure` rate_limit.
- Expect: launch 2 within 1 s; limit reason; the event keeps source `cli`.

Not automated: two supervisors adopting the same conversation at the same instant (check at Supervisor.swift:83, record written at :205). Review item; a lock file would close it.

### 2.14 S: signals

#### S-01 | P1 | it | GUARD | SIGHUP is forwarded, the supervisor exits, files are cleaned
- Setup: a running session (`mark started`).
- Trigger: SIGHUP to the supervisor.
- Expect: the stub pid is gone; the supervisor exits with the stub's code; no session file is left. Mirrors `testSigtermIsForwardedToClaude`.

#### S-02 | P1 | it | XFAIL-S | SIGTERM during a move ends the supervisor and starts no new child
- Setup: `auth-delay` 2 s; `switch work` on an idle session; when the `auths` log shows the pre-check, SIGTERM the supervisor.
- Expect: the supervisor exits within 4 s; one launch (or a second one that is terminated at once); no stub process left.
- Today: the signal arrives while no child is registered (`ChildBox.terminate` with pid 0 does nothing but set the flag). The loop then spawns launch 2 and `watch` only reaps: the session runs with a supervisor that ignores every control file until a second signal (Supervisor.swift:116, :198, :232, :539-545). Protects INV-11.

#### S-03 | P1 | it | GUARD | SIGINT and SIGQUIT to the supervisor are ignored while Claude Code runs
- Setup: a running session in a busy turn.
- Trigger: SIGINT, then SIGQUIT, to the supervisor pid only.
- Expect: supervisor and stub are still alive after `quiet`; the turn can still end normally (`turn_ok`, then the stub exits 0 and the run returns 0).

#### S-04 | P2 | it | GUARD | SIGTERM while parked and waiting: exit 143, `waiting` removed
- Setup: `--only default` with `default` at 99% and a far reset: the session is parked and waiting (`waiting` exists).
- Trigger: SIGTERM to the supervisor.
- Expect: exit code 143 within 2 s; `waiting` and the record are removed; no stub was started.

#### S-05 | P2 | it | GUARD | SIGTERM while the child is being ended: no relaunch
- Setup: slow-exit trap; `switch work`; SIGTERM the supervisor at `term-seen`.
- Expect: exit 143; one launch.

### 2.15 K: clock and timeouts

Park waits and resets are covered (section 2.0). H-03 covers the kill grace upper bound. New timeouts are tested where they act: J-01 (`JOB_WAIT`), E-01 and E-05 (`BUSY_STALE`), T-02 (`STOP_SETTLE`), R-04 (`TURN_WATCHDOG`), F-05 (`START_WATCHDOG`), F-08 (auth timeout).

#### K-01 | P2 | unit | GUARD | A window stops counting exactly at `resets_at`
- Setup: `ProfileLimits` with a five-hour window at 98% and `resets_at` R.
- Expect: `percent(now: R - 1)` is 98 and `percent(now: R)` is nil; `pick` skips the profile just before R and takes it at R; `nextRoom` returns R (Limits.swift:22, :70-81).

#### K-02 | P2 | it | GUARD | The hook command stays fast
- Setup: a session with a `pending` move; the stub runs twenty `emit PostToolUse` in a row and records the elapsed time.
- Expect: under 2 s in total. Claude Code gives each hook 10 s; a hook that slow loses `Stop`, which is E-05.

#### K-03 | P2 | it | GUARD | The kill grace is honoured from below
- Setup: `trap 'sleep 0.5; mark term-done; exit 0' TERM`; `SESSIONHOPPER_KILL_GRACE=3`; `switch work`.
- Expect: `term-done` exists (not killed early); launch 2 follows.

### 2.16 G: config changes mid-session

Related: L-09 (profile added), O-07 (extra usage off), O-08 (priority), Q-10 (target removed or paused), Q-11c (auto-move turned off).

#### G-01 | P1 | it | GUARD | A threshold change applies at the next evaluation
- Setup: suggest threshold 95; `usage 90`; `quiet` (no suggestion); set it to 85.
- Expect: a `suggest` event within 2 evals.

#### G-02 | P1 | it | GUARD | Turning auto-move on turns an open suggestion into a queued move
- Setup: auto-move off; `usage 90`; a `suggest` file exists.
- Trigger: `config auto-move on`.
- Expect: `suggest` removed, `pending` with trigger `auto` within 2 evals, then launch 2 (Supervisor.swift:303-306).

#### G-03 | P1 | it | GUARD | A changed continue-prompt template is used by the next relaunch
- Setup: change `continuePrompt` after launch 1 started; cut-in.
- Expect: `h.prompt(2)` uses the new text.

#### G-04 | P2 | it | GUARD | Removing the current profile from the config neither crashes nor moves the session
- Setup: remove `default` from `config.json` mid-session; `quiet`; then `switch work`.
- Expect: one launch during `quiet`; then launch 2 on `work`.

#### G-05 | P2 | it | XFAIL-S | An unreadable config at relaunch time does not end the session
- Setup: `switch work` queued in a busy turn; the test writes garbage into `config.json`; `turn_ok`.
- Expect: the session is still running afterwards (on `default` or `work`), and stderr names the config problem.
- Today: the child is ended, the empty config has no target, and the session parks with exit 2 (Supervisor.swift:117-140).

#### G-06 | P2 | it | GUARD | Turning move-now on mid-turn cuts in at the next evaluation
- Setup: auto-move on; busy turn at `usage 98` with a queued `auto` move; set `moveNowAtHard`.
- Expect: launch 2 within 2 evals, trigger `hard`.

### 2.17 SC: scheduled tasks, loops, wakeups

#### SC-01 | P0 | it | XFAIL-S | Idle move with scheduled wakeups: the relaunch restores them and a turn starts
- Setup: one full turn whose `Stop` carries `"session_crons":[{"id":"c1","schedule":"*/10 * * * *","recurring":true,"prompt":"check the build"}]`. `switch work`.
- Expect: `h.prompt(2)` holds "check the build" and the CronList instruction; it is the schedules-only variant (no "Redo the interrupted step"); `assertResumed(2)`.
- Fixed (idle guard release): the schedules-only prompt now goes with every relaunch that has crons, not only after a park (`schedulesOnly = !crons.isEmpty`, Supervisor.swift). IG-34 in the guard list; the guard skips sessions with crons and relies on this.
- Was: an idle move sends no prompt, so a self-paced `/loop` or a wakeup dies with the old process and the session never wakes again (code reading; Supervisor.swift:180-185). A session that sleeps between loop iterations is idle most of the time, so it is the most likely one to be moved this way. Protects INV-3.

#### SC-02 | P1 | it | GUARD | A cut-in move lists the scheduled tasks in its prompt
- Setup: SC-01's `Stop`, then a new busy turn and `switch work --now`.
- Expect: the prompt has "Scheduled tasks before the move" and the cron line.

#### SC-03 | P1 | it | XFAIL-S | Park, wait for the reset, relaunch: scheduled wakeups are restored too
- Setup: `--only default`; `SESSIONHOPPER_RESET_SLACK=0`; SC-01's `Stop`; `usage_at 98 <now+3>`; `turn_ok` again with the same crons.
- Expect: launch 2 after the reset carries the schedules-only prompt.
- Today: silent.

#### SC-04 | P2 | unit | XFAIL-S | `SubagentStop` refreshes the scheduled-task list as well
- Setup: `crons` holds one line from an earlier `Stop`.
- Trigger: `handle(SubagentStop)` with `session_crons: []`, then with one entry.
- Expect: `crons` is removed, then rewritten to that entry (docs: `SubagentStop` carries both arrays, scoped to the parent session). One acceptable mechanism; drop it if the fix goes another way.
- Today: `SubagentStop` is not handled (HookHandler.swift:58-85).

### 2.18 LV: live contract (real `claude`, opt-in)

These record the Claude Code facts the stub imitates. Each run stores what it saw (hook payload, transcript tail) as a fixture, so the stub and the unit tables stay honest when Claude Code changes. Temp state dir, mocked limits, haiku, a few cents. `Scripts/live/interactive-swaps.py` (idle moves across every profile) and `run-swaps.sh` (`run` path) already exist and stay.

#### LV-01 | P0 | live | CONTRACT | A positional prompt after `--resume` fires `UserPromptSubmit` and starts a turn
- Setup: mocked limits, two profiles. Start a session on p1, send a prompt that runs a 20 s shell command, and run `switch p2 --now` while it runs.
- Expect: on p2 our hook receives `UserPromptSubmit` whose prompt starts with `[sessionhopper]`; the transcript gains that user record, then an assistant record. Fixture: the hook payload and those records. Basis of the "resumed" assertion.

#### LV-02 | P0 | live | CONTRACT | Esc fires no `Stop`
- Setup: send a prompt that runs a 30 s shell command; press Esc after 5 s; wait 10 s.
- Expect (record): whether `Stop` or `StopFailure` reached our hook (docs say neither); whether `busy` still exists; the transcript's last main-thread record. Fixture: the transcript tail. Basis of E-01 to E-03.

#### LV-03 | P0 | live | CONTRACT | Tool hooks inside a subagent carry the parent `session_id` plus `agent_id`
- Setup: a prompt that starts one foreground subagent making two tool calls, then one background subagent.
- Expect (record): each `PostToolUse` from inside a subagent has the parent's `session_id` plus `agent_id` and `agent_type`; the main thread's own `PostToolUse` has neither. Fixture: both payloads. Basis of W-03, W-04, T-03.

#### LV-04 | P0 | live | CONTRACT | What `background_tasks` shows over a job's life
- Setup: in one session start a background shell (`sleep 20`), a background subagent that finishes in about 10 s and, if agent teams are on, one teammate. End the turn. Wait for each to finish, then send one more prompt.
- Expect (record): `background_tasks` in the first `Stop`; the `SubagentStop` payload when the subagent ends, and whether its `background_tasks` still lists that subagent; whether any hook fires when the shell ends while the session is idle; the teammate's `status` over time. Fixture: every payload. Basis of J-01 to J-05.

#### LV-05 | P0 | live | CONTRACT | Wind-down end to end with the real model
- Setup: mocked limits, auto-move off. Prompt: a three-step task, each step a 10 s shell command, step three prints a token. During step one run `switch p2`.
- Expect: the notice arrives on a main-thread hook; the turn ends; the session moves; a continue prompt arrives; the final answer on p2 holds the token. Until W-01 is fixed this fails exactly as class 1 does: it is the live reproduction, then the live regression.

#### LV-06 | P1 | live | CONTRACT | First move onto a profile never used in this folder, and onto a never-used profile
- Setup: (a) a profile created by `profiles add` and logged in, never opened interactively. (b) a used profile, in a folder it has never seen. Move an idle session there, then a session cut mid-turn.
- Expect (record): which screen appears (trust, onboarding, account, key approval); whether `SessionStart` fires before it; whether the positional prompt is submitted once the screen is answered. Basis of F-05, F-06.

#### LV-07 | P1 | live | CONTRACT | An API error turn: hooks and transcript
- Setup: a gateway profile with a fake key, `CLAUDE_CODE_MAX_RETRIES=1`; move a session there with `--now` mid-turn.
- Expect (record): the `StopFailure` payload (`error`, `error_details`); the transcript's last records (is there an `isApiErrorMessage` record, is there a stop marker after it). Fixture: both. Basis of E-06, R-06, T-06.

#### LV-08 | P1 | live | CONTRACT | When Claude Code writes "No response requested."
- Setup: cut a session mid-tool (`switch --now`). Variant 1: let the relaunch take the continue prompt. Variant 2: resume the cut conversation with a plain `claude --resume <id>` and quit before typing.
- Expect (record): whether and when "No response requested." is written in each variant. Basis of R-03.

#### LV-09 | P1 | live | CONTRACT | What survives `--resume`: session crons, `/loop`, wakeups, `/goal`
- Setup: by prompt, create a session cron, a self-paced `/loop` and a `/goal`; end the turn; move the idle session.
- Expect (record): `session_crons` in the last `Stop`; after the move, what `CronList` shows and whether the loop and the goal are still active. Basis of SC-01 and of the schedules-only wording.

#### LV-10 | P1 | live | CONTRACT | A blocking `Stop` hook: record order and `stop_hook_active`
- Setup: pass a second `Stop` hook through `--settings` that blocks once with "say one more word".
- Expect (record): the `Stop` payloads our hook sees (`stop_hook_active` false, then true); the transcript records written between them; whether `UserPromptSubmit` fires for the continuation. Basis of T-02.

#### LV-11 | P1 | live | CONTRACT | Inputs that fire `UserPromptSubmit` without a `Stop`
- Setup: in an idle session type `/cost`, then `! echo hi`, then `/compact`.
- Expect (record): for each, whether `UserPromptSubmit` and `Stop` fire and whether `busy` is left set. The suggestion text tells users to type `! sessionhopper switch`, so this decides whether confirming a move can block that same move.

#### LV-12 | P2 | live | CONTRACT | Does an idle session's status line repeat old `rate_limits`
- Setup: two sessions on one profile; send three prompts in one; leave the other idle and visible.
- Expect (record): the `rate_limits` each status-line call receives, with times: does the idle session repeat its old numbers? Basis of L-08.

#### LV-13 | P2 | live | CONTRACT | Real `claude` on SIGTERM
- Setup: a session with a background shell (`sleep 600`) and a running tool call; SIGTERM the `claude` pid.
- Expect (record): seconds until exit (against the 10 s grace); whether the background shell is still alive; whether the transcript's last line is complete JSON.

### 2.19 OP: other move paths (gaps only)

#### OP-01 | P2 | it | XFAIL-S | Panel sessions: `switch --now` promises "within a second" but moves only at a turn end
- Setup: a panel session (stream-json through `PanelWrapper`) in the middle of a message.
- Trigger: `switch work --now --session <sid>`.
- Expect: the CLI says what will happen for a panel session (a move at the turn end), or the panel really cuts in within a second.
- Today: stdout says "Claude Code restarts there within a second" (main.swift:293-294), while `PanelWrapper.turnEnd` treats `ctl` like `pending` and `move` refuses while a message is handled (PanelWrapper.swift:216-229, :259-261).

#### OP-02 | P2 | it | GUARD | Panel: a queued move is deferred while a message is being handled, and done at the next turn end
- Setup: a panel session; `switch work` queued; a new user message arrives before the current turn ends.
- Expect: no move while that message is handled; the move is done at the next turn end; the `switch` event has trigger `confirm`. Extends `PanelTests.testAConfirmedSwitchMovesAtTheTurnEnd`.


### 2.20 IG: idle guard

The guard wakes a session whose request is not marked finished and that went quiet: an `asyncRewake` hook (the waiter) exits 2 on the supervisor's say-so; without a waiter (Claude Code older than 2.1.345) the nudge is a same-profile relaunch. Stub knobs: `SESSIONHOPPER_GUARD_IDLE` (seconds), `_GUARD_JITTER`, `_GUARD_SPACING`, `_GUARD_TAKE_WAIT`, `_GUARD_POLL`, `_GUARD_NUDGES`. "Must not nudge" = a sync point, `h.quiet(10)` with idle 2 s, then the assert; "a nudge happens" = `h.waitFor(..., timeout: 30)`. The stub plays the live contract (`Scripts/live/guard-contract.py`): see `Harness.stubLib`, `waiter`, `wake_turn`, `prompt_as`.

#### IG-01 | P0 | it | GUARD | An armed idle session is woken in place, not relaunched
- Setup: a typed prompt, a finished turn.
- Expect: the waiter exits 2; the wake text starts `[sessionhopper] guard` and names `guard done` and `guard wait`; event `guard_nudge` with detail `wake`; one launch.
#### IG-02 | P0 | it | GUARD | `guard done` / `guard wait` silence the session; `status` shows it
- Expect: state and note in `guard status --json`, `status --json` (`sessions[].guardState`) and the status line `, guard: done (tests fixed)`; events `guard_done` / `guard_wait`; `guard off` then `guard on` return to the earlier state.
#### IG-03 | P0 | it | GUARD | A new typed prompt re-arms a done session
- Setup: `guard done` right after the first turn. Expect: no nudge for 10 s; a later typed prompt arms it (note cleared) and a nudge follows.
#### IG-05 | P0 | it | GUARD | No prompt yet: a fresh or resumed session is never nudged (also with an armed guard file left by a dead supervisor)
- Expect: state `unarmed`, no nudge after 10 s, for a new launch and for `--resume`.
#### IG-06 | P0 | it | GUARD | Arming by prompt source
- Setup: a done session. Expect: `[sessionhopper] ...`, a task report, a cron fire and a `/loop` fire leave it `done`; a peer message and a typed prompt arm it. Decided from the transcript record of the hook's `prompt_id`, not from the text. The peer record shape (`origin.kind: peer`) was confirmed live (`Scripts/live/guard-contract.py`, session P).
#### IG-07 | P0 | it | GUARD | Three checks, then one give-up and one alert, then silence
- Expect: three `guard_nudge` with three different texts, one `guard_giveup` and one `guard` alert, nothing for 10 s after; a typed prompt starts over.
#### IG-08 | P0 | it | GUARD | Never during a turn
- Setup: a prompt, no Stop. Expect: no nudge after 10 s.
#### IG-09 | P0 | it | GUARD | Background jobs or session crons at the last Stop: no nudge
#### IG-10 | P0 | it | GUARD | The move machinery wins
- Expect: a queued move fires as today with no nudge before it; a hold or a paused profile means no nudge.
#### IG-11 | P0 | it | GUARD | Cost rules
- Expect: no nudge at usage over the suggest threshold, on extra usage, or on an API-key profile.
#### IG-12 | P1 | it | GUARD | A limit stop gets no nudge; a plain API-error stop does
#### IG-14 | P0 | it | GUARD | No live waiter: one same-profile relaunch with the guard prompt
- Expect: `guard_nudge` detail `relaunch`, launch 2 on the same profile, a `[sessionhopper] guard` prompt, at most one per request, no `switch` event.
#### IG-16 | P1 | it | GUARD | The last launch had no SessionStart: no guard relaunch
#### IG-17 | P1 | it | GUARD | Transcript activity resets the idle clock
#### IG-18 | P1 | unit | GUARD | Sleep does not count as idle, and a detected sleep resets the idle base
#### IG-19 | P1 | it | GUARD | Three idle sessions: nudges at least `GUARD_SPACING` apart (lock on `guard-last`)
#### IG-20 | P0 | it | GUARD | Guard off: `config guard off` injects nothing; `guard off` in the session stops nudges, `guard on` restores them
#### IG-21 | P0 | it | GUARD | Out of scope: `-p`, `--input-format` and a session whose stdin is not a terminal get no waiter entry, no scope flag, no guard file (`run`, `delegate` and the panel never call `settingsJSON`); a version probe that fails is retried at the next launch
#### IG-22 | P0 | it | GUARD | Waiter hygiene: a newer waiter replaces the older (exit 0); each wake is taken by exactly one waiter; no session files left after exit
#### IG-23 | P0 | it | GUARD | A move queued between the claim and the wake's UserPromptSubmit waits for the wake turn's Stop
#### IG-24 | P1 | it | GUARD | `/clear` starts unarmed, and the next request in the new conversation arms it
#### IG-25 | P0 | it | GUARD | Esc ended the turn: no nudge until the next prompt
#### IG-26 | P1 | unit | GUARD | `settingsJSON` adds the waiter only when asked; off is byte-identical
#### IG-27 | P1 | unit | GUARD | `IdleGuard.decide` rule table and the `promptOrigin` table (including tool results that share the prompt id)
#### IG-28 | P0 | it | GUARD | A guard relaunch that exits at once: one same-profile retry, no profile block, the session lives
#### IG-29 | P0 | it | GUARD | Claude Code older than 2.1.345 or of unknown version: no waiter in argv; the nudge is a relaunch
#### IG-30 | P0 | it | GUARD | A wake claimed but never delivered: counted, no relaunch, no second wake; a queued move fires after `GUARD_TAKE_WAIT`
#### IG-31 | P0 | it | GUARD | A wake written while a turn runs is dropped and never claimed
#### IG-32 | P1 | it | GUARD | `config guard-idle`: floor 2, default 20, round-trips through `config`
#### IG-33 | P1 | unit | GUARD | The three check texts differ, each starts `[sessionhopper] guard`, puts the hard rule for an open question (`guard wait`, do not act) before any "continue", names both commands and says to ignore it mid-request
#### IG-35 | P0 | it | GUARD | A moved session is still guarded: the new launch goes idle and its own waiter wakes it
- Setup: a typed prompt, `switch work`, launch 2 resumes silently. Expect: no nudge before the move, `guard_nudge` detail `wake` on launch 2, two launches, state still `armed`.
#### IG-36 | P0 | it | GUARD | A wake Claude Code holds and never delivers ends in one give-up and one alert, never a relaunch
#### IG-34 | P0 | it | GUARD | An idle move with crons carries the schedules-only prompt (same test as SC-01, fixed)

Live, opt-in (not automated here): rerun `Scripts/live/guard-contract.py` (LG-01..LG-09 and the peer probe) on each Claude Code update; still open: trust dialog on `--resume` (LV-IG7), SIGKILL of claude, typing during a wake.

### 2.21 P: the engine's move questions (suggestions)

#### P-01 | P1 | unit | GUARD | What the engine does with the open question
- Expect: the same question stays (so a Not now holds); a changed target or reason replaces it; one the policy no longer makes (`threshold`, `paused`, `better`) is withdrawn, dismissed or not; a `limit` or `login` question is never touched.
#### P-02 | P1 | unit | GUARD | Going back up is `better`, and only while the target has room
- Expect: a pay-per-use session with a subscription under its suggest threshold gets a suggestion with reason `better`; the same subscription over the threshold gets none; a same-priority peer near its limit is a plain `threshold` question.
#### P-03 | P1 | unit | GUARD | The words of a `better` question carry no usage figure
- Expect: "<to> has room again. This session runs on <from> (pay per use | extra usage | fallback)." in the hook text and `status`; ordinary questions keep their wording.
#### P-04 | P1 | unit | GUARD | The pop-up and the menu-bar card say "room again" for `better`
- Expect: title "<to> has room again", detail "Continue … on <to> instead of <from> (pay per use)?", no usage badge, state word ROOM AGAIN.
#### P-05 | P0 | it | GUARD | A go-back-up question follows the target's usage
- Setup: a session moved to an API-key profile with `switch --now`; both subscriptions over the suggest threshold. Expect: no question; usage drops: a `better` question (detail `pay per use`); usage rises again: withdrawn; drops again and the question is dismissed: it stays dismissed until withdrawn.
---

## 3. "Resumed the work": the assertion, and the harness it needs

### 3.1 Definition

**Stub tier, `assertResumed(n, reason:)`.** All four must hold for launch n of the session:

1. **Asked to resume.** The argv of launch n (captured without loss, HX-1) holds `--resume <conversation id>` and exactly one positional element that starts with `[sessionhopper] `. It is the last element.
2. **Asked the right thing.** That prompt is the expected variant (table 3.2: each variant has one marker phrase), lists the expected job and cron lines, and has no `{placeholder}` left.
3. **A turn started.** The stub's hook journal (HX-2) has `UserPromptSubmit` for launch n. The stub emits it through `submit_owed` only when it really received a prompt, so this cannot pass by accident. The engine saw it too: `sessions/<id>.busy` appears after the `up-n` marker (later also a `resumed` event).
4. **Not reported stalled.** No `stalled` event for the session within `quiet` after step 3.

**`assertSilent(n)`.** The argv of launch n has no element that starts with `[sessionhopper]`, and the journal has no `UserPromptSubmit` for launch n before the scenario's own first prompt.

**Live tier.** After the `switch` event: the transcript gains a `user` record whose text starts with `[sessionhopper]`, then an `assistant` record within 120 s; `busy` appears and clears. For LV-05 also: the final answer holds the token that only the last step of the task produces.

**"Told to wind down"** (the discriminator between W-01 and W-02): `warned` existed for a `pending` that is not a park at the moment the hand-off began.

### 3.2 When a relaunch carries a prompt

"Today" shows where the engine differs. Order when several rows apply: login, limit, API error, cut, wind-down, schedules-only. Job and cron blocks are appended to any variant. Row 10 (the user interrupted the turn) overrides rows 2, 4 and 9; row 3 still applies, because wakeups must be restored whoever stopped the turn.

| # | Situation at the relaunch | Prompt | Variant (marker) | Today |
|---|---|---|---|---|
| 1 | Idle hand-off, no notice delivered, no schedules | no | | no |
| 2 | Idle hand-off after the wind-down notice | **yes** | wind-down ("carry on from where you stopped") | **no** (W-01) |
| 3 | Idle hand-off, scheduled wakeups existed at the last `Stop` | **yes** | schedules-only (restore, then nothing else) | yes (SC-01, fixed) |
| 4 | Cut mid-turn by `now` or `hard` | yes | cut ("in the middle of your work") | yes |
| 5 | Turn over, jobs still running, move by `now`/`hard` or after `JOB_WAIT` | yes | cut, with the job list | yes for now/hard; never moves otherwise (J-01) |
| 6 | Turn died on a rate limit | yes | limit | yes |
| 7 | Turn died on a login error | yes | login | yes |
| 8 | Turn died on another API error | yes | API error (no limit wording) | says "usage limit" (R-06) |
| 9 | Transcript shows an unfinished turn that the hooks missed | yes | cut | yes |
| 10 | Last turn interrupted by the user, whatever `busy` says | **no** | | prompt when `busy` is stale and the move cuts in (E-03) |
| 11 | The previous relaunch owed a prompt and no turn started | **yes** | as owed | only if the transcript still looks unfinished (R-02, R-03) |
| 12 | Park, wait, relaunch | as the state at the park (rows 1 to 4) | | row 3 fails (SC-03) |
| 13 | Fallback to the previous profile after a failed move | what was owed | | no fallback (F-01) |
| 14 | No transcript yet (moved before the first prompt was saved) | the original first prompt, with `--session-id` | | prompt dropped (R-08) |
| 15 | Fresh supervisor, user ran `--resume` | no | | no |
| 16 | Fresh supervisor, an owed-work marker exists (PD-5) | yes | as owed | no (R-10) |

### 3.3 Harness extensions

Additive, or behind a flag file: the 77 existing integration tests keep `N`, `launches`, `hook-out`, `pids` and today's stub behaviour.

| ID | Extension | Detail |
|---|---|---|
| HX-1 | Lossless argv per launch | The stub writes `argv-<sid8>-<SN>` with NUL-separated arguments. Swift: `h.argv(n, session:)`, `h.prompt(n)` (the last positional that starts with `[sessionhopper]`, with its newlines), `h.profileDir(n)`. Today's `launches` line flattens newlines and joins arguments with spaces, so the prompt text and its position cannot be asserted exactly. |
| HX-2 | Hook journal | `emit` appends `<sid8> <SN> <event>` to `hooks.log` and stores each hook's stdout in `hook-out.d/<seq>-<SN>-<event>`. `hook-out` stays as it is. Swift: `h.hooks(n)`, `h.hookOutput(n, "PostToolUse", index)`. |
| HX-3 | Several sessions | `SN` = launch number of this supervised session, counted per `SESSIONHOPPER_SESSION_ID` in a counter file, so it keeps counting after `/clear` changes the conversation id. Per-launch files and `sf` use that same id. `N` keeps its global meaning. The child inherits the supervisor's environment, so a test passes `ROLE=A` through `extraEnv` and one scenario file branches on it. Swift: `h.start(args, extraEnv:) -> Running`, `h.wait(running, timeout:) -> Result`. |
| HX-4 | Transcript writer | `tx user [text]`, `tx reply`, `tx tool_use`, `tx tool_result`, `tx interrupt`, `tx api_error`, `tx no_response`, `tx stop_summary`: one JSON line each, in the shape the unit table uses (`ResumePromptTests`), appended to the conversation's transcript. `tx_for <id> …` for the conversation after `/clear`. |
| HX-5 | Turn helpers | `boot` = `emit SessionStart` (source `startup` or `resume`), output kept out of `hook-out`. `turn_ok` = `tx reply; emit Stop ',"background_tasks":[]'`. `submit_owed` = if the launch received a `[sessionhopper]` prompt: `tx user "<prompt>"; emit UserPromptSubmit`, then `mark submitted-<SN>` only if the session's `busy` file now exists (the engine saw the turn); returns 1 otherwise. `turn_fail [error]` = `tx api_error; emit StopFailure` (flake rule 8). |
| HX-6 | Sync, not sleep | `mark <name>`, `wait_file <path> [secs]`, `wait_gone <path> [secs]` (50 ms steps; on timeout the stub exits 97 so a lost sync is loud). The stub touches `up-<sid8>-<SN>` before the scenario runs. `sf <ext>` prints the path of a session file. Swift: `h.waitFor("what", timeout: 10) { … }`, `h.quiet()` (2 s, only after a sync point), `h.status()` (decoded `status --json`), `h.files(sid)`. |
| HX-7 | Stub modes | Blocked start: flag `no-boot` and a scenario that emits nothing (a dialog before any hook). Resume fails: `exit 1` at once. Honest resume, only with the flag file `honest-resume` (like `no-transcript` today): with `--resume <id>`, when no `<id>.jsonl` exists under the launch's own `projects/`, print "No conversation found" and exit 1. Ignore TERM: `trap '' TERM`. Slow exit: `trap 'mark term-seen; sleep 1; exit 0' TERM`. Slow auth: file `auth-delay` holds seconds to sleep in the `auth` branch (after the `auths` log line). |
| HX-8 | Usage and context | `usage_at <pct> <resets_epoch>`; `set_limits <profile> <pct> [resets]` (writes the limits file directly); `emit_sub <Event> '<extra>'` = `emit` with `"agent_id":"sub1","agent_type":"general-purpose"`. |
| HX-9 | Profiles | `h.addProfile("spare", shareProjects: true)`, `h.addGateway("gw", keyFile:)` (the key file path is always inside the sandbox, present or missing: a gateway profile without `keyFile` reads the real login Keychain on macOS), `h.limits("work", five: 98, resets:)`. |
| HX-10 | Environment capture | The stub writes `env-<sid8>-<SN>` with `CLAUDE_CONFIG_DIR`, `SESSIONHOPPER_*`, `CLAUDE_CODE_*`, `CLAUDECODE`, `ANTHROPIC_*` names (values only for the non-secret ones). Swift: `h.env(n)`. |
| HX-11 | Expected failure | `knownBug("<ID>", "<ref>") { … }`, section 3.5. |
| HX-12 | One place for new names | `QANames.swift` in the test target holds the event types, status keys and env knobs of section 3.4 as strings. Red tests compile today; a rename is one edit. |
| HX-13 | Timeouts per scenario | A scenario sets the knobs it needs through `extraEnv`. Harness defaults stay at production values so the existing tests keep testing production timing. |

Two follow-ups when fixes land. (1) New event types break the exact event-list asserts in five existing tests (`HandOffTests.swift` lines 64, 80, 180, 212, 416); change them to filter by type first. (2) When the start watchdog exists, the stub must run `boot` by default; `testParkBeforePaidUsageAtTurnEnd` asserts `hook-out` is empty, which is why `boot` writes elsewhere.

### 3.4 Proposed observables

Names are proposals. They exist so black-box red tests can be written now.

| Kind | Name | Meaning |
|---|---|---|
| Event | `queued` | a move or park was queued (`to`, `trigger`, `source`) |
| Event | `cancelled` | a queued move was dropped; `detail`: `user`, `replaced`, `hold`, `stale`, `target_unavailable` |
| Event | `blocked` | a queued move has waited past the report time; `detail` names the reason and the jobs |
| Event | `stalled` | a relaunch did not come up or did not take its prompt; `detail`: `no_session_start`, `no_turn` |
| Event | `resumed` | first `UserPromptSubmit` after a relaunch that carried a prompt |
| Event | `relaunch_failed` | the child exited right after a move; followed by `switch` with trigger `fallback` |
| Event | `move_guard` | the engine stopped moving a session (burst, or a blocked profile); `detail` says which |
| Status | `pendingSince`, `waitingOn` (`turn`, `jobs`, `transcript`), `stalledSince`, `record.version` | on each session in `status --json`; one phrase each in plain `status` |

| Knob (seconds) | Recommended default | Stub tests use | Scenarios |
|---|---|---|---|
| `SESSIONHOPPER_JOB_WAIT` | 600 | 1 | J-01, J-07, M-02 |
| `SESSIONHOPPER_BUSY_STALE` | 20 | 0.5 | E-01, E-02, E-05, E-06 |
| `SESSIONHOPPER_STOP_SETTLE` | 3 | 0.5 | T-02 (drop the knob if the fix uses another signal) |
| `SESSIONHOPPER_START_WATCHDOG` | 45 | 1 | F-05, F-01 |
| `SESSIONHOPPER_TURN_WATCHDOG` | 90 | 1 | R-04, R-05 |
| `SESSIONHOPPER_LIMIT_COOLDOWN` | 3600 when no reset is known | default | L-01, L-02, M-04 |
| `SESSIONHOPPER_USER_TARGET_GRACE` | 600 | default | L-03, L-04 |
| `SESSIONHOPPER_AUTH_TIMEOUT` | 15 (today's constant) | 1 | F-08 leaves `it-slow` once this exists |

### 3.5 Expected failures that stay green and flip when fixed

- Red tests come before fixes and Swift compiles the whole test target. So every `XFAIL` and `DECISION` test either calls today's API (the unit ones: `HookHandler.handle`, `Control`, `Sessions.find`, `StatusLineBridge.run`, `Transcripts.turnFinished`, `LaunchPlan`) or asserts from outside (files, `events.jsonl`, argv, stdout, exit code) with names from `QANames.swift`. F-06 is the one scenario that cannot be red first.
- `knownBug(id, ref) { body }`: on Apple platforms it wraps `XCTExpectFailure` in strict mode. The suite stays green while the bug exists; the day the body passes, the test fails with "expected failure did not happen", which forces removing the wrapper in the commit that fixes the bug. On Linux, check whether the toolchain's XCTest has `XCTExpectFailure`; if it does not, the helper throws `XCTSkip` there and the macOS job is the one that sees the flip.
- A red test must fail fast and cleanly: waits inside `knownBug` use a 3 s deadline, and any scenario that can loop has a launch cap (`[ "$SN" -ge 6 ] && exit 0`), so the bug shows as a wrong count and not as the 20 s run timeout.
- Test names carry the ID: `test_J01_jobThatNeverEndsCannotHoldAMove`.
- First-run rule. The 48 `XFAIL-S` labels and the 73 `GUARD` labels are readings, not results. On the first run: an `XFAIL-S` that passes becomes `GUARD`, or its scenario is corrected in this plan with the reason; a `GUARD` that fails is a finding and gets a new ID (or the scenario is corrected, with the reason). Nobody edits a test's assertions just to make it match its label.

---

## 4. The bug classes: what correct looks like

Design intent only. Each rule names the scenarios that assert it.

### 4.1 Confirmed classes (field)

**Class 1. A move at a turn end after the wind-down notice, then nothing.**
- 1a. If the agent received the wind-down notice for a move (not a park) and that move is carried out, the relaunch carries a continue prompt and a turn start is observed (W-01, LV-05).
- 1b. That prompt is its own variant. It does not order a redo or a restart of jobs. It says the move is done and to carry on from where the agent stopped; if the agent had already finished, it answers in one line and stops.
- 1c. Only the main agent receives the notice. A hook that carries `agent_id` neither gets it nor uses it up (W-03, W-04).
- 1d. If the move is cancelled or dropped after the notice, the agent is told once (Q-07). A later move is announced again (Q-08).
- Alternative for the maintainer: PD-1.

**Class 2. A queued move blocked without end (jobs, and the stale busy flag).**
- 2a. The job list is "as of a time". It is refreshed on `Stop` and on `SubagentStop` (J-02, J-03).
- 2b. Jobs delay a move for at most `JOB_WAIT` after the turn ended. Then the move runs and the prompt lists the jobs as cut off (J-01, M-02). A limit-stop or login-stop move does not wait for jobs at all, because the turn can never end normally again on that profile (J-06). A park waits at most `JOB_WAIT` (J-07).
- 2c. While it waits, `status` says on what, and after a minute an event says it too (Q-03).
- 2d. The `busy` flag is believed only while the transcript does not contradict it. A flag older than the transcript's deciding record (user interrupt, API error, or a reply with its stop marker) is ignored after `BUSY_STALE`. A flag newer than that record is a turn that just started and always wins (E-01, E-02, E-05, E-06 against T-01).
- 2e. A turn the user interrupted is never resumed by a prompt (E-03).

**Class 3. limit_stop and hard ping-pong.**
- 3a. A limit or login stop on P that P's usage sample does not explain records a block of P for that session: until P's next known reset when a window is live, else `LIMIT_COOLDOWN`. While it lasts, P has no room for that session's automatic decisions (pick, go back up, auto). An explicit user move to P is allowed and clears it. A completed turn of that session on P clears it (L-01, L-02, M-04).
- 3b. The urgent branch obeys every guard the non-urgent branches obey: the user's named target, the user's queued move, the block (L-03, Q-05).
- 3c. A user's named target stays protected when a limit stop retags the move (L-04).
- 3d. Burst guard: after three engine moves in five minutes the engine stops moving that session, asks, and alerts (L-05).
- Details for the maintainer: PD-3, PD-9, PD-11.

**Class 4. The relaunch writes nothing until the next relaunch.**
- 4a. "A prompt is owed" is recorded before the relaunch wipe and cleared only by the first `UserPromptSubmit` of a launch that carried the prompt. Until then every relaunch carries it (R-02, R-03).
- 4b. Two watchdogs: `SessionStart` within `START_WATCHDOG` of every relaunch; when a prompt is owed, `UserPromptSubmit` within `TURN_WATCHDOG`. On expiry: `stalled` event, `status`, an alert (R-04, F-05). What happens next is PD-4.
- 4c. A child that exits non-zero right after a move is a failed move, not the end of the session: return to the previous profile (F-01).
- 4d. Check before ending the child: the target exists, is logged in, shares `projects/` (F-02, F-03, F-04). Pre-flight for first-use screens: PD-6.
- 4e. Old supervisors keep old behaviour after an upgrade: make them visible (C-08, PD-13).

**Class 5. Limit stop, then a suggestion only, for 10 to 96 hours.** A product decision (PD-7, L-07). Independent of it: the "no park after a limit stop" protection must end with the next normal turn (L-06), and a limit stop is always logged and handled (L-16). Note for PD-7: today the outcome depends on timing. A limit stop with a park already queued parks, waits for the reset and comes back by itself; one without asks and waits for ever (Supervisor.swift:238 runs before :246).

**Code-reading findings.** A fresh `--resume` sends no prompt by default; a marker for owed work is PD-5 (R-09, R-10). Scheduled wakeups are restored after any move, idle or not (SC-01, SC-03).

**Section 7 (stale registry).** "Live" means the pid is alive and is the process that wrote the record (compare its start time with the record, or hold a lock). A reused pid never blocks a resume (C-02, C-04).

**Field observation (stale job list in the prompt).** The list in the prompt is current (rule 2a) or is introduced as possibly out of date. A job a later hook reported finished is never listed; a job started in the cut turn is listed when a hook reported it (J-04, J-05).

### 4.2 Suspected classes found while reading the code

Each has a red scenario; the first run confirms or clears it.

| | Suspected defect | Scenarios |
|---|---|---|
| A | A request written while a move is in flight is wiped by the relaunch; the CLI said yes | X-02 |
| B | `--cancel` during the kill wait reports success while the move goes on | X-03 |
| C | SIGTERM between two children leaves a running child with a supervisor that ignores every control file | S-02 |
| D | The child is ended before the target is known to work: dead login, no shared history, nowhere to go, unreadable config | F-02, F-03, F-04, Q-09, H-02, G-05 |
| E | Launch-time copies of the config decide until the next relaunch: new profile, extra usage, priority | L-09, O-07, O-08 |
| F | The limit-stop flag of a launch is never cleared: park-before-paid stays off | L-06 |
| G | Hooks of the dead child land after the wipe and block the new launch | J-08 |
| H | A turn that continues after `Stop` (another Stop hook, `/goal`) is cut by a queued move and resumed silently | T-02, T-03 |
| I | The first prompt is dropped when a move happens before the transcript exists | R-08 |
| J | The urgent branch ignores the user's queued target | Q-05 |
| K | After `/clear` the turn-end check reads the old transcript | T-05 |
| L | The limit-stop move and the park wait on the job list like any other move | J-06, J-07 |
| M | Smaller: wrong reason text (R-06), ambiguous `--session` prefix (Q-13), corrupt control file (Q-15), stale engine-queued moves (Q-10, Q-11), hold keeps a limit-stop move (O-10), slow auth read as logged out (F-08), spawn failure without a resume line (F-09), long transcript tail (T-08), job and cron details (J-10, SC-04), panel `--now` (OP-01) |

### 4.3 Open product decisions for the maintainer

Tests assert the recommended default until the maintainer decides otherwise.

| PD | Question | Recommended default | Scenarios |
|---|---|---|---|
| PD-1 | After the wind-down notice, what brings the work back? | Keep the notice and send the wind-down prompt after the move. The alternative is a notice that only informs and does not ask the agent to stop early; then nothing is owed, but a long turn delays the move. | W-01, W-04, Q-07 |
| PD-2 | How long may background jobs hold a queued move, and what then? | 10 minutes after the turn ended, then move and list the jobs as cut off. No wait for limit and login stops. Warn at `switch` time when the session leads teammates. `--now` stays the manual override. | J-01, J-06, J-07, J-11, M-02 |
| PD-3 | The block after an unexplained limit stop: scope, length, what clears it; burst numbers | Per session and profile; until the profile's next known reset, else 60 minutes; cleared by an explicit user move there or a completed turn there. Burst: 3 engine moves in 5 minutes, then ask. | L-01, L-02, L-05, M-04 |
| PD-4 | A stalled relaunch: report only, or act? | Report always. Then one retry on the same profile, then back to the previous profile, then stop and alert. Never more than that. | R-04, R-05, F-01, F-05 |
| PD-5 | A fresh `--resume` of a cut-off conversation | No prompt when the user resumes by hand. A supervisor that ends while a prompt is owed leaves a marker; the next `--resume` delivers it and says so. | R-09, R-10, C-05 |
| PD-6 | First-use screens on the target (trust this folder, onboarding, key approval) | Warn at `switch`; leave such a profile out of automatic picks until it was opened once in that folder; one `doctor` line. Needs LV-06. | F-06 |
| PD-7 | Limit stop, nobody answers, the window resets | With "wait for reset" on and the session not held: relaunch on the same profile with the limit prompt at reset plus slack, and log it. Today it asks and waits for ever. | L-07 |
| PD-8 | Two samples for the same window | Keep the higher one until `resets_at` changes. Needs LV-12. | L-08 |
| PD-9 | Going back up from allowed extra usage | At the turn end, not as a cut-in: the user allowed that spend, and a cut-in wastes the step. Cut in only when extra usage is not allowed. | H-04 |
| PD-10 | `switch` onto a profile past its park threshold | Refuse with the numbers; `--force` moves and holds it there, as the launch menu does. | H-06 |
| PD-11 | How long, and against what, is a user's named target protected? | Against every engine move (suggest, auto, go back up, hard) for 10 minutes and for as long as nothing new happens there. A limit or login stop there, or a pause of it, ends the protection. | L-03, L-04 |
| PD-12 | A request that cannot be carried out (nowhere to go, dead login, history not shared) | Refuse at request time when it is knowable; otherwise check before ending the child, keep the session running, and say why. | Q-09, H-02, F-02, F-03, F-04 |
| PD-13 | Engine version in the session record | Add it; `status` and `doctor` flag supervisors older than the installed build. | C-08 |

---

## 5. Running it forever

### 5.1 Tiers

| Tier | What | Command | Budget | When |
|---|---|---|---|---|
| T0 | unit | `swift test --filter SessionHopperCoreTests` | under 5 s | every save |
| T1 | unit + stub integration | `swift test --parallel` (each test has its own temp HOME, state dir and stub, so parallel is safe) | new switch scenarios: 5 s typical, 10 s cap per test; whole integration target under 2 minutes on a laptop | every change; CI already runs `swift test` on macOS and Linux |
| T1-slow | `it-slow` scenarios | `ASH_QA_SLOW=1 swift test --filter Slow` | 20 s each | nightly and before a release |
| T2 | live contract and live regressions | `Scripts/live/switch-contract.py <config dir> <config dir>` next to the two existing live scripts | about 15 minutes, a few cents | before every release; on every Claude Code version change; after any change to hook handling or to the prompt |

One runner, `Scripts/qa.sh` [fast|slow|live]`, wraps the tiers and prints four counts: passed, expected failures (open bugs, by ID), unexpected passes (fixed: remove the wrapper), failures. It also checks coverage: every ID in this plan has a test named `test_<ID>_…` and every such test has an ID here.

Release gate: every `P0` `GUARD` green; no open `P0` expected failure without the maintainer's sign-off in the release notes; T2 run against the Claude Code version that ships that week.

### 5.2 Flake rules

1. No bare sleep in Swift test code. Wait with `h.waitFor` (50 ms steps, 10 s deadline; 3 s inside `knownBug`).
2. Stub scenarios synchronise on files (`wait_file`, `mark`), not on time. Timed waits are allowed only for the `quiet` window and for delays that are the subject of the test (a reset, a slow auth, a slow exit).
3. "Must not happen" is always: a sync point, then `quiet`, then the assert.
4. Anything that can loop has a launch cap, so a bug is a wrong count and never a timeout.
5. A reset the test waits for is at least 3 s in the future and uses `SESSIONHOPPER_RESET_SLACK=0` (a slow CI runner once started the supervisor more than 1 s late).
6. No exact equality on the whole event list; filter by type.
7. Kill only the pids the stub recorded. Never by name.
8. Before `emit StopFailure`, write the transcript as Claude Code does (`tx user; tx api_error`). The stub's empty transcript counts as a finished turn, and the hook writes its files one after another, so a queued move could fire between two of them.
9. A flaky test is a bug in the test or in the engine. Quarantine it with an issue for at most a week. Never retry until green.

### 5.3 Safety rules for every runner and agent

- Temp `SESSIONHOPPER_STATE_DIR` and temp HOME. Unset `SESSIONHOPPER_SESSION_ID`, `CLAUDE_CONFIG_DIR`, `CLAUDECODE`, `CLAUDE_CODE_*` before starting the CLI. Never `~/Library/Application Support/AgentsSessionHopper`. Never `switch --all` or `hold` against real state.
- Stub tier: no real `claude`, no login, no network.
- Live tier: `ASH_TEST_BIN` (the build under test, not the installed release), `SESSIONHOPPER_MOCK_LIMITS`, its own cwd; it deletes only its own transcripts, by exact id; no API-key profile unless the maintainer passes a key file for that run.

### 5.4 Life of a scenario

1. A switch bug is reported or found. It gets the next free ID in its area. IDs are never reused or renumbered.
2. The scenario is added to this plan with setup, trigger, expectation and the code reference.
3. A red test named after the ID goes in, inside `knownBug`. The suite stays green.
4. The fix removes the wrapper in the same commit. The plan line changes to `GUARD` with the version that fixed it.
5. When Claude Code changes a fact the stub imitates, the `LV` scenario fails first; update the fixture, then the stub, then the unit tables.
6. A scenario that no longer applies keeps its ID and gets a "retired" line with the reason.

Live fixtures (hook payloads, transcript tails of the test's own tiny prompts) live under `Tests/Fixtures/claude-<version>/`.

---

## 6. Registers

### 6.1 Counts

162 scenarios (before the idle guard; the IG scenarios of §2.20 are all GUARD and are listed in §7).

| Layer | P0 | P1 | P2 | Total |
|---|---|---|---|---|
| unit | 2 | 8 | 10 | 20 |
| it | 28 | 65 | 35 | 128 |
| it-slow | 0 | 0 | 1 | 1 |
| live | 5 | 6 | 2 | 13 |
| Total | 35 | 79 | 48 | 162 |

| Status | Count |
|---|---|
| GUARD | 73 |
| XFAIL-C (confirmed bug) | 17 |
| XFAIL-S (suspected bug) | 48 |
| DECISION | 11 |
| CONTRACT (live) | 13 |

### 6.2 Expected to fail today

Confirmed by field observation (17):

| ID | P | Fails because |
|---|---|---|
| Q-02 | P0 | a queued move is not logged until it executes |
| Q-03 | P0 | `status` does not say what a queued move waits for, or for how long |
| J-01 | P0 | a teammate job holds a queued move without end |
| J-02 | P0 | a finished job keeps blocking until the next `Stop` |
| J-03 | P0 | `SubagentStop` is not listened to; the job list is not refreshed |
| J-04 | P0 | the continue prompt lists the previous turn's jobs after a mid-turn cut |
| J-05 | P0 | an old job list is presented as "still running" |
| W-01 | P0 | after the wind-down notice the relaunch carries no prompt |
| W-03 | P0 | a subagent's hook consumes the wind-down notice (unit) |
| W-04 | P0 | the same, end to end |
| R-04 | P0 | nothing notices that a relaunch never took its prompt |
| F-05 | P0 | nothing notices that a relaunch never came up |
| L-01 | P0 | limit stop then urgent "go back up": ping-pong |
| L-02 | P0 | the same through the turn-end path |
| L-03 | P0 | the urgent rule undoes the user's `--now` target |
| M-02 | P0 | `--all`: one session blocked by a teammate, nothing visible |
| M-04 | P0 | several sessions ping-pong together |

Suspected from the code or the Claude Code docs (48):

| ID | P | Expected to fail because |
|---|---|---|
| J-06 | P0 | a limit-stop move waits on the job list: dead session on a limited profile |
| E-01 | P0 | Esc fires no `Stop`; `busy` stays; a later move never fires |
| E-02 | P0 | the same with the move already queued |
| R-02 | P0 | an owed prompt is lost when a second move comes before the first was taken |
| R-03 | P0 | the same after "No response requested." |
| F-01 | P0 | the relaunched child exits at once and the session ends |
| F-02 | P0 | an explicit move to a logged-out profile kills the session first |
| SC-01 | P0 | (fixed) an idle move dropped scheduled wakeups and loops |
| Q-05 | P1 | the urgent rule ignores the user's queued target |
| Q-07 | P1 | a cancelled move is not retracted for the agent |
| Q-08 | P1 | a re-queued move is not announced (`warned` left behind) |
| T-02 | P1 | a turn that continues after `Stop` is cut |
| T-03 | P1 | tool activity after `Stop` does not mark the turn busy |
| J-07 | P1 | a park waits on the job list: runs into paid usage |
| J-08 | P1 | a late hook of the dead child blocks the new launch |
| E-03 | P1 | Esc then `--now`: the prompt orders a redo of what the user stopped |
| E-05 | P1 | a lost `Stop` hook leaves `busy` for ever |
| R-06 | P1 | a non-limit API error is called a usage limit |
| R-08 | P1 | the first prompt is dropped when there is no transcript yet |
| F-03 | P1 | all other logins dead: end-and-restart loop |
| F-04 | P1 | a target without shared history is accepted |
| L-04 | P1 | a limit stop retags the user's move; the target loses its protection |
| L-05 | P1 | no burst guard: endless engine moves on flapping samples |
| L-06 | P1 | the limit-stop flag is never cleared; park-before-paid stays off |
| L-09 | P1 | a profile added mid-session is ignored until a relaunch: double move |
| L-16 | P1 | a limit stop with a queued move is never logged or handled |
| O-07 | P1 | extra usage switched off mid-session is ignored until a relaunch |
| C-02 | P1 | a reused pid makes a stale record block `--resume` |
| X-02 | P1 | a switch during an in-flight move is accepted, then wiped |
| X-03 | P1 | `--cancel` during an in-flight move says "Cancelled" and the move goes on |
| S-02 | P1 | SIGTERM between two children: new child, deaf supervisor |
| SC-03 | P1 | park and wait drops scheduled wakeups |
| Q-10 | P2 | a queued target that became unusable is still executed |
| Q-11 | P2 | a stale engine-queued move is still executed |
| Q-13 | P2 | an ambiguous `--session` prefix picks the first match |
| Q-15 | P2 | a corrupt control file stays and blocks |
| T-05 | P2 | after `/clear` the old transcript is checked |
| T-08 | P2 | a long tail of neutral records reads as "finished" |
| J-10 | P2 | job lines without a description for workflow, monitor, MCP tasks |
| E-06 | P2 | an API error with no `StopFailure` blocks for ever |
| F-08 | P2 | a slow `auth status` reads as logged out |
| F-09 | P2 | a spawn failure gives no resume line |
| O-08 | P2 | a priority change mid-session is ignored until a relaunch |
| O-10 | P2 | `hold on` keeps an engine-queued limit-stop move |
| C-04 | P2 | the same pid rule for Claude Code's registry |
| G-05 | P2 | an unreadable config at relaunch ends the session |
| SC-04 | P2 | `SubagentStop` does not refresh scheduled tasks |
| OP-01 | P2 | panel: `--now` text promises a cut-in that does not happen |

Decisions (11; each fails today against the recommended default, except where noted): Q-09 and H-02 (PD-12), J-11 (PD-2), R-05 (PD-4), R-10 (PD-5), F-06 (PD-6, no red test), L-07 (PD-7), L-08 (PD-8), H-04 (PD-9), H-06 (PD-10), C-08 (PD-13).

### 6.3 Field observations to scenarios

| Field observation | Scenarios |
|---|---|
| Logging gap | Q-02, Q-03 |
| 1. Turn-end move after the notice, then nothing | W-01, W-02, LV-05; variant prompt R-07 |
| 1, sub-issue: a subagent uses up the notice | W-03, W-04, LV-03 |
| 2. Queued move blocked by background jobs | J-01, J-02, J-03, J-06, J-07, M-02, Q-03, LV-04 |
| 2, hypothesis: Esc, no `Stop` | E-01 to E-06, T-01, LV-02, LV-11 |
| 2, `warned` left from an earlier move | Q-08 |
| 3. limit_stop and hard ping-pong | L-01, L-02, L-05, M-04 |
| 3, related: explicit `now` undone | L-03, L-04, Q-05 |
| 3, related: two moves in one second  | L-09, L-14 |
| 4. Relaunch writes nothing | R-02, R-03, R-04, R-05, F-01, F-05, F-06, R-12, LV-06, LV-08 |
| 4, old supervisors still exposed | C-08 |
| 5. Limit stop, then only a suggestion | L-07, L-06, L-16 |
| 6. Fresh supervisor never prompts | R-09, R-10 |
| 6. Loops and wakeups lost on a clean move | SC-01, SC-03, LV-09 |
| 7. Stale registry, pid reuse | C-01, C-02, C-04, C-05 |
| Field observation: stale job list in the prompt | J-04, J-05; blocked by a finished job: J-02 |

### 6.4 Existing asserts and texts that encode today's behaviour

| Where | What | Changes with |
|---|---|---|
| `HandOffTests.swift:62` | "an idle move resumes silently", asserted right after the notice was delivered (line 55) | W-01: assert the wind-down prompt instead. The silent case moves to W-02. |
| `HandOffTests.swift:64, 80, 180, 212, 416` | exact event lists | Q-02: filter by type |
| `HandOffTests.swift:149` | `hook-out` is empty | F-05: `boot` output goes elsewhere (HX-5) |
| `LaunchPlan.swift:98-99`, README "An idle session comes back silently", `interactive-swaps.py` docstring | "an idle session resumes with no prompt" | true only for table 3.2 row 1 once W-01 and SC-01 are fixed |
| `HookHandler.agentNotice` | "The session resumes on the other account by itself" | PD-1: either the engine keeps that promise (W-01), or the text changes |

### 6.5 Build order

1. Harness: HX-1 to HX-6 and HX-11, HX-12 (everything else builds on them). Keep the 77 existing tests green.
2. `R-01`, `W-02`, `Q-01`, `T-01`, `M-01`: the guards that prove the "resumed" and "silent" assertions and the multi-session harness.
3. P0 red tests by class: W-01, W-03, W-04; J-01 to J-06; E-01, E-02; R-02 to R-04, F-01, F-02, F-05; L-01 to L-03, M-02, M-04; SC-01; Q-02, Q-03.
4. Live contract LV-01 to LV-05 before the fixes they inform (stale busy rule, `SubagentStop`, wind-down prompt wording).
5. P1, then P2. Decisions wait for the maintainer where the default is contested; the red tests for the recommended defaults can go in at once.

### 6.6 Not automated

- Two supervisors adopting the same conversation at the same instant (section 2.13).
- `switch <p> --all` when one request fails in the middle: the CLI stops at the first error after queueing some sessions (main.swift:271-273). Review item; make it report per session.
- Background children that survive a SIGKILL of Claude Code after the grace time, then get restarted by the continue prompt (duplicates). Observe in LV-13 first.
- Anything that needs the menu-bar app's UI. The app uses the same `Control` calls as the CLI; its cards and pop-ups have their own tests.

## 7. Scenario → test map

One row per scenario ID. Tier: `unit` (`SessionHopperCoreTests`), `it` (integration, fake `claude`), `slow` (needs `ASH_QA_SLOW=1`, i.e. `qa.sh full`), `live` (real `claude`, opt-in). Status: `PASS guard` = a regression guard that passes today; `XFAIL open bug` = the test encodes the expected behaviour inside `knownBug` and still fails (remove the wrapper when the bug is fixed); `fixed by Fn` or `fixed by Gn` (F1-F7b, G1-G8, G10: see the fix log) = was a known bug, the fix flipped the test to a plain guard; `deferred` = no automated test, reason in the second column. `Scripts/qa.sh` fails when a plan ID has neither a test nor a `deferred` row, or a test ID is not listed here.

| ID | Test | Tier | Status today |
|---|---|---|---|
| Q-01 | `SwitchQueueTests.test_Q01_confirmedSwitchOnAnIdleSessionMovesAtOnce` | it | PASS guard |
| Q-02 | `SwitchQueueTests.test_Q02_everyQueuedMoveIsLoggedWhenItIsQueued` | it | fixed by F5 |
| Q-03 | `SwitchQueueTests.test_Q03_aWaitingMoveSaysWhatItWaitsFor` | it | fixed by F5 |
| Q-04 | `SwitchQueueTests.test_Q04_engineNeverReplacesAUsersQueuedTarget` | it | PASS guard |
| Q-05 | `SwitchQueueTests.test_Q05_urgentEngineMoveHonoursTheUsersQueuedTarget` | it | XFAIL open bug |
| Q-06 | `SwitchQueueTests.test_Q06_cancelBeforeTheTurnEndsMeansNoMove` | it | PASS guard |
| Q-07 | `SwitchQAUnitTests.test_Q07_aCancelledOrDroppedMoveIsRetracted` | unit | XFAIL open bug |
| Q-08 | `SwitchQAUnitTests.test_Q08_aNewMoveIsAnnouncedAgainAfterADrop` | unit | XFAIL open bug |
| Q-09 | `SwitchQueueTests.test_Q09_switchWithNowhereToGoIsRefused` | it | XFAIL open bug (decision pending) |
| Q-10 | `SwitchQueueTests.test_Q10_aQueuedTargetThatBecameUnusableIsDropped` | it | XFAIL open bug |
| Q-11 | `SwitchQueueTests.test_Q11_aStaleEngineQueuedMoveIsWithdrawn` | it | XFAIL open bug |
| Q-12 | `SwitchQueueTests.test_Q12_requestsThatMakeNoSenseAreRefused` | it | PASS guard |
| Q-13 | `SwitchQATablesTests.test_Q13_anAmbiguousSessionPrefixMatchesNothing` | unit | XFAIL open bug |
| Q-14 | `SwitchQueueTests.test_Q14_holdDropsAnEngineMoveAndKeepsAConfirmedOne` | it | PASS guard |
| Q-15 | `SwitchQueueTests.test_Q15_aCorruptControlFileIsRemoved` | it | XFAIL open bug |
| T-01 | `SwitchTurnEndTests.test_T01_noMoveWhileATurnHasJustStarted` | it | PASS guard |
| T-02 | `SwitchTurnEndTests.test_T02_aTurnThatContinuesAfterStopIsNotCut` | it | XFAIL open bug |
| T-03 | `SwitchQAUnitTests.test_T03_mainThreadToolActivityAfterStopMarksTheTurnBusy` | unit | XFAIL open bug |
| T-04 | `SwitchTurnEndTests.test_T04_afterClearAMoveResumesTheNewConversation` | it | PASS guard |
| T-05 | `SwitchTurnEndTests.test_T05_afterClearTheTurnEndCheckReadsTheNewTranscript` | it | XFAIL open bug |
| T-06 | `SwitchTurnEndTests.test_T06_aNonLimitApiErrorEndsTheTurnAndTheMoveFires` | it | PASS guard |
| T-07 | `SwitchQATablesTests.test_T07_turnFinishedTableAddedRows` | unit | PASS guard |
| T-08 | `SwitchQATablesTests.test_T08_aLongTailOfUndecidingRecordsIsNotFinished` | unit | XFAIL open bug |
| J-01 | `SwitchJobsTests.test_J01_jobThatNeverEndsCannotHoldAMoveForever` | it | fixed by F1 |
| J-02 | `SwitchJobsTests.test_J02_finishedJobStopsBlockingWhenReported` | it | fixed by F1 |
| J-03 | `SwitchQAUnitTests.test_J03_subagentStopRefreshesTheJobList` | unit | fixed by F1 |
| J-04 | `SwitchJobsTests.test_J04_cutInListsWhatRanAtTheCut` | it | fixed by F1 |
| J-05 | `SwitchJobsTests.test_J05_oldJobListIsNotPresentedAsStillRunning` | it | fixed by F1 (+ G5 guard `test_J05_escThenSwitchNowKeepsTheOldJobListStale`) |
| J-06 | `SwitchJobsTests.test_J06_limitStopMoveIsNotBlockedByJobs` | it | fixed by F1 |
| J-07 | `SwitchJobsTests.test_J07_aParkIsNotBlockedByTheJobListBeyondTheBound` | it | fixed by F1 |
| J-08 | `SwitchJobsTests.test_J08_aLateHookFromThePreviousChildDoesNotBlockTheNewLaunch` | it | fixed by G1 |
| J-09 | `SwitchQAUnitTests.test_J09_onlyRunningAndPendingTasksCountAsJobs` | unit | PASS guard |
| J-10 | `SwitchQAUnitTests.test_J10_jobLinesCarryADescriptionForEveryTaskType` | unit | XFAIL open bug |
| J-11 | `SwitchJobsTests.test_J11_switchWarnsThatTeammatesStopWithTheMove` | it | XFAIL open bug (decision pending) |
| E-01 | `SwitchTurnEndTests.test_E01_escLeavesNoStopAndALaterMoveStillFires` | it | fixed by F6 |
| E-02 | `SwitchTurnEndTests.test_E02_escDuringATurnWithAQueuedMoveStillFires` | it | fixed by F6 |
| E-03 | `SwitchTurnEndTests.test_E03_escThenSwitchNowDoesNotAskToRedoTheStoppedStep` | it | fixed by G5 |
| E-04 | `SwitchTurnEndTests.test_E04_escThenTheNextPromptCompletesFiresTheMoveAtThatStop` | it | PASS guard |
| E-05 | `SwitchTurnEndTests.test_E05_aLostStopHookDoesNotBlockTheMove` | it | fixed by F6 |
| E-05b | `SwitchTurnEndTests.test_E05b_busyNeverClearedWithoutRecordTime` | it | added with F6 (PASS guard) |
| E-06 | `SwitchTurnEndTests.test_E06_anApiErrorWithoutStopFailureEndsTheTurn` | it | XFAIL open bug |
| W-01 | `SwitchResumeTests.test_W01_noticeThenTurnEndSendsAContinuePrompt` | it | fixed by F2 |
| W-02 | `SwitchResumeTests.test_W02_noNoticeDeliveredMeansASilentResume` | it | PASS guard |
| W-03 | `SwitchQAUnitTests.test_W03_subagentToolHookKeepsTheNotice` | unit | fixed by F2 |
| W-04 | `SwitchResumeTests.test_W04_subagentHooksDoNotConsumeTheNotice` | it | fixed by F2 |
| W-05 | `SwitchQAUnitTests.test_W05_parkAndPauseNoticesGoToTheUserOnly` | unit | PASS guard |
| W-06 | `SwitchResumeTests.test_W06_aParkNeedsNoContinuePrompt` | it | PASS guard |
| W-07 | `SwitchQAUnitTests.test_W07_userLineNamesTheTargetOrTheNextProfile` | unit | PASS guard |
| W-08 | `SwitchResumeTests.test_W08_cancelledMoveClearsWindDownMarker` | it | fixed by final review |
| R-01 | `SwitchResumeTests.test_R01_cutInMidTurnSendsThePromptAndTheTurnStarts` | it | PASS guard |
| R-02 | `SwitchResumeTests.test_R02_owedPromptSurvivesARelaunchThatStartedNoTurn` | it | fixed by F4 |
| R-02b | `SwitchResumeTests.test_R02b_takenPromptIsNotResent` | it | added with F4 (PASS guard) |
| R-03 | `SwitchResumeTests.test_R03_owedPromptSurvivesANoResponseRequestedRecord` | it | fixed by F4 |
| R-04 | `SwitchResumeTests.test_R04_relaunchThatOwesAPromptAndStartsNoTurnIsStalled` | it | fixed by F4 |
| R-05 | `SwitchResumeTests.test_R05_stalledRelaunchIsRetriedOnceThenSentBack` | it | XFAIL open bug (decision pending) |
| R-06 | `SwitchResumeTests.test_R06_reasonTextMatchesTheCause` | it | XFAIL open bug |
| R-07 | `SwitchQATablesTests.test_R07_promptComposition` | unit | PASS guard |
| R-08 | `SwitchResumeTests.test_R08_moveBeforeTheTranscriptExistsResendsTheFirstPrompt` | it | XFAIL open bug |
| R-09 | `SwitchResumeTests.test_R09_plainResumeOfACutOffConversationIsSilent` | it | PASS guard |
| R-10 | `SwitchResumeTests.test_R10_supervisorEndedWhileAPromptWasOwedLeavesAMarker` | it | XFAIL open bug (decision pending) |
| R-11 | `SwitchResumeTests.test_R11_secondMoveBeforeThePromptWasTakenStillCarriesIt` | it | PASS guard |
| R-12 | `SwitchResumeTests.test_R12_relaunchEnvironmentIsTheNewProfiles` | it | PASS guard |
| R-13 | `SwitchQATablesTests.test_R13_relaunchArgsTable` | unit | PASS guard |
| R-14 | `SwitchResumeTests.test_R14_turnFilesOfTheOldLaunchAreGoneWhenTheNewOneStarts` | it | PASS guard |
| R-15 | `SwitchResumeTests.test_R15_callersSettingsHooksStayMergedOnRelaunch` | it | PASS guard |
| F-01 | `SwitchRelaunchFailureTests.test_F01_relaunchThatExitsAtOnceFallsBackToAnotherProfileWithRoom` | it | fixed by G2 |
| F-02 | `SwitchRelaunchFailureTests.test_F02_moveToALoggedOutProfileKeepsTheSession` | it | fixed by G6 |
| F-03 | `SwitchRelaunchFailureTests.test_F03_allOtherProfilesLoggedOutLeavesTheSessionWhereItIs` | it | XFAIL open bug |
| F-04 | `SwitchRelaunchFailureTests.test_F04_targetWithoutSharedProjectsIsRefusedBeforeTheChildIsEnded` | it | XFAIL open bug |
| F-05 | `SwitchRelaunchFailureTests.test_F05_relaunchThatNeverReportsSessionStartIsStalled` | it | fixed by F4 |
| F-05b | `SwitchRelaunchFailureTests.test_F05b_oneTimeStartNoticeAfterAMoveDoesNotHangTheSession` | it | PASS guard |
| F-05c | `SwitchRelaunchFailureTests.test_F05c_secondStartThatExitsFallsBack` | it | PASS guard |
| F-05d | `SwitchRelaunchFailureTests.test_F05d_aLaunchThatWritesItsTurnIsNotStartedAgain` | it | PASS guard |
| F-06 | deferred: decision pending; the pre-flight function does not exist yet, so no red test can compile | it | deferred |
| F-07 | `SwitchRelaunchFailureTests.test_F07_chainThroughADeadLoginStillResumesTheWork` | it | PASS guard (+ G10 guard `test_F07_loginCheckIgnoresTheCallersSecureStorageDir`) |
| F-08 | `SwitchRelaunchFailureTests.test_F08_slowAuthStatusIsNotReadAsLoggedOut` | slow | fixed by G6 |
| F-09 | `SwitchRelaunchFailureTests.test_F09_spawnFailureDuringAMoveSaysHowToResume` | it | XFAIL open bug |
| F-10 | `SwitchRelaunchFailureTests.test_F10_gatewayTargetWithoutAKeyIsSkippedWithItsMessage` | it | PASS guard |
| L-01 | `SwitchLimitTests.test_L01_noPingPongAfterALimitStopOnTheUrgentPath` | it | fixed by F3 |
| L-02 | `SwitchLimitTests.test_L02_noPingPongOnTheTurnEndPath` | it | fixed by F3 |
| L-03 | `SwitchLimitTests.test_L03_userNowTargetIsNotUndoneByTheUrgentRule` | it | fixed by F3 |
| L-04 | `SwitchLimitTests.test_L04_confirmedTargetSurvivesALimitStopRetag` | it | XFAIL open bug |
| L-05 | `SwitchLimitTests.test_L05_burstGuardStopsEngineMoves` | it | XFAIL open bug |
| L-06 | `SwitchLimitTests.test_L06_limitStopHandlingEndsWithTheNextNormalTurn` | it | XFAIL open bug |
| L-07 | `SwitchLimitTests.test_L07_limitStopResumesByItselfAfterTheReset` | it | XFAIL open bug (decision pending) |
| L-08 | `SwitchQATablesTests.test_L08_aLowerSampleOfTheSameWindowKeepsTheHigherOne` | unit | fixed (#88) |
| L-09 | `SwitchLimitTests.test_L09_aProfileAddedMidSessionIsUsedByTheNextDecision` | it | XFAIL open bug |
| L-10 | `SwitchLimitTests.test_L10_gatewayManualNeverReceivesAnAutomaticMove` | it | PASS guard |
| L-11 | `SwitchLimitTests.test_L11_userMovedGatewaySessionStaysWhilePlansHaveRoom` | it | PASS guard |
| L-12 | `SwitchLimitTests.test_L12_heldSessionAsksOnALimitStopAndNeverMoves` | it | PASS guard |
| L-13 | `SwitchLimitTests.test_L13_modelOnlyLimitDoesNotSpendExtraUsage` | it | PASS guard |
| L-14 | `SwitchQATablesTests.test_L14_policyDoesNotLeaveThePickedProfileForAThird` | unit | PASS guard |
| L-15 | `SwitchLimitTests.test_L15_limitStopWithNowhereToGoAsksOnce` | it | PASS guard |
| L-16 | `SwitchLimitTests.test_L16_limitStopIsLoggedEvenWithAQueuedMove` | it | fixed (#88) |
| H-01 | `SwitchCutInTests.test_H01_nowOnAnIdleSessionResumesSilently` | it | PASS guard |
| H-02 | `SwitchCutInTests.test_H02_nowWithNowhereToGoIsRefusedAndNothingIsKilled` | it | XFAIL open bug (decision pending) |
| H-03 | `SwitchCutInTests.test_H03_aChildThatIgnoresTermIsKilledAfterTheGrace` | it | PASS guard |
| H-04 | `SwitchCutInTests.test_H04_goingBackUpFromExtraUsageWaitsForTheTurnEnd` | it | XFAIL open bug (decision pending) |
| H-05 | `SwitchCutInTests.test_H05_urgentParkThenResetRelaunchCarriesTheCutPrompt` | it | PASS guard |
| H-06 | `SwitchCutInTests.test_H06_switchOntoAProfilePastItsParkThresholdIsRefused` | it | XFAIL open bug (decision pending) |
| H-07 | `SwitchCutInTests.test_H07_holdAllStopsUrgentCutIns` | it | PASS guard |
| H-08 | `SwitchCutInTests.test_H08_nowWinsOverAQueuedConfirmToAnotherTarget` | it | PASS guard |
| O-01 | `SwitchHoldConfigTests.test_O01_heldIsASuggestionOnlyAndHoldOffQueuesTheAutoMove` | it | PASS guard |
| O-02 | `SwitchHoldConfigTests.test_O02_heldPlusAConfirmMovesAndStaysHeld` | it | PASS guard |
| O-03 | `SwitchHoldConfigTests.test_O03_pausingTheCurrentProfileMovesAtTheTurnEnd` | it | PASS guard |
| O-04 | `SwitchHoldConfigTests.test_O04_pausedWithNoRoomParksAndResumesWhenThePauseEnds` | it | PASS guard |
| O-05 | `SwitchHoldConfigTests.test_O05_onlyMeansNoAutoMoveButAnExplicitSwitchWorks` | it | PASS guard |
| O-06 | `SwitchHoldConfigTests.test_O06_holdProfileIsWhereRelaunchesReturnUnlessTheUserNamesAnother` | it | PASS guard |
| O-07 | `SwitchHoldConfigTests.test_O07_extraUsageSwitchedOffMidSessionTakesEffect` | it | XFAIL open bug |
| O-08 | `SwitchHoldConfigTests.test_O08_aPriorityChangeMidSessionTakesEffect` | it | XFAIL open bug |
| O-09 | `SwitchHoldConfigTests.test_O09_aBetterPriorityProfileFreesUpAndTheSessionMovesBackUpAtTurnEnd` | it | PASS guard |
| O-10 | `SwitchQAUnitTests.test_O10_holdOnAlsoCancelsAnEngineQueuedLimitStop` | unit | XFAIL open bug |
| O-11 | `SwitchHoldConfigTests.test_O11_paidUsageClaimedOnlyAtPlanLimit` | it | added with F7 (PASS guard) |
| M-01 | `SwitchMultiSessionTests.test_M01_switchAllMovesIdleBusyAndWaitingSessionsAtTheirOwnMoment` | it | PASS guard |
| M-02 | `SwitchMultiSessionTests.test_M02_switchAllWithOneSessionBlockedByATeammate` | it | fixed by F5 |
| M-03 | `SwitchMultiSessionTests.test_M03_switchAllNowGivesEachRelaunchItsOwnPrompt` | it | PASS guard |
| M-04 | `SwitchMultiSessionTests.test_M04_massLimitStopEverySessionLeavesOnceAndNoneReturns` | it | fixed by F3 |
| M-05 | `SwitchMultiSessionTests.test_M05_oneSessionsHoldNeverTouchesAnother` | it | PASS guard |
| M-06 | `SwitchMultiSessionTests.test_M06_switchAllWhenEverySessionIsOnTheTargetChangesNothing` | it | PASS guard |
| M-07 | `SwitchMultiSessionTests.test_M07_tenSessionsMovingAtOnceLeaveACleanLog` | slow | PASS guard |
| M-08 | `SwitchMultiSessionTests.test_M08_switchAllMovesHeldSessionsToo` | it | PASS guard |
| C-01 | `SwitchCrashSignalTests.test_C01_aKilledSupervisorsSessionIsNotListedNorAddressable` | it | PASS guard |
| C-02 | `SwitchCrashSignalTests.test_C02_aStaleRecordWithAReusedPidDoesNotBlockResume` | it | XFAIL open bug |
| C-03 | `SwitchCrashSignalTests.test_C03_aLiveSessionCannotBeResumedASecondTime` | it | PASS guard |
| C-04 | `SwitchCrashSignalTests.test_C04_aReusedPidInClaudeCodesOwnRegistryDoesNotBlockResume` | it | XFAIL open bug |
| C-05 | `SwitchCrashSignalTests.test_C05_leftoverTurnFilesDoNotActOnAFreshResume` | it | PASS guard |
| C-06 | `SwitchCrashSignalTests.test_C06_childKilledFromOutsideEndsTheSupervisorWith128PlusSignal` | it | PASS guard |
| C-07 | `SwitchCrashSignalTests.test_C07_exitBeatsAQueuedMove` | it | PASS guard |
| C-08 | `SwitchCrashSignalTests.test_C08_theRecordCarriesTheEngineVersionAndOldOnesAreFlagged` | it | XFAIL open bug (decision pending) |
| C-09 | `SwitchCrashSignalTests.test_C09_aNormalExitRemovesEverySessionFile` | it | PASS guard |
| X-01 | `SwitchRaceTests.test_X01_theLastOfTwoSwitchesWins` | it | PASS guard |
| X-02 | `SwitchRaceTests.test_X02_aSwitchDuringAMoveIsNotDropped` | it | fixed by G3 |
| X-03 | `SwitchRaceTests.test_X03_cancelDuringAMoveDoesNotClaimSuccess` | it | fixed by G3 |
| X-04 | `SwitchRaceTests.test_X04_manyHooksAtOnceWithAQueuedMove` | it | PASS guard |
| X-05 | `SwitchRaceTests.test_X05_cancelOfAnEngineMoveSaysItMayComeBack` | it | PASS guard |
| X-06 | `SwitchRaceTests.test_X06_aLimitStopWhileAMoveWaitsLeavesWithTheLimitPrompt` | it | PASS guard |
| S-01 | `SwitchCrashSignalTests.test_S01_sighupIsForwardedAndTheSupervisorExits` | it | PASS guard |
| S-02 | `SwitchCrashSignalTests.test_S02_sigtermDuringAMoveEndsTheSupervisor` | it | fixed by G4 |
| S-03 | `SwitchCrashSignalTests.test_S03_sigintAndSigquitAreIgnoredWhileClaudeRuns` | it | PASS guard |
| S-04 | `SwitchCrashSignalTests.test_S04_sigtermWhileWaitingForAResetExits143` | it | PASS guard |
| S-05 | `SwitchCrashSignalTests.test_S05_sigtermWhileTheChildIsBeingEndedStartsNoRelaunch` | it | PASS guard |
| K-01 | `SwitchQATablesTests.test_K01_aWindowStopsCountingExactlyAtResetsAt` | unit | PASS guard |
| K-02 | `SwitchRaceTests.test_K02_theHookCommandStaysFast` | it | PASS guard |
| K-03 | `SwitchCrashSignalTests.test_K03_theKillGraceIsHonouredFromBelow` | it | PASS guard |
| G-01 | `SwitchHoldConfigTests.test_G01_aThresholdChangeAppliesAtTheNextEvaluation` | it | PASS guard |
| G-02 | `SwitchHoldConfigTests.test_G02_autoMoveOnTurnsASuggestionIntoAQueuedMove` | it | PASS guard |
| G-03 | `SwitchHoldConfigTests.test_G03_aChangedContinuePromptIsUsedByTheNextRelaunch` | it | PASS guard |
| G-04 | `SwitchHoldConfigTests.test_G04_removingTheCurrentProfileDoesNotMoveTheSession` | it | PASS guard |
| G-05 | `SwitchHoldConfigTests.test_G05_anUnreadableConfigAtRelaunchDoesNotEndTheSession` | it | XFAIL open bug |
| G-06 | `SwitchHoldConfigTests.test_G06_moveNowOnMidTurnCutsInAtTheNextEvaluation` | it | PASS guard |
| SC-01 | `SwitchJobsTests.test_SC01_idleMoveRestoresScheduledWakeups` | it | fixed by F2b |
| SC-02 | `SwitchJobsTests.test_SC02_cutInMoveListsTheScheduledTasks` | it | PASS guard |
| SC-03 | `SwitchJobsTests.test_SC03_parkThenResetRestoresScheduledWakeups` | it | fixed by G7 |
| SC-04 | `SwitchQAUnitTests.test_SC04_subagentStopRefreshesTheScheduledTaskList` | unit | fixed by F1 |
| LV-01 | deferred: `Scripts/live/switch-contract.py` (opt-in live tier, real usage) | live | deferred (live) |
| LV-02 | deferred: `Scripts/live/switch-contract.py` (opt-in live tier, real usage) | live | deferred (live) |
| LV-03 | deferred: `Scripts/live/switch-contract.py` (opt-in live tier, real usage) | live | deferred (live) |
| LV-04 | deferred: `Scripts/live/switch-contract.py` (opt-in live tier, real usage) | live | deferred (live) |
| LV-05 | deferred: `Scripts/live/switch-contract.py` (opt-in live tier, real usage) | live | deferred (live) |
| LV-06 | deferred: manual protocol with the real `claude` (dialogs, key presses or several visible sessions) | live | deferred (manual) |
| LV-07 | deferred: manual protocol with the real `claude` (dialogs, key presses or several visible sessions) | live | deferred (manual) |
| LV-08 | deferred: manual protocol with the real `claude` (dialogs, key presses or several visible sessions) | live | deferred (manual) |
| LV-09 | deferred: manual protocol with the real `claude` (dialogs, key presses or several visible sessions) | live | deferred (manual) |
| LV-10 | deferred: manual protocol with the real `claude` (dialogs, key presses or several visible sessions) | live | deferred (manual) |
| LV-11 | deferred: manual protocol with the real `claude` (dialogs, key presses or several visible sessions) | live | deferred (manual) |
| LV-12 | deferred: manual protocol with the real `claude` (dialogs, key presses or several visible sessions) | live | deferred (manual) |
| LV-13 | deferred: manual protocol with the real `claude` (dialogs, key presses or several visible sessions) | live | deferred (manual) |
| OP-01 | `PanelTests.test_OP01_nowOnAPanelSessionKeepsItsPromise` | it | XFAIL open bug |
| OP-02 | `PanelTests.test_OP02_aQueuedMoveWaitsForTheMessageInFlight` | it | PASS guard |
| IG-02 | `GuardIntegrationTests.test_IG02_guardDoneAndWaitSetStateNoteAndEvent` | it | PASS guard (CLI part; status part with step 14) |
| IG-18 | `GuardTests.test_IG18_sleepIsNotIdleAndResetsTheBase` | unit | PASS guard |
| IG-26 | `GuardTests.test_IG26_settingsJSONAddsTheWaiterOnlyWhenAsked` | unit | PASS guard |
| IG-27 | `GuardTests.test_IG27_decideRuleTable`, `test_IG27_promptOriginTable` | unit | PASS guard |
| IG-32 | `GuardIntegrationTests.test_IG32_configGuardIdleFloorDefaultAndRoundTrip` | it | PASS guard |
| IG-33 | `GuardTests.test_IG33_theThreeChecksDifferAndKeepTheirContract` | unit | PASS guard |
| IG-01 | `GuardIntegrationTests.test_IG01_anArmedIdleSessionIsWokenInPlace` | it | PASS guard |
| IG-03 | `GuardIntegrationTests.test_IG03_aNewTypedPromptReArmsADoneSession` | it | PASS guard |
| IG-05 | `GuardIntegrationTests.test_IG05_noPromptYetMeansUnarmedAndNeverNudged` | it | PASS guard |
| IG-06 | `GuardIntegrationTests.test_IG06_armingByPromptSource` | it | PASS guard |
| IG-07 | `GuardIntegrationTests.test_IG07_threeChecksThenGiveUpThenSilence` | it | PASS guard |
| IG-08 | `GuardIntegrationTests.test_IG08_neverDuringATurn` | it | PASS guard |
| IG-09 | `GuardIntegrationTests.test_IG09_backgroundJobsOrCronsMeanNoNudge` | it | PASS guard |
| IG-10 | `GuardIntegrationTests.test_IG10_moveMachineryWinsOverTheGuard` | it | PASS guard |
| IG-11 | `GuardIntegrationTests.test_IG11_costRulesMeanNoNudge` | it | PASS guard |
| IG-12 | `GuardIntegrationTests.test_IG12_limitStopNoNudgeButAnApiErrorStopGetsOne` | it | PASS guard |
| IG-14 | `GuardIntegrationTests.test_IG14_noWaiterMeansOneSameProfileRelaunch` | it | PASS guard |
| IG-16 | `GuardIntegrationTests.test_IG16_noSessionStartMeansNoGuardRelaunch` | it | PASS guard |
| IG-17 | `GuardIntegrationTests.test_IG17_transcriptActivityResetsTheIdleClock` | it | PASS guard |
| IG-19 | `GuardIntegrationTests.test_IG19_nudgesAreSpacedAcrossSessions` | it | PASS guard |
| IG-20 | `GuardIntegrationTests.test_IG20_guardOffInTheConfigAndInTheSession` | it | PASS guard |
| IG-21 | `GuardIntegrationTests.test_IG21_printModeAndScriptsAreOutOfScope` | it | PASS guard |
| IG-22 | `GuardIntegrationTests.test_IG22_waiterHygiene` | it | PASS guard |
| IG-23 | `GuardIntegrationTests.test_IG23_aMoveQueuedBetweenClaimAndWakeTurnWaits` | it | PASS guard |
| IG-24 | `GuardIntegrationTests.test_IG24_clearStartsUnarmed` | it | PASS guard |
| IG-25 | `GuardIntegrationTests.test_IG25_escMeansNoNudge` | it | PASS guard |
| IG-28 | `GuardIntegrationTests.test_IG28_aFailedGuardRelaunchRetriesOnTheSameProfile` | it | PASS guard |
| IG-29 | `GuardIntegrationTests.test_IG29_oldOrUnknownVersionGetsNoWaiter` | it | PASS guard |
| IG-30 | `GuardIntegrationTests.test_IG30_aClaimedButUndeliveredWakeIsHeldNotRelaunched` | it | PASS guard |
| IG-31 | `GuardIntegrationTests.test_IG31_aWakeIsNotClaimedWhileATurnRuns` | it | PASS guard |
| IG-34 | deferred: the same test as SC-01 (`SwitchJobsTests.test_SC01_idleMoveRestoresScheduledWakeups`) | it | deferred (see SC-01) |
| IG-35 | `GuardIntegrationTests.test_IG35_aMovedSessionIsStillGuardedOnTheNewLaunch` | it | PASS guard |
| IG-36 | `GuardIntegrationTests.test_IG36_aHeldWakeEndsInAGiveUpAndAnAlert` | it | PASS guard |
| P-01 | `SuggestionTests.test_P01_planKeepsReplacesWithdrawsAndNeverTouchesLimitStops` | unit | PASS guard |
| P-02 | `SuggestionTests.test_P02_goingBackUpIsBetterAndOnlyWhileTheTargetHasRoom` | unit | PASS guard |
| P-03 | `SuggestionTests.test_P03_betterWordsNameBothProfilesAndNoUsageFigure` | unit | PASS guard |
| P-04 | `PopupTests.test_P04_betterQuestionSaysRoomAgainAndShowsNoUsage` | unit | PASS guard |
| P-05 | `SuggestionIntegrationTests.test_P05_goBackUpSuggestionIsWithdrawnWhenTheTargetFillsUpAndNotNowHolds` | it | PASS guard |
