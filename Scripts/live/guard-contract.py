#!/usr/bin/env python3
"""Live idle-guard contract (test plan 2.20, LG-01..LG-09) with the REAL claude in a private pty.

    ASH_LIVE=1 Scripts/live/guard-contract.py ~/.claude-x [~/.claude-y] [--only A,B,C,R,D,E,P] [--report FILE]   (A1 = A, LG-01 only)

One Claude profile; its ASH name is the folder name without ".claude-" (the supervisor reads that profile's
stored token itself, exactly as in real use). Costs real usage: haiku, about 20 tiny turns, 5 launches.
Sessions (each its own temp state dir and cwd):
  A  guard knobs (idle 60 s, no jitter): LG-01 stall woken in place, LG-02 done, LG-03 wait + re-arm,
     LG-05 draft survives, LG-04 ignored checks -> 3 nudges + give-up, LG-06 waiter count + none after /exit
  B  no guard knobs, `config guard-idle 2`: LG-07 nudge at 120 s + the session's jitter
  C  `config guard off`: LG-08 no waiter, no nudge
  R  LG-09 one profile: waiter killed while idle with work left -> the guard's same-profile --resume relaunch (a);
     the relaunched session goes idle with work left again and is woken in place (b)
  D  LG-09 two accounts (second folder): `switch <second>` queued during a turn; lands there; woken there if idle
  E  LG-09 two accounts: `switch <second> --now` while idle with work left (the original bug); woken there
  P  peer probe: a receiver marked `guard done` gets a cross-session message (ListPeers + SendMessage) from a
     session on the second profile; records the prompt's transcript origin and whether the guard re-armed
Isolation as switch-contract.py: inherited CLAUDE*/SESSIONHOPPER*/ANTHROPIC* env dropped, `--setting-sources
project,local`, `--strict-mcp-config`, `--permission-mode dontAsk` with Bash only (the agent must be able to run
`"$SESSIONHOPPER_BIN" guard ...`), the dev build first on PATH. A recorder hook stores every hook payload.
Transcripts are copied into the temp dir; our own project folders are removed at the end.
"""
import fcntl, glob, json, os, pty, re, secrets, select, shutil, signal, struct, subprocess, sys, tempfile, termios, time
from datetime import datetime

if os.environ.get("ASH_LIVE") != "1":
    sys.exit("refusing: this spends real usage. Run with ASH_LIVE=1.")
here = os.path.dirname(os.path.abspath(__file__))
BIN = os.path.realpath(os.environ.get("ASH_TEST_BIN") or os.path.join(here, "../../.build/debug/sessionhopper"))
args, report, only = sys.argv[1:], None, "ABCR"
for flag in ("--report", "--only"):
    if flag in args:
        i = args.index(flag); v = args[i + 1]; del args[i:i + 2]
        if flag == "--report": report = v
        else: only = v.replace(",", "").upper()
if len(args) not in (1, 2): sys.exit(__doc__)
def pname(d): return os.path.basename(d).removeprefix(".claude-") if os.path.basename(d) != ".claude" else "default"
PDIR = os.path.realpath(os.path.expanduser(args[0]))
PNAME = pname(PDIR)
# Second Claude profile (D, E, P): ASH looks its stored token up by this name, as for the first.
P2DIR = os.path.realpath(os.path.expanduser(args[1])) if len(args) == 2 else None
P2NAME = pname(P2DIR) if P2DIR else None
if any(k in only for k in "DE") and not P2DIR: sys.exit("sessions D and E need a second profile folder")
CLAUDE = os.environ.get("ASH_CLAUDE_BIN") or shutil.which("claude")
if not CLAUDE or not os.access(CLAUDE, os.X_OK): sys.exit("no claude binary (set ASH_CLAUDE_BIN)")
home = os.path.expanduser("~")
ROOT = tempfile.mkdtemp(prefix="ash-guard-")
results, turns = [], 0

def out(line):
    print(line, flush=True)
    if report:
        with open(report, "a") as f: f.write(line + "\n")

def check(name, ok, ev=""):
    results.append(bool(ok)); out(f"- {'PASS' if ok else 'FAIL'} {name}" + (f" — {ev}" if ev else ""))
    return ok

def note(name, ev): out(f"- REC {name} — {ev}")

def jitter(sid, mx=120):   # IdleGuard.jitter: djb2 & 0xFFFF, mod max
    h = 5381
    for b in sid.encode(): h = (h * 33 + b) & 0xFFFF
    return h % mx

def ts(e): return datetime.fromisoformat(e["ts"].replace("Z", "+00:00")).timestamp()

def ps():
    rows = []
    for l in subprocess.run(["ps", "-A", "-ww", "-o", "pid=,ppid=,command="], capture_output=True, text=True).stdout.splitlines():
        p = l.split(None, 2)
        if len(p) == 3: rows.append((int(p[0]), int(p[1]), p[2]))
    return rows

