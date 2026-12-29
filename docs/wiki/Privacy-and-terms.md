# Privacy and terms

AgentsSessionHopper is an independent open-source tool. It is not made by, affiliated with, or endorsed by
Anthropic. Claude and Claude Code are trademarks of Anthropic, PBC.

## What it does

It starts the official, unmodified Claude Code (`claude`) with a separate configuration folder for each
of your own accounts, and, when you confirm, continues the same conversation under another of your
accounts. The VS Code side panel is the exception: at a limit it moves by itself.

## What it never does

- It never reads, copies or sends your Claude login, `.credentials.json` or Claude Code's Keychain
  items. The only secrets it handles are ones you give it with `sessionhopper profiles key`: an
  API key (OpenRouter, Anthropic or a gateway), or on a server a `claude setup-token` for a profile. Each is kept in its own
  Keychain item (macOS) or a private file (Linux), and handed only to the `claude` it launches for that
  profile (and, with API-key spend turned on, an OpenRouter key also to OpenRouter's own key-usage endpoint).
  The optional Anthropic Admin key for spend is the one other secret.
- The one exception is opt-in [shared MCP logins](Shared-MCP-logins): there it reads and rewrites the
  shared store (on macOS a Claude Code Keychain item), removes an account login that landed in it, and
  copies the MCP logins to a local backup (a private file on Linux, a Keychain item of up to about 4 KB on macOS); nothing is
  sent anywhere. `login --token` takes the token you paste and sends one tiny request per Claude profile
  to check it.
- [Alerts](Alerts) you send to ntfy go only to the server and topic you set (and the fallback topic, if
  you set one). A push holds the alert text (profile names, usage percent), this machine's short host name
  and the path of its send log.
- To show which account a profile is, it reads the login email Claude Code keeps in the profile's
  `.claude.json` (`~/.claude.json` for the default profile, `oauthAccount.emailAddress`). That is not a
  credential. It only displays it (menu-bar panel, Settings, `sessionhopper status` and `profiles list`)
  and never sends it anywhere itself; remove it before you paste command output publicly.
- It makes no network requests of its own to Anthropic or anyone else besides the ones below. The update check is opt-in: the app asks once whether to check automatically; with your yes it downloads the release feed from GitHub once a day, sending nothing about you. The optional skill
  install runs Claude Code's own `claude plugin install`, which downloads the plugin from GitHub. To refresh usage it runs `claude`: one tiny `claude -p` on Haiku per profile, a request to Anthropic on that account that uses a little of its usage and can start an idle account's 5-hour window. It runs by itself for a profile not seen for 6 hours, or when you click Refresh / run `sessionhopper refresh`. Warm-up (opt-in, off by default) runs `claude` too: one tiny `claude -p` per due send, the same probe, on that account. `warmup cloud create|list|off` (only when you run it or click it) runs one `claude -p` on Sonnet on that account that calls Claude Code's own `RemoteTrigger` tool (and its `schedule` skill, which may create a cloud environment on an account that has none) to make, list or disable a claude.ai scheduled job; Claude Code adds the login, ASH never sees it.
- Usage data (Mac app release builds only, on by default): once a day one anonymous report goes through a small relay I run on Cloudflare, which stores it and forwards it to TelemetryDeck (EU-hosted). It holds a random ID made on your Mac, the app and macOS major version, Apple Silicon or Intel, your language, how long ago you installed, how the app was installed (Homebrew, downloaded into Applications, or elsewhere), its update settings, which features are on (booleans, choices and count ranges) and counts such as moves and pop-ups shown, launches, launches after a run that did not quit normally, and how often you open Settings, the Guide and What's New. Never profile names, folders, keys, prompts, commands, ntfy topics or anything that identifies you; neither the relay nor TelemetryDeck stores your IP. Turn it off in Settings → General → Usage Data or with `defaults write com.padina.agents-session-hopper usageDataEnabled -bool false`. The full list of fields is in the README.
- Bug reports and feature requests you send from the app (Report a Bug…, Request a Feature…) go through the same relay and become public GitHub issues. They hold what you type and, if you leave the box ticked, the app and Mac details shown there. The CLI and the Linux build send nothing.
- API-key spend is opt-in (Settings → General → API-Key Spend). Turned on, every 15 minutes the app asks OpenRouter for each OpenRouter profile's spend with that profile's own key, and asks api.anthropic.com for the last 30 days per key with an Anthropic Admin key you give it (kept in its own Keychain item, sent only there). Off, it makes none of these requests.
- It edits your shell's startup file only when you click **Add the line** (or run `sessionhopper shell
  install`): one marked line, after a backup, removable the same way.
- It never modifies, patches or wraps the `claude` binary's traffic, and never logs in for you. Login
  happens only through Claude Code's own `claude auth login` or `/login`.
- It does not raise any account's limits. With warm-up on (opt-in) it sends one small message so an account's
  5-hour window starts before you do; each window keeps the same allowance. Usage numbers come only from the
  data Claude Code gives its own status line.
- Nothing is shared across machines or people.

## Warm-up and the terms

[Warm-up](Warm-up) is opt-in and experimental. Anthropic's Consumer Terms forbid automated access except with an
API key or where Anthropic explicitly permits it. Claude Code's headless mode is Anthropic's own automation
path, and signed in with a plan `claude -p` still draws from subscription limits (a planned split is paused, not
cancelled; if it resumes, the mechanism ends). Plan limits assume ordinary individual use, nothing from
Anthropic speaks to warm-up pings, and timing the window is not a purpose they endorse. The chance of action is
low and the cost would be high. Leave it off if that is not a risk you accept.

Cloud jobs (`warmup cloud create`) add one more point: the `RemoteTrigger` tool they go through is part of Claude
Code but not in Anthropic's public docs, so it may change or stop working at any time. The run skips Claude Code's permission prompt (`--permission-mode bypassPermissions`, for create and off) because `-p` cannot answer one; only those tools exist in that child.

## Your part

Use it only with accounts that are yours, never shared with anyone. Each account is subject to
Anthropic's [Consumer Terms](https://www.anthropic.com/legal/consumer-terms),
[Usage Policy](https://www.anthropic.com/legal/aup) and
[Claude Code usage rules](https://code.claude.com/docs/en/legal-and-compliance), which Anthropic may
change at any time.

## What it stores

Only in `~/Library/Application Support/AgentsSessionHopper/`: your profile list and settings, the last
usage percentages per profile, live session state, and the switch log (90 days). With warm-up on: its sends and
back-offs (`warmup.json`), the time of each day's first prompt after a 3-hour gap (`warmup-starts.jsonl`, 90
days; no prompt text, folder or session id) and the last-prompt time (`activity`). `sessionhopper warmup forget`
deletes the learned starts. Preferences are in the
defaults domain `com.padina.agents-session-hopper`.
