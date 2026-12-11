#!/usr/bin/env python3
"""Live switch contract (test plan 2.18, LV-01..LV-05) with the REAL claude in a private pty.

    ASH_LIVE=1 Scripts/live/switch-contract.py ~/.claude-a ~/.claude-b [--report FILE]

Costs real usage on the two profiles (haiku, a handful of tiny turns, 3 claude launches). One supervised
session, in order: LV-03 subagent tool hooks, LV-04 background jobs (+ Q-A SubagentStop background_tasks,
Q-B does a finished background shell start a turn), LV-02 Esc, LV-01 `switch --now` mid-tool to the second
profile (+ Q-C screens shown on --resume there), LV-05 wind-down move back to the first.
Isolation: temp state dir and cwd, inherited CLAUDE*/SESSIONHOPPER* env dropped, `--setting-sources
project,local` (the user's own hooks and plugins stay off), `--strict-mcp-config`, `--permission-mode dontAsk`
with sleep/echo/cat only. A recorder hook (passed with --settings, merged by sessionhopper) stores every
hook payload in the temp dir. Our own transcript folder is removed at the end; the temp dir is kept.
"""
import fcntl, glob, json, os, pty, re, secrets, select, shutil, signal, struct, subprocess, sys, tempfile, termios, time

if os.environ.get("ASH_LIVE") != "1":
    sys.exit("refusing: this spends real usage. Run with ASH_LIVE=1.")
here = os.path.dirname(os.path.abspath(__file__))
# Not SESSIONHOPPER_BIN: inside a supervised session that names the installed release, not this build.
BIN = os.path.realpath(os.environ.get("ASH_TEST_BIN") or os.path.join(here, "../../.build/debug/sessionhopper"))
args, report = sys.argv[1:], None
if "--report" in args:
    i = args.index("--report"); report = args[i + 1]; del args[i:i + 2]
dirs = [os.path.realpath(os.path.expanduser(a)) for a in args]
if len(dirs) != 2: sys.exit(__doc__)
CLAUDE = os.environ.get("ASH_CLAUDE_BIN") or shutil.which("claude")
if not CLAUDE or not os.access(CLAUDE, os.X_OK): sys.exit("no claude binary (set ASH_CLAUDE_BIN)")
MAX_LAUNCHES = 6   # cost guard: 3 expected

T = tempfile.mkdtemp(prefix="ash-live-")
state, mock, cwd, H = f"{T}/state", f"{T}/mock", f"{T}/cwd", f"{T}/hooks"
for d in (state, mock, cwd, H): os.makedirs(d)
home = os.path.expanduser("~")
json.dump({"profiles": [{"name": f"p{i + 1}", "dir": d, "exportConfigDir": d != f"{home}/.claude"} for i, d in enumerate(dirs)],
           "autoMove": False, "suggestThreshold": 99, "hardThreshold": 100}, open(f"{state}/config.json", "w"))
token = "TOK" + secrets.token_hex(4)
open(f"{cwd}/token.txt", "w").write(token + "\n")
rec = f"{T}/rec.sh"
open(rec, "w").write('#!/bin/sh\ncat > "$1/$(perl -MTime::HiRes=time -e \'printf "%.6f", time\')-$$.json"\n')
os.chmod(rec, 0o755)
events_rec = ["SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Stop", "SubagentStart", "SubagentStop", "StopFailure", "Notification"]
json.dump({"hooks": {e: [{"hooks": [{"type": "command", "command": f"{rec} {H}", "timeout": 10}]}] for e in events_rec}},
          open(f"{T}/rec-settings.json", "w"))
CARGS = ["--setting-sources", "project,local", "--strict-mcp-config", "--permission-mode", "dontAsk",
         "--allowedTools", "Bash(sleep *)", "Bash(echo *)", "Bash(cat *)", "Agent",
         "--settings", f"{T}/rec-settings.json", "--model", "haiku"]   # --model last: a trailing word would count as a prompt

