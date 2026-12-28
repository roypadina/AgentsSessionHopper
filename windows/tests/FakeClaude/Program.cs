using System.Collections;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SessionHopper.FakeClaude;

// Plays Claude Code: the C# twin of the bash stub in Tests/SessionHopperIntegrationTests/Harness.swift, with the same files in the same
// folder T (FAKE_CLAUDE_DIR, or the folder of this program). Unlike the stub it runs the hooks and the status line that --settings names, the
// way Claude Code runs them, so the settings themselves are tested too.
//
// It writes: launches, cwds, pids, auths, argv-<s8>-<n>, env-<s8>-<n>, up-<s8>-<n>, sn-<s8>, sid-<ROLE>, hooks.log, hook-out, hook-out.d/,
// statusline-out, wk*, wake-*, and the transcript in the profile's projects folder. <s8>: first 8 characters of the supervised session;
// <n>: its launches, counted from 1.
// It reads: claude-version, auth-delay, auth-exit, honest-resume, no-transcript, wake-hold, wake-ups-delay, <profile>/logged-out, and
// `scenario-<ROLE>` or `scenario`: one step per line, `#` starts a comment. "launch 2" begins the steps of the second launch; steps before
// any such line are for every launch.
//
//   boot [startup|resume|clear]    the SessionStart hook
//   emit <event> [json]            that hook, with these members added to its input
//   emit-sub <event> [json]        the same from a subagent
//   prompt [text]                  the user sends a prompt: UserPromptSubmit, then the transcript line
//   reply                          a finished answer in the transcript
//   stop [json]                    reply, and the Stop hook
//   fail [error] [json]            an API error in the transcript, and StopFailure (rate_limit)
//   submit-owed                    plays the turn of a "[sessionhopper]" prompt when this launch got one
//   tx <kind> [text]               only a transcript line: user reply tool_use tool_result interrupt api_error no_response stop_summary
//   usage <percent> [resets at]    the status line, with this use of the 5-hour limit
//   wait <s>   wait-file <name> [s]   wait-gone <name> [s]     `~name`: a file of the session in the state folder, as ~busy
//   mark <name>                    makes that file
//   print <text>   error <text>    a line on the output or the error stream
//   read                           one line of the input, added to `input`
//   child <s>                      leaves a program on this console that stays that long; its id goes to `children`
//   ignore-end                     from now on Ctrl-Break and a closing window do nothing
//   slow-exit [s]                  it takes that long to end
//   exit <code>                    ends by itself, without SessionEnd
// After the last step it waits, plays the turns a waiting hook asks for, and ends on Ctrl-Break, twice Ctrl-C or the end of a stream input.
if (args is ["--stay", var seconds]) { Thread.Sleep(int.Parse(seconds) * 1000); return 0; }
Console.OutputEncoding = new UTF8Encoding(false);
// Claude Code reads a pipe as UTF-8, whatever code page the console has.
if (Console.IsInputRedirected) Console.SetIn(new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)));
return new Fake(args).Run();

namespace SessionHopper.FakeClaude
{
    internal sealed class Fake(string[] args)
    {
        private readonly string T = Env("FAKE_CLAUDE_DIR") ?? AppContext.BaseDirectory;
        private readonly object ending = new();
        private string sid = "", pool = "", s8 = "";
        private int n;
        private double slowExit;
        private bool ignoreEnd, ended;
        private Hooks hooks = null!;
        private Terminal? terminal;

        internal static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

        private string ConfigDir => Env("CLAUDE_CONFIG_DIR") ?? Path.Combine(Env("USERPROFILE") ?? Env("HOME") ?? "", ".claude");
        private string F(string name) => Path.Combine(T, name);
        private string? Read(string name) => File.Exists(F(name)) ? File.ReadAllText(F(name)).Trim() : null;

        private void Add(string name, string text) => Shared.Add(F(name), text);

