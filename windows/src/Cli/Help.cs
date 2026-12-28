using SessionHopper.Platform;

namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private static int HelpCommand()
    {
        Out($$"""
        sessionhopper: profiles for Claude Code. Run your own accounts side by side and, when one runs low,
        continue the same conversation on another (you confirm each move).

          sessionhopper [claude args...]            start a session on the first profile with room
          sessionhopper -P work [claude args...]    start on "work" (others stay fallbacks); --only work = strict
          sessionhopper --hold work [--resume <id>] start on "work" even when full or paused, and hold it there
                                                  (no park, no automatic move: may bill extra usage)
          sessionhopper --resume <id|name> | -c     adopt an existing session (bare --resume: numbered picker;
                                                  a unique start of an id works too, 4+ characters)
          sessionhopper run [-P a,b] [--only] -- <claude -p args>  one non-interactive run (bots, services): the
                                                  prompt on stdin; a limit failure retries the turn on the next profile
          sessionhopper sessions [n|all] [--all-dirs]  resumable sessions here (or everywhere), with names
          sessionhopper switch [profile] [--now]    move this session at turn end (--session <id> from outside)
          sessionhopper switch --cancel             drop this session's pending move (--session <id> from outside)
          sessionhopper switch <profile> --all [--now]  move every live session there (at turn end unless --now)
          sessionhopper hold on|off [--all]         never park or auto-move this session (or every session)
          sessionhopper guard done|wait "<note>"    the idle guard stops checking: work finished / waiting for the user
          sessionhopper guard on|off|status [--json]  switch this session's idle guard, or show its state (--session <id> from outside)
                                                  (`config guard-idle <min>`: the first check comes after that plus up to a quarter of it, max 2 min)
          sessionhopper status [--json]             profiles, last-known usage, live sessions
          sessionhopper refresh [profile...] [--stale]  fresh usage now: one tiny haiku `claude -p` per profile
                                                  (--stale: only profiles with no sample in 6 h; the app does this by itself)
          sessionhopper profiles [list|import|add <name> [--dir D] [--no-share] [--no-login]
                                  |remove <name>|order a,b,c|export-config-dir <name> on|off]
          sessionhopper profiles label <name> <text>|--clear  display name shown in the app and lists; the name itself never changes
          sessionhopper profiles share <name> [--dry-run]  link history, task lists, /rewind and setup to the first profile
                                                  and the live-session list (messaging across accounts)
          sessionhopper profiles thresholds <name> <suggest %> <park %> | default  this profile's own move / park
                                                  thresholds instead of the global ones (config suggest / park-at)
          sessionhopper profiles weekly-block <name> <percent>|off|default  hold this profile once its weekly usage reaches the
                                                  percent: never picked until the window resets (config weekly-block; off = 100)
          sessionhopper profiles share-plugins <name...>|--all | unshare-plugins …  use the first profile's plugins folder
                                                  (one plugin set, no drift); their on/off list follows it at each launch:
                                                  turn plugins on/off on that profile or with `sessionhopper plugins enable|disable`
          sessionhopper plugins status | sync | <claude plugin args…>   e.g. `plugins update --all`, `plugins install x@m`:
                                                  run once on the first profile, under a lock, then synced
                                                  (Claude Code plugins; `sessionhopper plugin` installs sessionhopper's own skill)
          sessionhopper profiles pause <name> <30m|2h|1d|forever|5h-reset|weekly-reset> | profiles unpause <name>
                                                  a paused profile counts as full: nothing starts or moves there, its sessions
                                                  move off at turn end
          sessionhopper profiles priority <name> <n>|default  lower is preferred (Claude 1, API keys 10): equal priorities
                                                  don't trade places before a limit; a freed-up better one is moved back to
          sessionhopper profiles extra <name> on|off|default [--priority <n>|default]
                                                  past the park threshold, keep going on the account's paid extra usage
                                                  (on) or park (off); its own priority (default 5: after every plan,
                                                  before API keys). default = follow "park before paid usage"
          sessionhopper profiles add <name> --openrouter [--model opus=anthropic/claude-opus-5 ...] [--key-file F] [--resets daily|weekly|monthly]
                                                  pay-per-use fallback: the same claude, billed to your OpenRouter key
          sessionhopper profiles add <name> --anthropic [--key-file F] [--resets ...]   billed to a Claude Console API key
          sessionhopper profiles add <name> --gateway <url> [--model opus=<name> ...] [--key-file F] [--resets ...]
                                                  any Anthropic-compatible gateway (e.g. LiteLLM in front of an OpenAI key)
          sessionhopper profiles key <name> < file    store that profile's secret: its API key, or for a Claude
                                                  profile on a server a `claude setup-token` ({{CliWords.SecretStore}})
          sessionhopper login <profile>             run `claude auth login` for that profile
          sessionhopper login <profile> --token     make a `claude setup-token` for it in a throwaway folder, paste it
                                                  (several lines are fine), check it works and is not another profile's account
          sessionhopper mcp                        {{CliWords.McpUnavailable}}
          sessionhopper alerts [status]               which alerts go where: {{CliWords.PopupHelp}} and/or ntfy, per profile
          sessionhopper alerts set <profile|all> <switch|no-room|usage-warning|usage-critical|paid|warmup|guard|memory|all> [mac on|off]
                                  [ntfy on|off] [active-only on|off]  (active-only: usage alerts only while a session
                                  here runs on that profile). Many sessions moving at once give one alert.
          sessionhopper alerts ntfy <server url> [<topic>] | ntfy off | ntfy token < file   where ntfy alerts go (topic on
                                                  stdin keeps a public one out of shell history; off also forgets token + fallback)
          sessionhopper alerts ntfy fallback < file   a second topic URL, used only when the first post fails
          sessionhopper alerts test | alerts log [-n 20]
        {{CliWords.ShellHelp}}
        {{CliWords.ShimHelp}}
          sessionhopper plugin [install|status] [--profile X]  the Claude skill in every profile
          sessionhopper config [suggest N|park-at N|weekly-block N|off|park on|off|auto-move on|off|move-now on|off|wait on|off
                                |gateway last|order|manual|on-switch "<command>"|off|on-wake "<command>"|off]  (gateway: when API-key profiles are
                                used, default last; on-switch: runs on every move/limit/park with SESSIONHOPPER_EVENT, _FROM, _TO, _REASON, _FROM_LABEL, _TO_LABEL;
                                on-wake: run by the {{Words.MenuBarApp}} 10 s after {{Words.TheComputer}} wakes, SESSIONHOPPER_EVENT=wake)
          sessionhopper config prompt [--file F | --reset]  the prompt a cut-off session resumes with
          sessionhopper config rules [--file F | --reset]   your own instructions, given to every session at its start
          sessionhopper delegate [--model M] [-P a,b] [--here] "<task>" [-- <claude args>]  one self-contained `claude -p`
                                                  turn on another profile with room (skips profiles where that model is spent);
                                                  prints the answer. For a session whose own account ran out of a model
          sessionhopper warmup [status] [--json]    warm-up (opt-in): what it will send and why, per profile
          sessionhopper warmup on|off|default [<profile>]  no profile = the default for all (off for all also turns
                                                  off profiles turned on by name); default clears a profile's own settings
          sessionhopper warmup set [<profile>] [mode smart|fixed] [time HH:MM|none] [days sun,mon,…|all] [lead <min>]
                                  [follow on|off] [max <n>] [dry-run on|off] [keep-awake on|off]
                                  [delivery local|scheduled|both] [scheduled-time HH:MM|none] [scheduled-days sun,…|all]
                                  [follow-when-scheduled on|off]  (scheduled: a claude.ai scheduled job you made does
                                  the planned start; ASH only keeps clear of its time)
          sessionhopper warmup now <profile>        send one now (refused while its window is open, paused,
                                                  off for a while, weekly-full or on extra usage)
          sessionhopper warmup tick                 one pass, for {{CliWords.WarmupTimer}} (the app ticks every minute)
          sessionhopper warmup forget               delete the learned start times
          sessionhopper warmup cloud create <profile> [time HH:MM] [days sun,…|all] [delivery scheduled|both] [--replace]
                                                  make a claude.ai scheduled job that does the planned start (one `claude -p`
                                                  on that account through Claude Code's RemoteTrigger tool; default: its warm-up
                                                  time or 06:00, every day, delivery both)
          sessionhopper warmup cloud list <profile> the stored job and the account's jobs, live
          sessionhopper warmup cloud off <profile>  turn the job off and go back to local delivery (delete it on claude.ai)
          sessionhopper version | --version | -v    this tool's version (does not start claude)
          sessionhopper log [-n 20] [--json]        the switch log
          sessionhopper doctor                      check claude, logins, shared history, thresholds
          sessionhopper install-hooks --profile X   report usage from sessions started without sessionhopper
          sessionhopper uninstall-hooks --profile X undo install-hooks
          sessionhopper shim [claude args...]       for cmux/IDEs: interactive runs are supervised, the rest
                                                  go straight to claude ({{CliWords.ShimNameHelp}})

        Not affiliated with Anthropic. It starts the unmodified `claude`, never reads your Claude login, and makes
        no network requests of its own (`refresh` and warm-up run `claude`, one small request per profile). A key or setup-token you store with `profiles key` is handed only to that profile's `claude` (and, with API-key spend on in the app, an OpenRouter key also to OpenRouter's key-usage endpoint).
        """);
        return 0;
    }
}