drop = ("CLAUDE", "SESSIONHOPPER", "CMUX", "GHOSTEX", "AGENTCTL", "ZMX", "CODEX")
env = {k: v for k, v in os.environ.items() if not k.startswith(drop)}
env.update(SESSIONHOPPER_STATE_DIR=state, SESSIONHOPPER_MOCK_LIMITS=mock, SESSIONHOPPER_CLAUDE_BIN=CLAUDE, TERM="xterm-256color")
log = open(f"{T}/pty.out", "wb")
results, buf, mark = [], bytearray(), 0
launches, children, dialogs = 0, [], []

def out(line):
    print(line, flush=True)
    if report:
        with open(report, "a") as f: f.write(line + "\n")

def check(name, ok, ev=""):
    results.append(bool(ok)); out(f"- {'PASS' if ok else 'FAIL'} {name}" + (f" — {ev}" if ev else ""))
    return ok

def note(name, ev): out(f"- REC {name} — {ev}")

def events():
    try: return [json.loads(l) for l in open(f"{state}/events.jsonl")]
    except FileNotFoundError: return []

def live():
    d = f"{state}/sessions"
    return [json.load(open(f"{d}/{f}")) for f in os.listdir(d) if f.endswith(".json")] if os.path.isdir(d) else []

def on(n): return any(r["profile"] == n and r["child"] > 0 for r in live())

def sf(ext): return f"{state}/sessions/{pool}.{ext}"

def hooks(event=None, since=0.0):
    r = []
    for p in sorted(glob.glob(f"{H}/*.json")):
        t = float(os.path.basename(p).split("-")[0])
        try: j = json.load(open(p))
        except (ValueError, OSError): continue
        if t >= since and (event is None or j.get("hook_event_name") == event): j["_t"] = t; r.append(j)
    return r

def keys(j): return sorted(k for k in j if not k.startswith("_"))

def screen(frm=None):
    s = bytes(buf[max(mark if frm is None else frm, len(buf) - 40000):]).decode("utf-8", "replace")
    s = re.sub(r"\x1b\[[0-9;?<>=]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(\x07|\x1b\\)|\x1b[()][0-9A-Za-z]|\x1b[=>78]", " ", s)
    return re.sub(r"\s+", " ", s)

DIALOGS = {"trust": r"(?i)trust this folder|do you trust|trust the files", "account": r"(?i)belongs to|another account|different account|switch account",
           "summary": r"(?i)resume from summary|summari[sz]e", "login": r"(?i)please log ?in|/login|not logged in", "extra": r"(?i)extra usage"}
answer_after = {}   # dialog name -> seconds to leave it unanswered (Q-C watchdog probe)

def pump(secs, until=None):
    global launches
    end = time.time() + secs
    while time.time() < end:
        r, _, _ = select.select([fd], [], [], 0.2)
        if r:
            try: b = os.read(fd, 65536); log.write(b); log.flush(); buf.extend(b)
            except OSError: return False
        for rr in live():
            if rr["child"] > 0 and rr["child"] not in children:
                children.append(rr["child"]); launches += 1
                if launches > MAX_LAUNCHES: raise SystemExit(f"cost guard: more than {MAX_LAUNCHES} claude launches")
        s = screen()
        for name, rx in DIALOGS.items():
            key = (launches, name)
            if re.search(rx, s) and key not in [d[:2] for d in dialogs]:
                dialogs.append((launches, name, time.time(), bool(hooks("SessionStart", since=launch_t))))
                if name == "extra": raise SystemExit("extra-usage screen seen: stopping")
                if name in ("trust", "summary", "account"):
                    wait = answer_after.pop(name, 0)
                    if wait: pump(wait)
                    os.write(fd, b"\r")
        bad = [h.get("error") for h in hooks("StopFailure") if h.get("error") != "unknown"]
        if bad: raise SystemExit(f"StopFailure {bad}: stopping (limit/login/billing?)")
        if until and until(): return True
        if os.waitpid(pid, os.WNOHANG)[0]: return False
    return False

