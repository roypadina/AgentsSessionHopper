# Servers, bots and OpenRouter

## OpenRouter as a last fallback

An OpenRouter profile runs the same unmodified `claude` against [OpenRouter](https://openrouter.ai)
with your own OpenRouter API key, through Claude Code's documented
[gateway settings](https://code.claude.com/docs/en/llm-gateway). It is pay per use, so it is used only
when no Claude profile has room, and a session on it is offered the way back as soon as one has.

```bash
sessionhopper profiles add openrouter --openrouter \
  --model opus=anthropic/claude-opus-5 --model sonnet=anthropic/claude-sonnet-5
sessionhopper profiles key openrouter < ~/Downloads/openrouter-key.txt
sessionhopper doctor
```

- **The key** never goes on a command line or into `config.json`. On macOS it is a Keychain item
  (service `agents-session-hopper`, account = the profile name). On Linux it is the systemd credential
  `$CREDENTIALS_DIRECTORY/<profile>` when the service has one (`LoadCredential=`), else
  `~/.config/agents-session-hopper/<profile>.key`, which must be private (mode 600).
  `--key-file <path>` sets your own file instead. The key is handed only to the `claude` it launches
  (and, with API-key spend on, an OpenRouter key also to OpenRouter's key-usage endpoint).
- **`--model alias=name`** maps Claude Code's aliases to OpenRouter model names (sets
  `ANTHROPIC_DEFAULT_<ALIAS>_MODEL`, and `--model opus` becomes the mapped name).
- **When the key runs out of credit** (HTTP 402), the profile counts as full until the next daily reset
  (00:00 UTC). `--resets weekly|monthly` if your key's limit resets less often.
- **Priorities.** Each profile has a priority, lower = preferred (Claude 1, OpenRouter 10 by default):
  `sessionhopper profiles priority <name> <n>`. A better priority with room always wins, and a session on a
  worse one moves back up as soon as a better one is free (with "move without asking" on; else you are
  asked). Profiles of equal priority never trade places before the current one reaches its limit. Example:
  `claude1` and `claude2` at 1, `claude3` at 2, OpenRouter at 10.
- **When OpenRouter is used** is a setting: `sessionhopper config gateway last` (default: only after every
  Claude subscription is full or on weekly hold), `order` (by its place in the profile list) or `manual` (only when you ask
  for it: `-P openrouter --only`, `switch openrouter`). Under `last` and `manual`, `-P openrouter`
  without `--only` still starts on a Claude profile with room.
- A revoked or wrong key makes `claude` retry for minutes before it fails. `CLAUDE_CODE_MAX_RETRIES=2` in
  the caller's environment shortens that.

## An Anthropic API key, or any other gateway

The same pay-per-use rules (priority 10, `config gateway`, out-of-credit = full until `--resets`) apply to
two more kinds of key profile:

```sh
# A Claude Console API key, straight to the Anthropic API (sent as ANTHROPIC_API_KEY)
sessionhopper profiles add api --anthropic
sessionhopper profiles key api < ~/Downloads/anthropic-key.txt

# Any Anthropic-compatible gateway: LiteLLM, a company proxy, a provider's Anthropic endpoint
sessionhopper profiles add llm --gateway http://localhost:4000 --model opus=gpt-5 --model sonnet=gpt-5-mini
sessionhopper profiles key llm < ~/Downloads/gateway-key.txt
```

In the app: **Settings → Profiles → + → Anthropic API key** or **Other gateway**.

- **Anthropic API key:** in an interactive session Claude Code asks once whether to use the key; answer
  **Yes**. Declining makes that profile fall back to the folder's Claude login (change it later in
  `/config` → "Use custom API key"). `claude -p` and `sessionhopper run` always use the key.
- **Other gateway:** its key must be letters, digits, `-`, `_` and `.` only (API keys always are); a
  self-chosen gateway key with other characters is refused.
- **OpenAI (or another non-Anthropic) key:** Claude Code speaks only the Anthropic Messages API, so an
  OpenAI key needs something in between. Either add an OpenRouter profile and map the aliases to OpenAI
  models (`--model opus=openai/gpt-5`), or run a translating gateway such as
  [LiteLLM](https://docs.litellm.ai) with your OpenAI key and add it with `--gateway <its URL>`.

### What an API-key profile spent

Turn on **Settings → General → API-Key Spend** to see the spend on the profile's row in the menu-bar
window, checked every 15 minutes and on Refresh. It is off by default: turned on, the app makes these
requests itself.

- **OpenRouter:** today and this month (UTC), read with the profile's own key from OpenRouter's
  key-usage endpoint.
- **Anthropic API:** the last 30 days for that key: actual cost up to yesterday 00:00 UTC, plus an estimate for yesterday and today from
  token counts at list price after it (the cost report fills recent hours late). This needs an Admin key
  (`sk-ant-admin…`, Claude Console → Settings → Admin keys) of the organization the key belongs to. Paste
  it in the same section; it is kept in its own Keychain item and sent only to api.anthropic.com. A key
  that is not in that organization shows no amount.
- **Other gateways:** no amount.

## Servers, bots and Linux

`sessionhopper run` is for callers that run one non-interactive turn at a time (`claude -p`), such as a
chat bot under systemd. It picks the profile, runs the turn, and when the turn fails on a usage limit it
runs the same turn again on the next profile: Claude profiles in order, OpenRouter last.

```bash
# instead of: claude -p --session-id <uuid> --model opus < prompt.txt
sessionhopper run -- -p --session-id <uuid> --model opus --permission-mode bypassPermissions < prompt.txt
sessionhopper run -- -p --resume <uuid> --model opus --permission-mode bypassPermissions < prompt.txt
```

- Everything after `--` goes to `claude` unchanged. Output is what `claude` would print for your
  `--output-format` (text, json or stream-json); the exit code is `claude`'s.
- stdin goes to `claude` as it arrives, so a `--input-format stream-json` caller may keep the pipe open.
  One turn per call: a retry sends everything written to stdin since the start, so send one user message
  per `run`.
- Usage comes from `claude`'s own `rate_limit_event` output (it runs with `--output-format
  stream-json` and translates back), so `status` shows real numbers without a status line.
- A retry of a `--session-id` turn continues the same conversation with `--resume`. Every profile must
  share one `projects/` folder (`profiles add` does this; `doctor` checks).
- **Exit 75** means no profile can take the turn right now; stderr names the first reset.
- **Several Claude accounts on a server.** Claude Code ranks `CLAUDE_CODE_OAUTH_TOKEN` above the login in
  a profile's folder, so a token in the service's environment would run every profile on one account.
  `sessionhopper` keeps that token for the first Claude profile only and never gives it to OpenRouter.
  Give each other profile its own `claude setup-token` with `sessionhopper login <name> --token`
  (or `sessionhopper profiles key <name> < file`, or log it in inside its folder); `doctor` shows which one each profile uses.
- **Notify on a switch:** `sessionhopper config on-switch "<command>"` runs the command, not waited for,
  on every move, limit stop and park, with `SESSIONHOPPER_EVENT`, `SESSIONHOPPER_FROM`, `SESSIONHOPPER_TO`,
  `SESSIONHOPPER_REASON`, `SESSIONHOPPER_DETAIL` and `SESSIONHOPPER_SESSION` set. `_FROM`/`_TO` are profile
  names; `SESSIONHOPPER_FROM_LABEL`/`SESSIONHOPPER_TO_LABEL` carry the label you gave it. `off` removes it.
- **Run a command on wake (Mac):** `sessionhopper config on-wake "<command>"` makes the menu-bar app run
  the command, not waited for, 10 seconds after the Mac wakes from sleep, with `SESSIONHOPPER_EVENT=wake`.
  For example, tell your agents to resume their work. It runs with a minimal login environment (`HOME`,
  `USER`, `LOGNAME`, `SHELL`, `TMPDIR`, `PATH`, `LANG`, `SSH_AUTH_SOCK`), not your shell's and not the one
  the app was opened from: use full paths (`/opt/homebrew/bin/…`) or set `PATH` in the command. `off` removes it.
- On Linux a killed `sessionhopper` (a caller's timeout) takes the running `claude` with it.

**Linux install** (x86_64, glibc 2.35 or newer, e.g. Ubuntu 22.04+ or Debian 12+; the Swift runtime is built in):

```bash
curl -LO https://github.com/roypadina/AgentsSessionHopper/releases/latest/download/sessionhopper-linux-x86_64.tar.gz
tar -xzf sessionhopper-linux-x86_64.tar.gz
install -m 755 sessionhopper-linux-x86_64/sessionhopper ~/.local/bin/
sessionhopper profiles import && sessionhopper doctor
```

State lives in `${XDG_STATE_HOME:-~/.local/state}/agents-session-hopper/`. A systemd service needs no
change other than calling `sessionhopper run --` where it called `claude`; give it the OpenRouter key
with `LoadCredential=openrouter:/path/to/key` (the credential name is the profile name).

## Notes

- `run` adds no hooks and no status line: a one-shot turn has nothing to supervise between turns.
- On a retry, the failed attempt's prompt may already be in the conversation, so the resumed turn can
  show the prompt twice. Claude Code handles that like any repeated message.
- With `--output-format stream-json`, lines from a failed attempt are streamed too, before the retry's.
- Interactive sessions can use an OpenRouter profile as well: it is never picked while a Claude profile
  has room, and `switch openrouter` moves there on request.
- If you run it for a bot or service, check Anthropic's terms for your use case.
