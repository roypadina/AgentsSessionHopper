# Shared MCP logins (opt-in)

Each profile normally keeps its own MCP logins (Atlassian, Slack, Notion, Figma, …), so every MCP server
has to be logged in once per profile. Profiles that run on a `claude setup-token` can share one store instead:

```bash
sessionhopper login work --token          # makes a setup-token in a throwaway folder; paste it (several lines are fine)
sessionhopper login work2 --token
sessionhopper mcp share on work work2     # log in to each MCP server once (/mcp), it works on both
sessionhopper mcp status                  # which profiles share, which MCP servers the store holds (names only)
```

- Each profile stays on its own Claude account: the account comes only from its token. Claude Code keeps
  account and MCP logins in one secure-storage object; the shared profiles point it at one folder
  (`~/.claude-mcp-store`, change with `mcp store <dir>`) through `CLAUDE_SECURESTORAGE_CONFIG_DIR`. That variable
  is undocumented, so `doctor` checks your `claude` still knows it.
- `/login` and `/logout` are turned off in those sessions (`/logout` would delete everyone's MCP logins), and
  `claude auth login|logout` / `setup-token` are refused there. A guard runs before each launch and at session
  start and end. It removes any account login it can and saves the MCP logins in a private file on Linux
  or in the Keychain on macOS.
- A deleted store stays deleted until you run `sessionhopper mcp restore` or sign in again. The next sign-in
  replaces the backup. A new store folder starts empty. Use `sessionhopper mcp clear` to delete both the
  store and its backup. Restart open sessions to drop any logins
  they still hold, also the ones that were open while you updated from 1.34.0 or older.
- On a Mac, the backup holds up to about 4 KB of sign-ins (often 2 to 4 servers). With more sign-ins
  there is no backup. If the store is deleted in that case, sign in again.
- A profile without a token keeps its own MCP logins, even with sharing on. A token profile loses claude.ai
  connectors and Remote Control, so keep a profile that needs those on its normal login and out of sharing.
- Sessions with a non-empty `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, or `ANTHROPIC_BASE_URL` keep their own MCP logins.
- `login --token` asks you to sign in in a **private browser window**: a window already signed in to another
  account makes a token that works but bills that account. It then compares usage and reset times with your
  other profiles and warns if two look like the same account (Claude Code shows no email for a token login).
