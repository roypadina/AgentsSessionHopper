# Getting started

The quickest way: open the app. On first launch a **Welcome** window explains it (Settings → About →
**Welcome Guide…** shows it again); its **Set Up Profiles…** button opens the **setup window**. The
panel offers the same button while there are no profiles, and Settings → General → **Run Setup Again…**
brings the window back. It covers everything on this page plus three extras, each shown before it
changes anything:

- **Share history** for profiles you already had: `sessionhopper profiles share <name>`. Links
  `projects/`, `tasks/` (task lists; `todos/` on older Claude Code), `file-history/` (/rewind), `sessions/` (so sessions on every account can message each
  other; backed up, not merged), CLAUDE.md, agents, commands and skills to your first profile. A folder with content is moved to `<name>.ash-backup-<time>` and its files merged in (the newer
  copy wins; the other is kept in the backup). Quit sessions on that profile first.
- **Make `claude` use it**: `sessionhopper shell install` adds one marked alias line to the startup file of
  your shell (zsh, bash, fish or tcsh), after a backup; `sessionhopper shell remove` takes it out.
  An existing `claude` alias or function of yours is never overridden.
- **Teach Claude about it**: `sessionhopper plugin install` puts the `agents-session-hopper` skill in
  every profile, with Claude Code's own `claude plugin install`.

**AgentsSessionHopper Guide**, a short paged tour of the menu-bar window, profiles, moves and full plans, opens once
after the Welcome window; open it again from the icon's right-click menu, the ⋯ menu, About or Settings → General.
After an update with new features, **What's New** opens once (a launch at login opens nothing; the right-click menu
marks the item New instead).

## 1. Profiles

A profile is a Claude Code configuration folder with its own login. Claude Code documents this as the
way to use several accounts: one `CLAUDE_CONFIG_DIR` per account.

- **Already have them?** `sessionhopper profiles import` (or **Use these** in the setup window)
  picks up `~/.claude`, `~/.claude-*` and `~/.claudeN`. Nothing inside them is changed.
- **New one:** `sessionhopper profiles add work` (or Settings → Profiles → **+**). It creates
  `~/.claude-work`, links `projects/` (conversation history) to your first profile, optionally shares
  CLAUDE.md, agents, commands and skills, copies settings.json, then runs Claude Code's own
  `claude auth login` for it.

The order in the list is the fallback order: new sessions start on the first profile with room (Settings → Profiles: drag a row, or right-click → Move Up / Move Down). Double-click a profile (or right-click → **Rename…**) to give it a display name; its name, used by aliases and `-P`, stays the same. Each profile also has a priority (Settings → Profiles, or `sessionhopper profiles priority <name> <n>`): lower is preferred, so a fallback account at 2 or an OpenRouter key (10 by default) is used only when every better one is full.

Check everything with:

```bash
sessionhopper doctor
```

It must say that all profiles share one `projects/` folder, or sessions cannot move between them.

### Moving your profiles to another computer

On the first computer, choose **Settings → Profiles → Export…**, check what goes in the file, and save it. On the other one, choose **Import from File…** and read the preview before you click **Import**.

```bash
sessionhopper profiles export profiles.json             # on the first computer
sessionhopper profiles import profiles.json --dry-run   # on the other one: preview only
sessionhopper profiles import profiles.json             # add them, after a prompt
sessionhopper profiles import --undo                    # review and undo the latest import
```

- The file holds your Claude profile settings. Profile names are written as shown. It leaves out sign-ins, API keys and API-key profiles, ntfy settings, commands and history.
- New profiles go to the end of the list. Sign in from the result for any account that needs it.
- **Take over the settings too** (`--settings`) applies the file's settings to matching profiles and to the app.
- Paid extra usage stays off unless you choose **Allow paid extra usage as in the file** (`--allow-paid`). That applies only to new profiles.
- **Undo Import** restores the previous settings if the config still matches the import and no session is running on a profile it added. The folders and sign-ins stay on disk.

## 2. Start sessions through sessionhopper

```bash
sessionhopper                          # like `claude`, on the first profile with room
sessionhopper -P work "fix the tests"  # start on work
sessionhopper -c                       # continue the newest session in this folder
sessionhopper --resume <id>            # adopt an existing session (bare --resume: numbered picker)
```

Any other argument goes to `claude` unchanged. To make this the default, see
[Using with cmux and IDEs](Using-with-cmux-and-IDEs).

## 3. When a profile runs low

At 85% of its 5-hour or weekly window, if another profile has room, you are asked — in a pop-up,
in the menu bar, and once inside Claude Code. Choose **Move at turn end**, **Not now** or **Hold**.

From the terminal, inside the session: `! sessionhopper switch` (or name a profile:
`sessionhopper switch personal`). You can also ask the agent to run it.

The session moves when the current turn and its background jobs finish, and the conversation
continues on the other account.

## 4. Settings

- **Suggest a move at** — 85% by default.
- **Move without asking** — off by default. When on, sessions move at turn end without a prompt.
- **Weekly Hold** (Settings → Hand-off) — off by default. Turn it on to hold an account once its weekly usage is at
  or above the percent: nothing picks it until its weekly window resets, and its row shows "Held: weekly 92% ≥ 90% ·
  resets Tue 01:06". Each account can use the same percent, its own, or never hold. While every Claude account is
  held, sessions go to an API-key profile if the gateway setting allows it (`last`, the default, or `order`; never
  `manual`). One exception to the hold: the VS Code panel cannot wait, so when every Claude account is held and no
  API-key profile takes over, a new panel conversation still starts on the first account.
- **Plan counts as full at** — 97% by default. Past it a session you did not move ends at its next turn
  end instead of running into paid extra usage, unless that account allows extra usage.
- **Extra Usage** page — per account: *Not allowed* (park, the default) or *Allowed, priority N*. Allowed extra
  usage joins the **Order of Use** shown below it: lower numbers first; plans are 1 and API keys 10 by default,
  extra usage 5. Turn extra usage on in that account's Claude settings too. Claude Code reports no extra-usage
  spend, so a usage-limit stop marks it used up until the plan resets.
- **Limit resets** — a Claude profile's row shows its claude.ai limit resets (how many are left, first use-by date)
  when Agents Monitor's usage check is available. While one can be used the row says "Run /limit-reset in Claude Code
  on this profile"; the app never uses one itself.
- **Hold** a session (or all) to keep it where it is: no park, no automatic move. **Release Hold** in the
  session's submenu (the profile row's **sessions** menu) undoes it; it is disabled while **Hold every session** (Settings → Hand-off) is on.