        public int Run()
        {
            var dir = Env("CLAUDE_CONFIG_DIR") ?? "<unset>";
            if (args.FirstOrDefault() == "auth")
            {
                Add("auths", $"{dir} {string.Join(' ', args)}\n");
                // The real one says "signed out" when another folder holds its secrets.
                if (Env("CLAUDE_SECURESTORAGE_CONFIG_DIR") != null) return 1;
                if (Read("auth-delay") is { } delay) Pause(Number(delay));
                if (Read("auth-exit") is { } code) return int.Parse(code);
                return File.Exists(Path.Combine(ConfigDir, "logged-out")) ? 1 : 0;
            }
            var version = Read("claude-version") ?? "9.9.9 (stub)";
            // The supervisor's own question for the version is not a launch.
            if (Env("SESSIONHOPPER_PROBE") == "version") { Console.WriteLine(version); return 0; }
            Add("pids", Environment.ProcessId + "\n");
            Add("launches", $"{dir} {string.Join(' ', args).ReplaceLineEndings(" ")}\n");
            Add("cwds", Environment.CurrentDirectory + "\n");
            if (args.FirstOrDefault() == "--version") { Console.WriteLine(version); return 0; }

            for (var i = 1; i < args.Length; i++) if (args[i - 1] is "--session-id" or "--resume") sid = args[i];
            if (sid == "" && args.Contains("-p")) sid = Guid.NewGuid().ToString();
            if (File.Exists(F("honest-resume")) && args.Contains("--resume") && !Directory.EnumerateFiles(Path.Combine(ConfigDir, "projects"), sid + ".jsonl", SearchOption.AllDirectories).Any())
            {
                Console.Error.WriteLine("No conversation found with session ID: " + sid);
                return 1;
            }
            // Claude Code saves a conversation once it has a prompt; `no-transcript` plays one that has none yet.
            if (sid != "" && !File.Exists(F("no-transcript"))) Transcript("");
            Identity();
            hooks = new Hooks(args, F, () => (sid, s8, n), TranscriptPath);

            using var brk = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, End);
            using var close = PosixSignalRegistration.Create(PosixSignal.SIGHUP, End);
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, End);
            // An event, not a key: the console is not in raw mode.
            using var ctrlC = PosixSignalRegistration.Create(PosixSignal.SIGINT, End);
            var stream = args.Contains("stream-json");
            if (!stream && !args.Contains("-p") && !Console.IsInputRedirected && OperatingSystem.IsWindows())
                terminal = new Terminal(() => Finish("prompt_input_exit", 0));
            foreach (var (verb, rest) in Steps()) Step(verb, rest);
            if (stream) new Thread(() => { while (Console.In.ReadLine() is { } line) Add("input", line + "\n"); Finish("other", 0); }) { IsBackground = true }.Start();
            while (true) { PlayWake(); Thread.Sleep(50); }
        }

        /// <summary>Keyed on the supervised session, which stays the same after /clear.</summary>
        private void Identity()
        {
            pool = Env("SESSIONHOPPER_SESSION_ID") ?? (sid == "" ? "none" : sid);
            s8 = pool[..Math.Min(8, pool.Length)];
            n = int.Parse(Read("sn-" + s8) ?? "0") + 1;
            File.WriteAllText(F("sn-" + s8), n + "\n");
            var shown = new Regex("^(CLAUDE_CONFIG_DIR|CLAUDECODE|CLAUDE_CODE_.*|SESSIONHOPPER_.*|ANTHROPIC_.*)$");
            var secret = new Regex("^(ANTHROPIC_[A-Z_]*(KEY|TOKEN)|CLAUDE_CODE_OAUTH_TOKEN)$");
            var env = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(v => (Key: (string)v.Key, Value: (string)v.Value!)).Where(v => shown.IsMatch(v.Key));
            File.WriteAllText(F($"env-{s8}-{n}"), string.Concat(env.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={(secret.IsMatch(v.Key) ? "<set>" : v.Value)}\n")));
            if (Env("ROLE") is { } role) File.WriteAllText(F("sid-" + role), sid + "\n");
            File.WriteAllText(F($"up-{s8}-{n}"), "");
            // Last: a launch counted by its argv file already has its env and sid files.
            File.WriteAllText(F($"argv-{s8}-{n}.new"), string.Concat(args.Select(a => a + "\0")));
            File.Move(F($"argv-{s8}-{n}.new"), F($"argv-{s8}-{n}"), true);
        }

        private List<(string Verb, string Words)> Steps()
        {
            var file = Env("ROLE") is { } role && File.Exists(F("scenario-" + role)) ? "scenario-" + role : "scenario";
            var steps = new List<(string, string)>();
            int? launch = null;
            foreach (var raw in (Read(file) ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (line == "" || line[0] == '#') continue;
                var parts = line.Split(' ', 2);
                var rest = parts.Length > 1 ? parts[1].Trim() : "";
                if (parts[0] == "launch") launch = int.Parse(rest);
                else if (launch == null || launch == n) steps.Add((parts[0], rest));
            }
            return steps;
        }

        private void Step(string verb, string rest)
        {
            var words = rest.Split(' ', 2);
            var more = words.Length > 1 ? words[1] : "";
            switch (verb)
            {
                case "boot": hooks.Emit("SessionStart", new JsonObject { ["source"] = rest == "" ? args.Contains("--resume") ? "resume" : "startup" : rest }); break;
                case "emit": hooks.Emit(words[0], Json(more)); break;
                case "emit-sub":
                    var sub = Json(more);
                    (sub["agent_id"], sub["agent_type"]) = ("sub1", "general-purpose");
                    hooks.Emit(words[0], sub, "sub:" + words[0]);
                    break;
                case "prompt": Prompt("human", rest == "" ? "go" : rest); break;
                case "reply": Line("reply"); break;
                case "stop": Stop(Json(rest)); break;
                case "fail":
                    Line("api_error");
                    var failed = Json(more);
                    failed["error"] = words[0] == "" ? "rate_limit" : words[0];
                    hooks.Emit("StopFailure", failed);
                    break;
                case "submit-owed": SubmitOwed(); break;
                case "tx": Line(words[0], more); break;
                case "usage": hooks.StatusLine(Number(words[0]), more == "" ? 4102444800 : long.Parse(more)); break;
                case "wait": Pause(Number(rest)); break;
                case "wait-file": Await(words[0], more, there: true); break;
                case "wait-gone": Await(words[0], more, there: false); break;
                case "mark": File.WriteAllText(F(rest), ""); break;
                case "print": Console.WriteLine(rest); break;
                case "error": Console.Error.WriteLine(rest); break;
                case "read": Add("input", Console.In.ReadLine() + "\n"); break;
                case "child":
                    var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, ArgumentList = { "--stay", rest } };
                    Add("children", System.Diagnostics.Process.Start(start)!.Id + "\n");
                    break;
                case "ignore-end": ignoreEnd = true; break;
                case "slow-exit": slowExit = rest == "" ? 1 : Number(rest); break;
                case "exit": Finish(null, int.Parse(rest)); break;
                default: Lost("no such step: " + verb); break;
            }
        }

        private static double Number(string s) => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        private static JsonObject Json(string s) => s.Trim() == "" ? [] : (JsonObject)JsonNode.Parse(s)!;
        private static void Pause(double seconds) => Thread.Sleep(TimeSpan.FromSeconds(seconds));

        /// <summary>A scenario that cannot go on: the test looks for this file.</summary>
        private void Lost(string why)
        {
            Add("sync-lost", why + "\n");
            Finish(null, 97);
        }

        private void Await(string name, string seconds, bool there)
        {
            var path = name[0] == '~' ? Path.Combine(Env("SESSIONHOPPER_STATE_DIR") ?? T, "sessions", pool + "." + name[1..]) : F(name);
            var until = DateTime.UtcNow.AddSeconds(seconds == "" ? 10 : Number(seconds));
            while (File.Exists(path) != there)
            {
                if (DateTime.UtcNow > until) Lost($"{(there ? "wait-file" : "wait-gone")} {name}");
                PlayWake();
                Thread.Sleep(50);
            }
        }

        // MARK: ending

        private void End(PosixSignalContext c)
        {
            c.Cancel = true;
            if (ignoreEnd) { File.WriteAllText(F($"end-ignored-{s8}-{n}"), ""); return; }
            Finish("other", 0);
        }

        /// <summary>Ends as Claude Code does: SessionEnd hook, its waiting hooks, the console as it was. No reason: just the exit code.</summary>
        private void Finish(string? reason, int code)
        {
            lock (ending)
            {
                if (ended) return;
                ended = true;
                if (slowExit > 0 && reason != null) { File.WriteAllText(F($"term-seen-{s8}-{n}"), ""); Pause(slowExit); }
                if (reason != null) hooks.Emit("SessionEnd", new JsonObject { ["reason"] = reason });
                hooks.EndWaiters();
                terminal?.Dispose();
                Environment.Exit(code);
            }
        }

        // MARK: turns

        private void Prompt(string who, string text, string? id = null)
        {
            id ??= "p-" + Guid.NewGuid().ToString("N")[..12];
            hooks.Emit("UserPromptSubmit", new JsonObject { ["prompt"] = text, ["prompt_id"] = id });
            Line(who, text, id);
        }

        private void Stop(JsonObject more)
        {
            Line("reply");
            more.TryAdd("background_tasks", new JsonArray());
            hooks.Emit("Stop", more);
        }

        /// <summary>"submitted" only when the engine saw that a turn began.</summary>
        private void SubmitOwed()
        {
            if (args.FirstOrDefault(a => a.StartsWith("[sessionhopper]", StringComparison.Ordinal)) is not { } owed) return;
            Prompt("human", owed);
            var busy = File.Exists(Path.Combine(Env("SESSIONHOPPER_STATE_DIR") ?? T, "sessions", pool + ".busy"));
            File.WriteAllText(F($"{(busy ? "submitted" : "submit-ignored")}-{s8}-{n}"), "");
        }

        /// <summary>A waiting hook ended with code 2: Claude Code starts a turn with what it wrote to its error stream.</summary>
        private void PlayWake()
        {
            if (!hooks.Woken.TryDequeue(out var said)) return;
            var number = int.Parse(Read("wake-count") ?? "0") + 1;
            File.WriteAllText(F("wake-count"), number + "\n");
            File.WriteAllText(F($"wake-{number}.txt"), said);
            // The user types, or a dialog is up: Claude Code keeps it for later.
            if (File.Exists(F("wake-hold"))) { File.WriteAllText(F($"wake-held-{number}"), ""); return; }
            if (Read("wake-ups-delay") is { } delay) Pause(Number(delay));
            var id = $"wk-{Environment.ProcessId}-{number}";
            File.WriteAllText(F($"wake-id-{number}"), id + "\n");
            Prompt("task", "<task-notification>\n<summary>Stop hook feedback</summary>\n</task-notification>\n<system-reminder>\nStop hook blocking error from command \"Stop\": "
                + said.TrimEnd() + "\n</system-reminder>", id);
            File.WriteAllText(F($"wake-turn-{number}"), "");
            Stop(new JsonObject { ["stop_hook_active"] = true });
        }

        // MARK: transcript

        private string TranscriptPath() => Path.Combine(ConfigDir, "projects", Regex.Replace(Environment.CurrentDirectory, "[^A-Za-z0-9-]", "-"), sid + ".jsonl");

        private void Transcript(string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TranscriptPath())!);
            Shared.Add(TranscriptPath(), text);
        }

        private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

        /// <summary>The shapes the engine reads, as in the bash stub.</summary>
        private void Line(string kind, string text = "", string? id = null)
        {
            JsonObject User(JsonNode content) => new() { ["type"] = "user", ["message"] = new JsonObject { ["content"] = content } };
            JsonObject Assistant(string? reason, params JsonNode[] content)
            {
                var m = new JsonObject { ["content"] = new JsonArray(content) };
                if (reason != null) m.Insert(0, "stop_reason", reason);
                return new() { ["type"] = "assistant", ["message"] = m };
            }
            var line = kind switch
            {
                "user" => User(text == "" ? "go" : text),
                "human" or "task" => User(text),
                "reply" => Assistant("end_turn", Text("Done.")),
                "tool_use" => Assistant("tool_use"),
                "tool_result" => User(new JsonArray(new JsonObject { ["type"] = "tool_result", ["content"] = "ok" })),
                "interrupt" => User(new JsonArray(Text("[Request interrupted by user for tool use]"))),
                "api_error" => Assistant(null, Text("API Error")),
                "no_response" => Assistant("stop_sequence", Text("No response requested.")),
                "stop_summary" => new() { ["type"] = "system", ["subtype"] = "stop_hook_summary" },
                _ => null,
            };
            if (line == null) { Lost("no such transcript line: " + kind); return; }
            if (kind == "api_error") line["isApiErrorMessage"] = true;
            if (id != null) line["promptId"] = id;
            if (kind == "human") (line["origin"], line["promptSource"]) = (new JsonObject { ["kind"] = "human" }, "typed");
            if (kind == "task") (line["origin"], line["promptSource"]) = (new JsonObject { ["kind"] = "task-notification", ["producer"] = "session-task" }, "system");
            line["timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
            Transcript(Hooks.Plain(line) + "\n");
        }
    }
}