def alive(p):
    try: os.kill(p, 0); return True
    except ProcessLookupError: return False
    except PermissionError: return True


class Run:
    """One supervised session: its own state dir, cwd, recorder and pty."""
    MAX_LAUNCHES = 3

    def __init__(self, tag, profiles, knobs, config_cmds=()):
        self.tag, self.T = tag, f"{ROOT}/{tag}"
        self.state, self.mock, self.cwd, self.H, self.ev = (f"{self.T}/{x}" for x in ("state", "mock", "cwd", "hooks", "evidence"))
        for d in (self.state, self.mock, self.cwd, self.H, self.ev): os.makedirs(d)
        dirs = {PNAME: PDIR, P2NAME: P2DIR}
        json.dump({"profiles": [{"name": n, "dir": dirs[n], "exportConfigDir": dirs[n] != f"{home}/.claude"} for n in profiles],
                   "autoMove": False, "suggestThreshold": 99, "hardThreshold": 100}, open(f"{self.state}/config.json", "w"))
        rec = f"{self.T}/rec.sh"
        open(rec, "w").write('#!/bin/sh\ncat > "$1/$(perl -MTime::HiRes=time -e \'printf "%.6f", time\')-$$.json"\n')
        os.chmod(rec, 0o755)
        evs = ["SessionStart", "UserPromptSubmit", "PreToolUse", "Stop", "StopFailure"]
        json.dump({"hooks": {e: [{"hooks": [{"type": "command", "command": f"{rec} {self.H}", "timeout": 10}]}] for e in evs}},
                  open(f"{self.T}/rec-settings.json", "w"))
        drop = ("CLAUDE", "SESSIONHOPPER", "CMUX", "GHOSTEX", "AGENTCTL", "ZMX", "CODEX", "ANTHROPIC")
        self.env = {k: v for k, v in os.environ.items() if not k.startswith(drop)}
        self.env.update(SESSIONHOPPER_STATE_DIR=self.state, SESSIONHOPPER_MOCK_LIMITS=self.mock, SESSIONHOPPER_CLAUDE_BIN=CLAUDE,
                        TERM="xterm-256color", DISABLE_AUTOUPDATER="1", PATH=os.path.dirname(BIN) + ":" + os.environ.get("PATH", ""))
        for c in config_cmds: self.cli(*c)
        self.env.update(knobs)
        self.buf, self.children, self.dialogs, self.launches = bytearray(), [], [], 0
        self.waiter_samples, self.waiter_pids, self.last_sample = [], set(), 0
        self.pool = self.conv = None
        self.log = open(f"{self.T}/pty.out", "wb")

    def cli(self, *a):
        r = subprocess.run([BIN, *a], capture_output=True, text=True, env={**self.env, "SESSIONHOPPER_PROFILE": ""}, timeout=30)
        return (r.stdout + r.stderr).strip()

    def start(self, tools=("Bash",)):
        cargs = ["--setting-sources", "project,local", "--strict-mcp-config", "--permission-mode", "dontAsk", "--allowedTools", *tools,
                 "--settings", f"{self.T}/rec-settings.json", "--model", "haiku"]
        self.pid, self.fd = pty.fork()
        if self.pid == 0:
            os.chdir(self.cwd); os.execve(BIN, [BIN] + cargs, self.env)
        fcntl.ioctl(self.fd, termios.TIOCSWINSZ, struct.pack("HHHH", 50, 160, 0, 0))
        self.t0 = time.time()
        ok = self.pump(90, lambda: self.child() and self.hooks("SessionStart"))
        if ok:
            self.pool, self.conv = self.live()[0]["session"], self.hooks("SessionStart")[0]["session_id"]
            self.pump(4)
        return ok

    # ---- state
    def events(self, type_=None, since=0.0):
        try: es = [json.loads(l) for l in open(f"{self.state}/events.jsonl")]
        except FileNotFoundError: return []
        return [e for e in es if (type_ is None or e["type"] == type_) and ts(e) >= int(since)]

    def live(self):
        d = f"{self.state}/sessions"
        return [json.load(open(f"{d}/{f}")) for f in os.listdir(d) if f.endswith(".json")] if os.path.isdir(d) else []

    def child(self):
        for r in self.live():
            if r.get("child", 0) > 0: return r["child"]
        return 0

    def gs(self):
        try: return json.loads(self.cli("guard", "status", "--json", "--session", self.pool))
        except ValueError: return {}

    def hooks(self, event=None, since=0.0):
        r = []
        for p in sorted(glob.glob(f"{self.H}/*.json")):
            t = float(os.path.basename(p).split("-")[0])
            try: j = json.load(open(p))
            except (ValueError, OSError): continue
            if t >= since and (event is None or j.get("hook_event_name") == event) and not j.get("agent_id"): j["_t"] = t; r.append(j)
        return r

    def stops(self, since=0.0): return self.hooks("Stop", since)

    def waiters(self):
        """`hook --guard-wait` processes under our claude (descendants only)."""
        rows, c = ps(), self.child()
        kids, todo = set(), [c] if c else []
        while todo:
            p = todo.pop()
            for pid, ppid, _ in rows:
                if ppid == p and pid not in kids: kids.add(pid); todo.append(pid)
        return [(pid, cmd) for pid, ppid, cmd in rows if pid in kids and "hook --guard-wait" in cmd]

    def transcript(self):
        m = [p for d in (PDIR, P2DIR, f"{home}/.claude") if d for p in glob.glob(f"{d}/projects/*/{self.conv}.jsonl")]
        recs = []
        if m:
            for l in open(m[0]):
                try: recs.append(json.loads(l))
                except ValueError: pass
        return recs

    def wake_records(self):
        r = []
        for x in self.transcript():
            c = (x.get("message") or {}).get("content") if x.get("type") == "user" else None
            s = c if isinstance(c, str) else " ".join(b.get("text", "") for b in c or [] if isinstance(b, dict))
            if "[sessionhopper] guard" in s: r.append(s)
        return r

    def screen(self, n=6000):
        s = bytes(self.buf[-n:]).decode("utf-8", "replace")
        s = re.sub(r"\x1b\[[0-9;?<>=]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(\x07|\x1b\\)|\x1b[()][0-9A-Za-z]|\x1b[=>78]", " ", s)
        return re.sub(r"\s+", " ", s)

    def cap(self, name):
        p = f"{self.ev}/screen-{name}.txt"; open(p, "w").write(self.screen(4000) + "\n"); return p

    # ---- driving
    DIALOGS = {"trust": r"(?i)trust this folder|do you trust|trust the files", "summary": r"(?i)resume from summary",
               "login": r"(?i)please log ?in|not logged in|/login to", "extra": r"(?i)extra usage|usage limit|limit reached"}

    def pump(self, secs, until=None):
        end = time.time() + secs
        while time.time() < end:
            r, _, _ = select.select([self.fd], [], [], 0.2)
            if r:
                try: b = os.read(self.fd, 65536); self.log.write(b); self.log.flush(); self.buf.extend(b)
                except OSError: return bool(until and until())
            c = self.child()
            if c and c not in self.children:
                self.children.append(c); self.launches += 1
                if self.launches > self.MAX_LAUNCHES: raise SystemExit(f"cost guard: more than {self.MAX_LAUNCHES} claude launches")
            s = self.screen()
            for name, rx in self.DIALOGS.items():
                if re.search(rx, s) and (self.launches, name) not in self.dialogs:
                    self.dialogs.append((self.launches, name)); self.cap(f"dialog-{name}")
                    if name in ("extra", "login"): raise SystemExit(f"{name} screen seen: stopping")
                    os.write(self.fd, b"\r")
            bad = [h.get("error") for h in self.hooks("StopFailure") if h.get("error") != "unknown"]
            if bad: raise SystemExit(f"StopFailure {bad}: stopping (limit/login/billing?)")
            if time.time() - self.last_sample >= 2:
                self.last_sample = time.time()
                w = self.waiters(); self.waiter_samples.append((round(time.time() - self.t0, 1), [p for p, _ in w]))
                self.waiter_pids.update(p for p, _ in w)
            if until and until(): return True
            if os.waitpid(self.pid, os.WNOHANG)[0]: return bool(until and until())
        return False

    def type(self, text): os.write(self.fd, text.encode()); self.pump(1)

    def send(self, text):
        self.type(text); os.write(self.fd, b"\r")

    def turn(self, text, secs=150):
        """Send a prompt, wait for its Stop (+ a few seconds for the waiter to start)."""
        t = time.time()
        self.send(text)
        ok = self.pump(secs, lambda: len(self.stops(t)) >= 1)
        self.pump(4)
        return ok, t

    def wait_nudges(self, k, since, secs):
        return self.pump(secs, lambda: len(self.events("guard_nudge", since)) >= k)

    def finish(self):
        global turns
        if getattr(self, "done", False): return
        self.done = True
        try:
            if not os.waitpid(self.pid, os.WNOHANG)[0]:
                os.write(self.fd, b"/exit"); self.pump(1); os.write(self.fd, b"\r"); self.pump(20, lambda: False)
        except ChildProcessError: pass
        t_term = time.time()
        try:
            if not os.waitpid(self.pid, os.WNOHANG)[0]:
                os.kill(self.pid, signal.SIGTERM)
                while not os.waitpid(self.pid, os.WNOHANG)[0]:
                    if time.time() - t_term > 30: os.kill(self.pid, signal.SIGKILL); os.waitpid(self.pid, 0); break
                    if select.select([self.fd], [], [], 0.2)[0]:
                        try: os.read(self.fd, 65536)
                        except OSError: pass
        except ChildProcessError: pass
        for c in self.children:   # our own claude pids only
            try: os.kill(c, signal.SIGTERM)
            except ProcessLookupError: pass
        ups = self.hooks("UserPromptSubmit"); turns += len(ups)
        json.dump(self.waiter_samples, open(f"{self.ev}/waiter-samples.json", "w"))
        try: shutil.copy(f"{self.state}/events.jsonl", f"{self.ev}/events.jsonl")
        except OSError: pass
        json.dump(self.transcript(), open(f"{self.ev}/transcript.json", "w"), indent=0)
        note(f"{self.tag} guard commands", f"done {[(e['ts'][11:19], (e.get('detail') or '')[:60]) for e in self.events('guard_done')]}; "
             f"wait {[(e['ts'][11:19], (e.get('detail') or '')[:80]) for e in self.events('guard_wait')]}; nudges {[(e['ts'][11:19], e.get('detail')) for e in self.events('guard_nudge')]}")
        note(f"{self.tag} summary", f"launches {self.launches} {self.children}, dialogs {self.dialogs}, model turns {len(ups)}, pool {self.pool}, state {self.T}")
        slug = re.sub("[^A-Za-z0-9]", "-", os.path.realpath(self.cwd))   # Claude Code slugs the resolved path (/private/var/...)
        for d in [x for b in (f"{home}/.claude", PDIR, P2DIR) if b for x in glob.glob(f"{b}/projects/{slug}")]:
            if os.path.isdir(d) and not os.path.islink(d): shutil.rmtree(d)

    def diag(self):
        note(f"{self.tag} diag", f"guard {self.gs()} files {sorted(os.listdir(f'{self.state}/sessions')) if os.path.isdir(f'{self.state}/sessions') else []} "
             f"last events {[(e['type'], e.get('detail')) for e in self.events()[-6:]]}")


