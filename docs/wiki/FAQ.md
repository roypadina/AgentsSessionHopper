# FAQ

**Does it work without the app?** Yes. The CLI does everything; the app adds the menu bar,
pop-up alerts and settings.

**Does it read my usage from Anthropic's servers?** Not by itself: it makes no network requests of its own (its network use is the update check against GitHub, only if you allow it, API-key spend if you turn it on, and the bug reports you send and one anonymous usage report a day, see [Privacy and terms](Privacy-and-terms)). It uses the numbers Claude Code gives its own status line. To refresh usage it runs `claude`: one tiny `claude -p` on Haiku per profile, a request to Anthropic on that account that uses a little of its usage and can start an idle account's 5-hour window. It runs by itself for a profile not seen for 6 hours, or when you click Refresh / run `sessionhopper refresh`.

**Why did my 5-hour window start before I did?** Probably [warm-up](Warm-up), if you turned it on: it sends one
tiny message after a window ends so the next one starts earlier. The log shows it (`sessionhopper log`, type
`warmup`). The other cause is the usage refresh, which can also start an idle account's window. Turn warm-up off
with `sessionhopper warmup off`.

**Does it move sessions on its own?** Only if you turn on **Move without asking** (off by default).
Otherwise every move is your click or command. Parking past the plan limit only ever ends a session (and
then waits for its own profile's usage window to reset); it never moves one.

**How do I use extra usage, but only after my plans?** Settings → Extra Usage: set the accounts whose extra
usage may be used to *Allowed* and give each a priority (lower first). The Order of Use list shows the result, for
example plan A → plan B → plan C → extra usage of A → extra usage of B. From the terminal:
`sessionhopper profiles extra A on --priority 5`, `sessionhopper profiles extra B on --priority 6`.

**It moved my session but the agent didn't continue.** The session was idle when it moved: the turn
was over, so there was nothing to continue and it waits for your next message (see
[What a move looks like](How-it-works#what-a-move-looks-like)). `sessionhopper log` shows the move. If
a session was cut off mid-work and got no `[sessionhopper]` message, please report it as a bug.

**My session didn't move at all.** Only sessions started through `sessionhopper` (or the alias / shim)
can move. `sessionhopper doctor` lists `claude` sessions running without it. Terminals that restore
panes (cmux, tmux-resurrect, iTerm) re-run each pane's original command: restart those panes once.

**Do I need cmux, or a particular shell?** No. Any terminal and any shell work; cmux and IDEs are
optional and use the same shim.

**Can I use it with someone else's account?** No. Use it only with accounts that are yours, never
shared. See [Privacy and terms](Privacy-and-terms).

**Codex?** Not yet. Claude Code only.

**What about Team or Enterprise seats?** They can be profiles, but Claude Code reports no usage windows
for them, so no suggestions appear; manual `switch` still works.

**How is it related to Agents Monitor?** [Agents Monitor](https://github.com/roypadina/AgentsMonitor)
is a separate usage monitor for Claude Code and Codex. The two apps are independent.