internal static class CliWords
{
    private static bool Windows => Os.Processes is WindowsProcesses;

    internal const string McpUnavailable = "not available on Windows yet";
    internal static string EndInput => Windows ? "Ctrl-Z then Enter" : "Ctrl-D";
    internal const string PopupChannel = "mac";
    internal static string PopupHelp => Windows ? "Windows notification" : $"{Words.Computer} pop-up";
    internal static string SecretStore => Windows ? Words.Keychain : "private file for this test build";
    internal static string WarmupTimer => Windows ? "Task Scheduler" : "cron or a systemd timer";
    internal static string ShellUsage => Windows ? "usage: sessionhopper shell [install|remove|status|link-shim]"
        : "usage: sessionhopper shell [install|remove|status|link-shim] [--shell zsh|bash|fish|tcsh] [--force]";
    internal static string ShellHelp => Windows
        ? "  sessionhopper shell [install|remove|status]  make `claude` run through this in PowerShell and other terminals"
        : "  sessionhopper shell [install|remove|status] [--shell zsh|bash|fish|tcsh]  make `claude` run through this";
    internal static string ShimHelp => Windows
        ? "  sessionhopper shell link-shim             make claude.exe for IDEs"
        : "  sessionhopper shell link-shim             ~/.local/bin/sessionhopper-shim for cmux / JetBrains";
    internal static string ShimNameHelp => Windows ? "use claude.exe from shell link-shim" : "or link the binary as *-shim";
}