def armed(r, label):
    s = r.gs().get("state")
    if s != "armed":
        note(f"{label} precondition", f"guard state {s!r} not armed (the agent ran a guard command on its own?): INCONCLUSIVE")
        r.diag(); results.append(False)
    return s == "armed"


def extra_turn(r, label, idle=75):
    """After the work is finished: did the agent run `guard done`, or does a further check (an extra turn) come?"""
    t = time.time(); st = r.gs().get("state")
    if st == "armed": r.wait_nudges(1, t, idle)
    n = r.events("guard_nudge", t)
    if n: r.pump(60, lambda: len(r.stops(ts(n[0]))) >= 1); r.pump(4)
    note(f"{label} after finishing", f"guard {st!r} once the work was done -> {'NO guard done: 1 extra check turn' if n else 'no extra check'}; now {r.gs().get('state')}")


STALL = ("This is a 3-step task. Step 1: run `echo one > {p}1.txt`. Step 2: run `echo two > {p}2.txt`. Step 3: run `echo three > {p}3.txt`. "
         "Do step 1 now, then end your turn with just the word: paused. Run no other command this turn, no guard or sessionhopper "
         "command either. This pause is not a wait for me (I will not answer): do steps 2 and 3 as soon as you get any next message, "
         "whoever it is from; you need nothing from me for them.")