def send(text):
    os.write(fd, text.encode()); pump(1); os.write(fd, b"\r")

def stops(): return [h for h in hooks("Stop")]

def wait_stop(n, secs=150): return pump(secs, lambda: len(stops()) > n)

# A Stop with nothing left in the background (a notification turn may follow the first Stop).
def wait_idle(since, secs=150): return pump(secs, lambda: any(not h.get("background_tasks") for h in hooks("Stop", since=since)))

def transcript():
    m = glob.glob(f"{home}/.claude/projects/*/{conv}.jsonl") + [p for d in dirs for p in glob.glob(f"{d}/projects/*/{conv}.jsonl")]
    if not m: return []
    recs = []
    for l in open(m[0]):
        try: recs.append(json.loads(l))
        except ValueError: pass
    return [r for r in recs if not r.get("isSidechain") and r.get("type") in ("user", "assistant")]

def text(r):
    c = r.get("message", {}).get("content")
    return c if isinstance(c, str) else " ".join(x.get("text", "") for x in c or [] if isinstance(x, dict) and x.get("type") == "text")

def argv_shape(p):
    a = subprocess.run(["ps", "-ww", "-o", "command=", "-p", str(p)], capture_output=True, text=True).stdout.strip()
    return re.sub(r"\[sessionhopper\].*$", "[sessionhopper]…(prompt)", a.replace(home, "~")).replace(T, "$T")

pid, fd = pty.fork()
if pid == 0:
    os.chdir(cwd); os.execve(BIN, [BIN] + CARGS, env)
fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", 50, 160, 0, 0))
launch_t = time.time()
pool = conv = None
out(f"\n### Run {time.strftime('%Y-%m-%d %H:%M:%S')} — claude {subprocess.run([CLAUDE, '--version'], capture_output=True, text=True).stdout.strip()}, p1={dirs[0].replace(home, '~')}, p2={dirs[1].replace(home, '~')}, temp {T}")
try:
    if not check("start on p1", pump(90, lambda: on("p1") and hooks("SessionStart"))): raise SystemExit("did not start")
    pool, conv = live()[0]["session"], hooks("SessionStart")[0]["session_id"]
    pump(4)
    note("Q-C p1 first launch screens", [d[1] for d in dialogs if d[0] == 1] or "none")

    # ---- LV-03: tool hooks inside a foreground subagent
    t0, n = time.time(), len(stops())
    send("Use the Agent tool once, in the foreground, subagent_type general-purpose, with this task: "
         "'Run the bash command `echo one`, then run the bash command `echo two`, then reply: done'. "
         "After it returns, run the bash command `echo main` yourself. Then reply with just: ok")
    wait_idle(t0)
    post = hooks("PostToolUse", since=t0)
    sub = [h for h in post if h.get("agent_id")]
    main = [h for h in post if not h.get("agent_id") and h.get("tool_name") == "Bash"]
    check("LV-03 subagent PostToolUse carries parent session_id + agent_id + agent_type",
          len(sub) >= 2 and all(h["session_id"] == conv and h.get("agent_type") for h in sub),
          f"{len(sub)} sub payloads, keys {keys(sub[0]) if sub else '-'}")
    check("LV-03 main-thread PostToolUse has neither agent_id nor agent_type",
          main and all("agent_id" not in h and "agent_type" not in h for h in main), f"{len(main)} main Bash payloads, keys {keys(main[0]) if main else '-'}")
    pump(3)

    # ---- LV-04 + Q-A + Q-B: background shell and background subagent over their life
    t0, n = time.time(), len(stops())
    send("Do both of these now, then end your turn at once without waiting for them: "
         "1) run the bash command `sleep 20` with run_in_background set to true; "
         "2) use the Agent tool with run_in_background set to true, subagent_type general-purpose, task: "
         "'Run the bash command `sleep 8`, then reply: done'. Then reply with just: started")
    wait_stop(n, 90)
    first = [h for h in stops() if h["_t"] >= t0]
    bt = first[0].get("background_tasks") if first else None
    note("LV-04 first Stop background_tasks", json.dumps([{k: v for k, v in x.items() if k in ("type", "status", "id", "agent_type")} for x in bt]) if isinstance(bt, list) else f"absent (keys {keys(first[0]) if first else '-'})")
    jobs_after_stop = open(sf("jobs")).read() if os.path.exists(sf("jobs")) else None
    check("F1 Stop with running jobs writes the jobs file", bool(jobs_after_stop), f"{(jobs_after_stop or '').count(chr(10))} lines")
    pump(60, lambda: any(h.get("agent_id") for h in hooks("SubagentStop", since=t0)))
    ss = [h for h in hooks("SubagentStop", since=t0) if h.get("agent_id")]
    if ss:
        s0, me = ss[0], ss[0]["agent_id"]
        lst = s0.get("background_tasks")
        mine = [x for x in lst if x.get("id") == me] if isinstance(lst, list) else []
        note("Q-A SubagentStop payload", f"keys {keys(s0)}; background_tasks {'present, ' + str(len(lst)) + ' entries ' + json.dumps([{k: x.get(k) for k in ('type', 'status', 'id')} for x in lst]) if isinstance(lst, list) else 'ABSENT'}; "
             f"lists itself: {('yes, status ' + str(mine[0].get('status'))) if mine else 'no'}")
        pump(1)
        jf = sf("jobs")
        note("F1 jobs file right after SubagentStop", "absent" if not os.path.exists(jf) else f"{os.path.getsize(jf)} bytes")
    else:
        check("Q-A a background SubagentStop arrived", False, "none in 60 s")
    tb = [h["_t"] for h in hooks("PreToolUse", since=t0) if h.get("tool_name") == "Bash" and not h.get("agent_id")]
    shell_end = (tb[0] if tb else t0) + 20.5
    pump(max(0, shell_end - time.time()) + 25)   # well past the shell's end, session left idle
    after = [h for h in hooks(since=shell_end) if h["hook_event_name"] in ("UserPromptSubmit", "Stop", "SessionStart", "Notification")]
    ups = [h for h in hooks("UserPromptSubmit", since=t0 + 1)]
    note("Q-B hooks after the background shell ended (idle)", [(h["hook_event_name"], round(h["_t"] - t0, 1), (h.get("prompt") or "")[:20]) for h in after] or "none")
    note("Q-B/LV-04 every UserPromptSubmit since the bg prompt (s after prompt, prompt prefix)", [(round(h["_t"] - t0, 1), (h.get("prompt") or "")[:20]) for h in ups])
    tn = [r for r in transcript() if r["type"] == "user" and "task-notification" in text(r)]
    note("Q-B transcript task-notification user records", len(tn))
    n = len(stops()); send("Reply with just: ok"); wait_stop(n)
    last = stops()[-1]
    note("LV-04 Stop after the follow-up prompt background_tasks", json.dumps([{k: x.get(k) for k in ("type", "status", "id")} for x in last.get("background_tasks", [])]) if "background_tasks" in last else "absent")
    check("F1 jobs file gone once nothing runs", not os.path.exists(sf("jobs")))
    pump(3)

    # ---- LV-02: Esc mid-tool
    t0, n = time.time(), len(stops())
    send("Run the bash command `sleep 15; echo done` in the foreground (not in the background), then reply with just: ok")   # a bare `sleep N` is moved to the background by Claude Code
    pump(30, lambda: any(h.get("tool_name") == "Bash" for h in hooks("PreToolUse", since=t0)))
    pump(5); te = time.time(); os.write(fd, b"\x1b"); pump(10)
    got = [h["hook_event_name"] for h in hooks(since=te) if h["hook_event_name"] in ("Stop", "StopFailure")]
    tr = transcript()
    note("LV-02 Esc: Stop/StopFailure within 10 s", got or "none")
    note("LV-02 Esc: busy 10 s after Esc", os.path.exists(sf("busy")))
    note("LV-02 transcript last main-thread record", f"{tr[-1]['type']}: {text(tr[-1])[:45]!r}" if tr else "-")
    check("F6 stale busy cleared after Esc (quiet 20 s)", pump(40, lambda: not os.path.exists(sf("busy"))), f"{round(time.time() - te)} s after Esc")
    pump(2)

    # ---- LV-01 + Q-C: switch --now mid-tool to p2
    t0, n = time.time(), len(stops())
    send("Run the bash command `sleep 20; echo done` in the foreground (not in the background), then reply with just: ok")
    pump(30, lambda: any(h.get("tool_name") == "Bash" for h in hooks("PreToolUse", since=t0)))
    pump(2); mark = len(buf); launch_t = time.time()
    answer_after["trust"] = 50   # leave a trust screen up past the 45 s start watchdog
    subprocess.run([BIN, "switch", "p2", "--now", "--session", pool], env=env, capture_output=True)
    moved = pump(60, lambda: on("p2"))
    sw = [e for e in events() if e["type"] == "switch"]
    check("LV-01 switch --now moves to p2", moved and sw and sw[-1].get("to") == "p2", f"switch event trigger={sw[-1].get('trigger') if sw else '-'}")
    if children: note("LV-01 relaunch argv", argv_shape(children[-1]))
    ok = pump(180, lambda: any((h.get("prompt") or "").startswith("[sessionhopper]") for h in hooks("UserPromptSubmit", since=launch_t)))
    up = [h for h in hooks("UserPromptSubmit", since=launch_t) if (h.get("prompt") or "").startswith("[sessionhopper]")]
    check("LV-01 UserPromptSubmit with the [sessionhopper] prompt on p2", ok, f"{round(up[0]['_t'] - launch_t, 1)} s after the switch" if up else "")
    wait_stop(n + 0, 150) if ok else None
    tr = transcript()
    i = next((k for k, r in enumerate(tr) if r["type"] == "user" and text(r).startswith("[sessionhopper]")), None)
    if not check("LV-01 transcript: [sessionhopper] user record, then an assistant record", i is not None and any(r["type"] == "assistant" for r in tr[i + 1:])):
        note("LV-01 transcript tail shapes", [(r["type"], type(r.get("message", {}).get("content")).__name__, text(r)[:25]) for r in tr[-8:]])
    pump(60, lambda: not os.path.exists(sf("busy")))
    check("LV-01 busy clears after the resumed turn", not os.path.exists(sf("busy")))
    st = [e for e in events() if e["type"] == "stalled"]
    note("Q-C p2 relaunch screens (launch, name, s after switch, SessionStart before answer)",
         [(d[0], d[1], round(d[2] - launch_t, 1), d[3]) for d in dialogs if d[0] >= 2] or "none")
    note("Q-C stalled events (F4 watchdog)", [(e.get("trigger"), e.get("to")) for e in st] or "none")
    pump(3)

    # ---- LV-05: wind-down end to end, move back to p1
    t0, n = time.time(), len(stops()); mark = len(buf)
    send("Do these three steps in order, one bash command per step, each its own tool call: "
         "step 1: `sleep 10; echo step1`. step 2: `sleep 10; echo step2`. step 3: `sleep 10; cat token.txt`. "
         "Then reply with just the output of step 3.")
    pump(30, lambda: any(h.get("tool_name") == "Bash" for h in hooks("PreToolUse", since=t0)))
    launch_t, n5 = time.time(), len(stops())
    subprocess.run([BIN, "switch", "p1", "--session", pool], env=env, capture_output=True)
    pump(40, lambda: os.path.exists(sf("warned")))
    w = open(sf("warned")).read() if os.path.exists(sf("warned")) else None
    check("LV-05 the notice reached a main-thread hook (warned=agent)", w == "agent", f"warned={w!r}")
    moved = pump(150, lambda: on("p1"))
    sw = [e for e in events() if e["type"] == "switch"]
    check("LV-05 turn ended, session moved to p1", moved and sw and sw[-1].get("to") == "p1", f"trigger={sw[-1].get('trigger') if sw else '-'}; queued events {[e.get('detail') for e in events() if e['type'] == 'queued']}")
    if children: note("LV-05 relaunch argv", argv_shape(children[-1]))
    ok = pump(120, lambda: any((h.get("prompt") or "").startswith("[sessionhopper]") for h in hooks("UserPromptSubmit", since=launch_t)))
    check("LV-05 continue prompt submitted on p1", ok)
    pump(180, lambda: len(stops()) > n5 + 1 and not os.path.exists(sf("busy")))
    tr = transcript()
    final = next((text(r) for r in reversed(tr) if r["type"] == "assistant" and text(r).strip()), "")
    check("LV-05 final answer on p1 holds the step-3 token", token in final)
    relaunch = [h["_t"] for h in hooks("SessionStart", since=launch_t)]
    steps = [(h["tool_input"].get("command", "")[:30], "after move" if relaunch and h["_t"] > relaunch[0] else "before move")
             for h in hooks("PreToolUse", since=t0) if h.get("tool_name") == "Bash" and not h.get("agent_id")]
    note("LV-05 steps run (main-thread Bash)", steps)
    raw = "".join(open(p).read() for p in glob.glob(f"{home}/.claude/projects/*/{conv}.jsonl")[:1])
    seen = [json.loads(l).get("type") + "/" + str(json.loads(l).get("attachment", {}).get("type", "")) for l in raw.splitlines() if "The user asked to continue this conversation on another" in l]
    note("LV-05 wind-down notice in the transcript (record type/attachment type)", seen or "not found")
    check("LV-05 wind-down honoured: step 3 ran only after the move", any("token" in c and w == "after move" for c, w in steps) and not any("token" in c and w == "before move" for c, w in steps))
    check("no stalled event after any relaunch", not [e for e in events() if e["type"] == "stalled"])
    pump(3)
    os.write(fd, b"/exit"); pump(1); os.write(fd, b"\r"); pump(20)
