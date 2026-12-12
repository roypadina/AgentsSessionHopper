#!/usr/bin/env python3
"""Live check: a card comes and goes, the menu-bar window still hangs from the status item.

Needs a DEBUG build running from /Applications (DebugHook.swift; a release build ignores the hook and this check
fails with "no frames"). Drives the real MenuBarExtra window: no clicks, no keys, the window opens through the
hotkey's path. Shows and closes a sample card three ways, then reads the frames the app logs:
  open     card leaves while the window is open
  closed   card leaves while the window is closed, window opens again
  pop-up   card answered on the floating pop-up, window opens again
Pass: window top 2 pt under the status item, content at the window's top, window as tall as the content.
Fail-without-fix run: `defaults write com.padina.agents-session-hopper debugNoFit -bool YES` (delete it after).
Usage: python3 Scripts/live/popover-card.py
"""
import os, re, subprocess, sys, tempfile, time

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
hook = os.path.join(tempfile.mkdtemp(), "hook")
subprocess.run(["swiftc", "-O", "-o", hook, os.path.join(ROOT, "Scripts/debug-hook.swift")], check=True)
start = time.strftime("%Y-%m-%d %H:%M:%S")
RECT = r"\{\{(-?[\d.]+), (-?[\d.]+)\}, \{([\d.]+), ([\d.]+)\}\}"
LINE = re.compile(r"debug frames: win " + RECT + r" visible (\w+) content " + RECT + r" .*? bar " + RECT)


def send(verb, wait=1.2):
    subprocess.run([hook, verb], check=True)
    time.sleep(wait)


def frames():
    send("frames", 0.8)
    out = subprocess.run(["/usr/bin/log", "show", "--style", "compact", "--start", start, "--predicate",
                          'subsystem == "com.padina.agents-session-hopper" AND category == "popover"'],
                         capture_output=True, text=True).stdout
    if out.rfind("debug frames: no window") > out.rfind("debug frames: win"):
        return dict(visible=False)  # never opened since launch
    hits = LINE.findall(out)
    if not hits:
        sys.exit("no frames logged: is a DEBUG build running from /Applications?")
    h = [float(x) if x not in ("true", "false") else x == "true" for x in hits[-1]]
    return dict(win=h[0:4], visible=h[4], content=h[5:9], bar=h[9:13])


def set_open(want):
    for _ in range(3):  # a toggle right after the window closed can be dropped: try again
        if frames()["visible"] == want:
            return
        send("toggle", 1.5)


def check(name):
    f = frames()
    if not f["visible"]:  # closed by focus moving elsewhere (the user, another app): open it again and look
        set_open(True)
        f = frames()
    (wx, wy, ww, wh), (cx, cy, cw, ch), (bx, by, bw, bh) = f["win"], f["content"], f["bar"]
    problems = []
    if not f["visible"]: problems.append("window not open")
    if abs((wy + wh) - (by - 2)) > 3: problems.append(f"top {wy + wh} not under the status item ({by})")
    if abs((cy + ch) - wh) > 1: problems.append(f"gap of {wh - (cy + ch):.0f} pt above the content")
    if abs(wh - ch) > 1: problems.append(f"window {wh:.0f} tall for content {ch:.0f}")
    print(("PASS " if not problems else "FAIL ") + name + ("" if not problems else ": " + "; ".join(problems)))
    return not problems


ok = True
set_open(True); send("card-on"); send("card-off", 2); ok &= check("open")
set_open(False); set_open(True); send("card-on"); set_open(False); send("card-off", 2); set_open(True); ok &= check("closed")
set_open(False); send("alert", 2); send("alert-off", 2); set_open(True); ok &= check("pop-up")
set_open(False)
sys.exit(0 if ok else 1)