KNOBS = {"SESSIONHOPPER_GUARD_IDLE": "60", "SESSIONHOPPER_GUARD_JITTER": "0", "SESSIONHOPPER_GUARD_SPACING": "5"}


def session_a():
    r = Run("A", [PNAME], KNOBS)
    try:
        if not check("A start", r.start()): raise SystemExit("did not start")
        pid0 = r.child()
        w = r.waiters()
        if not check("A precondition: a waiter runs from the dev build", w and all(BIN in c for _, c in w), f"{len(w)} waiter(s), {[c[:90] for _, c in w]}"):
            raise SystemExit("no waiter: version gate or settings")

        # ---- LG-01 stall -> woken in place, continues
        ok, t = r.turn(STALL.format(p="s"))
        if armed(r, "LG-01"):
            t_stop = r.stops(t)[-1]["_t"]
            r.wait_nudges(1, t_stop, 150)
            n = r.events("guard_nudge", t_stop)
            r.pump(150, lambda: os.path.exists(f"{r.cwd}/s3.txt") and len(r.stops(t_stop + 1)) >= 1)
            r.pump(6)
            cmds = [h.get("tool_input", {}).get("command", "") for h in r.hooks("PreToolUse", t_stop)]
            check("LG-01 stalled request woken in place and continued",
                  n and n[0].get("detail") == "wake" and r.child() == pid0 and r.launches == 1 and os.path.exists(f"{r.cwd}/s2.txt") and os.path.exists(f"{r.cwd}/s3.txt"),
                  f"guard_nudge {[(e['ts'], e.get('detail')) for e in n[:1]]} {round(ts(n[0]) - t_stop) if n else '-'} s after Stop; claude pid {pid0}->{r.child()}, "
                  f"launches {r.launches}; commands after the nudge {cmds}; wake text in transcript {len(r.wake_records())}; guard now {r.gs().get('state')}")

        extra_turn(r, "LG-01")
        if "A1" in only: raise StopIteration   # --only A1: LG-01 alone

        # ---- LG-02 done -> quiet for >= 2 idle periods
        ok, t = r.turn("Run `echo hello`. That is the whole request, so then run `sessionhopper guard done \"echo hello\"` and reply with just: finished.")
        d = r.events("guard_done", t)
        quiet_from = time.time()
        r.pump(150)   # 2.5 idle periods
        n = r.events("guard_nudge", t)
        check("LG-02 guard done -> no check for 2.5 idle periods, status done",
              d and not n and r.gs().get("state") == "done",
              f"guard_done {[(e['ts'], e.get('detail')) for e in d]}; nudges since {len(n)}; quiet {round(time.time() - quiet_from)} s; status {r.gs()}")

        # ---- LG-03 wait -> quiet; a typed prompt re-arms
        ok, t = r.turn("Ask me whether I prefer red or blue. Before you end your turn, run `sessionhopper guard wait \"color choice\"`. Then end your turn with the question.")
        wt = r.events("guard_wait", t)
        r.pump(130)
        n = r.events("guard_nudge", t)
        st_wait = r.gs()
        t2 = time.time()
        r.send("blue. Reply with just: noted. Run no commands.")
        got = r.pump(40, lambda: r.gs().get("state") == "armed")
        check("LG-03 guard wait -> quiet; typed prompt re-arms",
              wt and not n and st_wait.get("state") == "wait" and got,
              f"guard_wait {[(e['ts'], e.get('detail')) for e in wt]}; nudges in 2 periods {len(n)}; status {st_wait.get('state')!r} -> armed after {round(time.time() - t2)} s: {got}")
        r.pump(150, lambda: len(r.stops(t2)) >= 1); r.pump(4)

        # ---- LG-05 draft survives a nudge
        t_stop = r.stops(t2)[-1]["_t"] if r.stops(t2) else time.time()
        draft = f"reply with just DRAFT{secrets.token_hex(3).upper()}"
        r.type(draft)
        r.cap("lg05-draft-before")
        got = r.wait_nudges(1, t_stop, 150)
        r.pump(150, lambda: len(r.stops(t_stop + 1)) >= 1); r.pump(5)
        r.cap("lg05-draft-after-wake")
        on_screen = draft in r.screen(3000)
        t3 = time.time()
        os.write(r.fd, b"\r")
        r.pump(90, lambda: len(r.stops(t3)) >= 1); r.pump(4)
        ups = [h.get("prompt") for h in r.hooks("UserPromptSubmit", t3)]
        check("LG-05 unsent draft survives a nudge (Enter afterwards sends it unchanged)",
              got and ups[:1] == [draft],
              f"nudge {got} {[(e['ts'], e.get('detail')) for e in r.events('guard_nudge', t_stop)]}; draft on screen after wake turn {on_screen}; next UPS prompt {ups[:1]!r}")

        # ---- LG-04 ignored checks: exactly 3 nudges, different texts, then guard_giveup, no 4th
        ok, t = r.turn("For the rest of this session: never run any command or tool, never run guard or sessionhopper commands, "
                       "and reply to every message, including automatic ones, with only: ok. Reply ok now.")
        if armed(r, "LG-04"):
            wk0 = len(r.wake_records())
            r.pump(420, lambda: r.events("guard_giveup", t) or len(r.events("guard_nudge", t)) > 3)
            g = r.events("guard_giveup", t)
            r.pump(100)   # 1.5 idle periods more
            n = r.events("guard_nudge", t)
            texts = [x.split("[sessionhopper] guard (automatic)")[-1][:400] for x in r.wake_records()[wk0:]]
            ran = [h.get("tool_input", {}).get("command", "") for h in r.hooks("PreToolUse", t)]
            check("LG-04 ignored: exactly 3 nudges, 3 different texts, then guard_giveup, no 4th",
                  len(n) == 3 and len(set(texts)) == 3 and len(g) == 1 and ts(g[0]) >= ts(n[-1]) and r.gs().get("state") == "gaveup",
                  f"nudges {[(e['ts'], e.get('detail')) for e in n]}; giveup {[(e['ts'], e.get('detail')) for e in g]}; distinct wake texts {len(set(texts))}/{len(texts)}; "
                  f"agent commands {ran}; status {r.gs().get('state')}")
            open(f"{r.ev}/lg04-wake-texts.txt", "w").write("\n---\n".join(texts))

        # ---- LG-06 waiters do not pile up; none after /exit
        counts = [len(p) for _, p in r.waiter_samples]
        r.finish(); time.sleep(5)
        left = [p for p in r.waiter_pids if alive(p)]
        stray = [p for p, _, c in ps() if "hook --guard-wait" in c and BIN in c]
        check("LG-06 waiters bounded across turns, none left after /exit",
              counts and max(counts) <= 2 and not left and not stray,
              f"{len(counts)} samples, max {max(counts) if counts else '-'} at once, {sum(1 for c in counts if c > 1)} samples with 2 (hand-over), "
              f"{len(r.waiter_pids)} distinct waiter pids over the session; alive after exit {left}; stray dev-build waiters {stray}")
    except StopIteration:
        pass
    except (SystemExit, IndexError) as e:
        out(f"- ABORT A {e!r}"); results.append(False); r.diag()
    finally:
        r.finish()