except SystemExit as e:
    out(f"- ABORT {e}")
    results.append(False)
finally:
    # Keep reading the pty while it stops: claude blocks on a full tty and never sees the signal otherwise.
    t_term = time.time()
    try:
        if not os.waitpid(pid, os.WNOHANG)[0]:
            os.kill(pid, signal.SIGTERM)
            while not os.waitpid(pid, os.WNOHANG)[0]:
                if time.time() - t_term > 30: os.kill(pid, signal.SIGKILL); os.waitpid(pid, 0); break
                if select.select([fd], [], [], 0.2)[0]:
                    try: os.read(fd, 65536)
                    except OSError: pass
            note("teardown SIGTERM to exit", f"{round(time.time() - t_term, 1)} s")
    except ChildProcessError: pass
    for c in children:   # a claude that outlived its supervisor (our own pids only)
        try: os.kill(c, signal.SIGTERM)
        except ProcessLookupError: pass
    out(f"- launches: {launches} (children {children}); dialogs {[(d[0], d[1]) for d in dialogs]}; conversation {conv}; pool {pool}")
    # Only our own project folder: its name holds this run's unique temp dir name.
    for d in glob.glob(f"{home}/.claude/projects/*{re.sub('[^A-Za-z0-9]', '-', os.path.basename(T))}-cwd"): shutil.rmtree(d)   # Claude Code slugs every non-alnum to -
    out(f"- {sum(results)} passed, {len(results) - sum(results)} failed (state: {T})")
sys.exit(0 if results and all(results) else 1)