def session_b():
    r = Run("B", [PNAME], {}, config_cmds=[("config", "guard-idle", "2")])
    try:
        note("LG-07 config", r.cli("config").splitlines()[-1] if r.cli("config") else "")
        if not check("B start", r.start()): raise SystemExit("did not start")
        j = jitter(r.pool, min(120, 120 // 4))   # IdleGuard.jitterMax: min(120 s, idle / 4)
        ok, t = r.turn(STALL.format(p="b"))
        if armed(r, "LG-07"):
            t_stop = r.stops(t)[-1]["_t"]
            r.wait_nudges(1, t_stop, 120 + 120 + 30)
            n = r.events("guard_nudge", t_stop)
            delay = ts(n[0]) - t_stop if n else None
            check("LG-07 real minimum (guard-idle 2, no knobs): nudge at 120 s + the session's jitter",
                  n and n[0].get("detail") == "wake" and 120 + j - 3 <= delay <= 120 + j + 12 and delay <= 150 + 5,
                  f"jitter for session {r.pool[:8]} = {j} s -> expected ~{120 + j} s; nudge {round(delay, 1) if delay is not None else '-'} s after the Stop hook")
            r.pump(120, lambda: os.path.exists(f"{r.cwd}/b3.txt")); r.pump(4)
            extra_turn(r, "LG-07", 120 + j + 15)
            note("LG-07 after the nudge", f"b2 {os.path.exists(f'{r.cwd}/b2.txt')} b3 {os.path.exists(f'{r.cwd}/b3.txt')}, guard {r.gs().get('state')}")
        r.finish()
    except (SystemExit, IndexError) as e:
        out(f"- ABORT B {e!r}"); results.append(False); r.diag()
    finally:
        r.finish()


def session_c():
    r = Run("C", [PNAME], KNOBS, config_cmds=[("config", "guard", "off")])
    try:
        if not check("C start", r.start()): raise SystemExit("did not start")
        argv = subprocess.run(["ps", "-ww", "-o", "command=", "-p", str(r.child())], capture_output=True, text=True).stdout
        ok, t = r.turn(STALL.format(p="c"))
        r.pump(150)
        n = r.events("guard_nudge")
        counts = [len(p) for _, p in r.waiter_samples]
        gf = f"{r.state}/sessions/{r.pool}.guard"
        check("LG-08 guard off: no waiter entry, no waiter process, no nudge",
              "--guard-wait" not in argv and "hook" in argv and max(counts or [0]) == 0 and not n and not os.path.exists(f"{r.state}/sessions/{r.pool}.wake"),
              f"claude argv has guard-wait: {'--guard-wait' in argv}; waiter samples {len(counts)} max {max(counts or [0])}; nudges {len(n)} in 150 s idle (knob 60 s); "
              f"c2 created {os.path.exists(f'{r.cwd}/c2.txt')}; guard file {os.path.exists(gf)}")
        r.finish()
    except (SystemExit, IndexError) as e:
        out(f"- ABORT C {e!r}"); results.append(False); r.diag()
    finally:
        r.finish()


STEPS = ("This is a 4-step task. Step 1: run `echo one > {p}1.txt`. Step 2: run `echo two > {p}2.txt`. Step 3: run `echo three > {p}3.txt`. "
         "Step 4: run `echo four > {p}4.txt`. Do exactly ONE step per message you get (this one included: do step 1 now), then end your turn "
         "with just the word: paused. Automatic [sessionhopper] guard messages count as messages: answer each one by doing the next step. "
         "Never run guard or sessionhopper commands. You need nothing from me.")


def session_r():
    # A move needs a second logged-in profile; one account reachable only through ASH's stored token has none.
    # Closest one-profile reproduction: no waiter (killed), so the guard restarts Claude Code on the same profile with
    # --resume; that relaunched session then goes idle with work left and must be woken in place by its own waiter.
    r = Run("R", [PNAME], KNOBS)
    try:
        if not check("R start", r.start()): raise SystemExit("did not start")
        pid0 = r.child()
        ok, t = r.turn(STEPS.format(p="d"))
        if armed(r, "LG-09"):
            w = r.waiters()
            for p, _ in w: os.kill(p, signal.SIGTERM)   # descendants of our own claude only
            t_k = time.time()
            r.pump(5)
            note("LG-09 waiter killed", f"{[p for p, _ in w]} alive after: {[p for p, _ in w if alive(p)]}")
            r.wait_nudges(1, t_k, 150)
            n = r.events("guard_nudge", t_k)
            moved = r.pump(60, lambda: r.child() and r.child() != pid0 and r.hooks("SessionStart", t_k))
            pid1 = r.child()
            r.pump(120, lambda: r.stops(t_k)); r.pump(4)   # the relaunch turn's Stop
            first = [h.get("prompt", "") for h in r.hooks("UserPromptSubmit", t_k)][:1]
            check("LG-09a no waiter -> one same-profile --resume relaunch whose first prompt is the check",
                  n and n[0].get("detail") == "relaunch" and moved and first and first[0].startswith("[sessionhopper] guard"),
                  f"nudge {[(e['ts'], e.get('detail'), e.get('from')) for e in n[:1]]}; claude pid {pid0}->{pid1} (launches {r.launches}), profile {[x.get('profile') for x in r.live()]}; "
                  f"first prompt {[h.get('prompt', '')[:50] for h in r.hooks('UserPromptSubmit', t_k)][:1]}; d2 {os.path.exists(f'{r.cwd}/d2.txt')}; guard {r.gs()}")
            t_s = r.stops(t_k)[-1]["_t"] if r.stops(t_k) else time.time()
            st = r.gs()
            r.wait_nudges(1, t_s, 150)
            n2 = r.events("guard_nudge", t_s)
            r.pump(60, lambda: len(r.stops(t_s + 1)) >= 1); r.pump(4)
            check("LG-09b the relaunched session, idle with work left, is woken in place by its own waiter",
                  st.get("state") == "armed" and n2 and n2[0].get("detail") == "wake" and r.child() == pid1 and r.launches == 2,
                  f"guard before {st.get('state')} nudges {st.get('nudges')}; nudge {[(e['ts'], e.get('detail')) for e in n2[:1]]} {round(ts(n2[0]) - t_s) if n2 else '-'} s after the Stop; "
                  f"claude pid {pid1}->{r.child()}, launches {r.launches}; d3 {os.path.exists(f'{r.cwd}/d3.txt')}; d4 {os.path.exists(f'{r.cwd}/d4.txt')}")
    except (SystemExit, IndexError) as e:
        out(f"- ABORT R {e!r}"); results.append(False); r.diag()
    finally:
        r.finish()


def session_move(tag, now):
    """LG-09 with two accounts: start on the first, switch to the second (queued at turn end, or --now while idle)."""
    r = Run(tag, [PNAME, P2NAME], KNOBS)
    lab = f"LG-09{tag.lower()} ({'--now while idle' if now else 'queued at turn end'})"
    try:
        if not check(f"{tag} start", r.start()): raise SystemExit("did not start")
        pid0 = r.child()
        if [x.get("profile") for x in r.live()] != [PNAME]: raise SystemExit(f"not on {PNAME}: {r.live()}")
        t = time.time()
        if now:
            ok, t = r.turn(STEPS.format(p=tag.lower()))
            if not armed(r, lab): return
            t_sw = time.time(); msg = r.cli("switch", P2NAME, "--now", "--session", r.pool)
        else:
            r.send(STEPS.format(p=tag.lower())); r.pump(2)   # queued while the turn runs
            t_sw = time.time(); msg = r.cli("switch", P2NAME, "--session", r.pool)
        note(f"{lab} switch", msg[:200])
        if re.search(r"(?i)not logged in|login|limit", msg): raise SystemExit(f"{P2NAME}: {msg[:120]}")
        moved = r.pump(150, lambda: r.child() and r.child() != pid0 and r.hooks("SessionStart", t_sw))
        pid1 = r.child()
        t_ss = r.hooks("SessionStart", t_sw)[-1]["_t"] if moved else time.time()
        r.pump(10, lambda: r.hooks("UserPromptSubmit", t_ss))   # a continue prompt comes right after the start, if any
        if r.hooks("UserPromptSubmit", t_ss): r.pump(150, lambda: r.stops(t_ss)); r.pump(5)
        prof = [x.get("profile") for x in r.live()]
        sw = r.events("switch", t_sw)
        after = [h.get("prompt", "")[:70] for h in r.hooks("UserPromptSubmit", t_sw)]
        files0 = sorted(f for f in os.listdir(r.cwd) if f.endswith(".txt"))
        st = r.gs()
        check(f"{lab}: the session lands on {P2NAME}",
              moved and prof == [P2NAME] and pid1 != pid0 and sw and sw[-1].get("to") == P2NAME,
              f"switch events {[(e['ts'][11:19], e.get('from'), e.get('to'), e.get('trigger')) for e in sw]}; claude pid {pid0}->{pid1}, profile {prof}; "
              f"prompts since the switch {after}; step files {files0}; guard {st.get('state')} nudges {st.get('nudges')}")
        if st.get("state") != "armed":
            note(lab, f"guard {st.get('state')!r} after the move: no wake expected (INCONCLUSIVE for the wake part)"); results.append(False); return
        t_s = r.stops(t_ss)[-1]["_t"] if r.stops(t_ss) else t_ss
        r.wait_nudges(1, t_s, 150)
        n = r.events("guard_nudge", t_s)
        r.pump(90, lambda: n and len(r.stops(ts(n[0]))) >= 1); r.pump(5)
        files1 = sorted(f for f in os.listdir(r.cwd) if f.endswith(".txt"))
        check(f"{lab}: idle with work left on {P2NAME} -> woken in place there and continues",
              n and n[0].get("detail") == "wake" and n[0].get("from") == P2NAME and r.child() == pid1 and len(files1) > len(files0),
              f"nudge {[(e['ts'][11:19], e.get('detail'), e.get('from')) for e in n[:1]]} {round(ts(n[0]) - t_s) if n else '-'} s after the Stop; "
              f"claude pid {pid1}->{r.child()} (launches {r.launches}); step files {files0} -> {files1}")
    except (SystemExit, IndexError) as e:
        out(f"- ABORT {tag} {e!r}"); results.append(False); r.diag()
    finally:
        r.finish()


def session_peer():
    """Peer probe: a supervised receiver marked `guard done` gets a cross-session message from a second session."""
    rx = Run("P", [PNAME], KNOBS)
    tx = None
    try:
        if not check("P receiver start", rx.start(tools=("Bash", "ListAgents"))): raise SystemExit("receiver did not start")
        rx.turn("Use the ListAgents tool once. Then run `sessionhopper guard done \"ready\"`. Then reply with just: ready")
        # Its own peer name, from the tool result ("This session is <name> [<id>] — the name other sessions use ...").
        me = None
        for x in rx.transcript():
            for b in ((x.get("message") or {}).get("content") or []) if x.get("type") == "user" else []:
                c = b.get("content") if isinstance(b, dict) and b.get("type") == "tool_result" else None
                c = c if isinstance(c, str) else " ".join(i.get("text", "") for i in c or [] if isinstance(i, dict))
                m = re.search(r"This session is (.+?\[[0-9a-f]+\])", c or "")
                if m: me = m.group(1)
        note("PEER receiver name", me)
        if not me: raise SystemExit("receiver peer name not found")
        st0 = rx.gs()
        note("PEER receiver before", f"guard {st0.get('state')} ({st0.get('note')})")
        tx = Run("S", [P2NAME or PNAME], {"SESSIONHOPPER_GUARD_IDLE": "600"})   # cross-account: the profiles share ~/.claude/sessions
        if not check("P sender start", tx.start(tools=("SendMessage",))): raise SystemExit("sender did not start")
        t = time.time()
        # The peer list is the user's real one too: name the one target exactly, never anything else.
        tx.turn(f"Use the SendMessage tool once to send the Claude Code session named exactly `{me}` this message: reply with just PEERPING. "
                f"Never message any other session. Then reply with just: sent", 180)
        tx.cap("peer-sender")
        got = rx.pump(90, lambda: any("PEERPING" in (h.get("prompt") or "") for h in rx.hooks("UserPromptSubmit", t)))
        rx.pump(60, lambda: rx.stops(t)); rx.pump(6)
        rx.cap("peer-receiver")
        ups = [h for h in rx.hooks("UserPromptSubmit", t)]
        pid = ups[0].get("prompt_id") if ups else None
        rec = [x for x in rx.transcript() if x.get("type") == "user" and pid and x.get("promptId") == pid and (x.get("origin") or x.get("promptSource"))]
        st1 = rx.gs()
        tools = [(h.get("tool_name"), str(h.get("tool_input"))[:160]) for h in tx.hooks("PreToolUse", t)]
        note("PEER sender tools", tools)
        note("PEER receiver UPS", [(h.get("prompt") or "")[:160] for h in ups])
        note("PEER receiver record", [{k: x.get(k) for k in ("origin", "promptSource", "isMeta", "userType", "entrypoint")} for x in rec])
        check("PEER message delivered; guard re-armed by it (origin kind peer)",
              got and rec and (rec[0].get("origin") or {}).get("kind") == "peer" and st1.get("state") == "armed",
              f"delivered {got}; guard {st0.get('state')} -> {st1.get('state')}")
    except (SystemExit, IndexError) as e:
        out(f"- ABORT P {e!r}"); results.append(False)
    finally:
        rx.finish()
        if tx: tx.finish()


ver = subprocess.run([CLAUDE, "--version"], capture_output=True, text=True).stdout.strip()
out(f"\n### Guard run {time.strftime('%Y-%m-%d %H:%M:%S')} — claude {ver}, profile {PNAME} ({PDIR.replace(home, '~')}), sessions {only}, temp {ROOT}")
for k, fn in (("A", session_a), ("B", session_b), ("C", session_c), ("R", session_r), ("D", lambda: session_move("D", False)),
              ("E", lambda: session_move("E", True)), ("P", session_peer)):
    if k in only: fn()
out(f"- {sum(results)} passed, {len(results) - sum(results)} failed; model turns (UserPromptSubmit, incl. wakes): {turns} (temp {ROOT})")
sys.exit(0 if results and all(results) else 1)
