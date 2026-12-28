using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SessionHopper;

public static class CloudJob
{
    public const string Model = "sonnet";
    internal const string JobModel = "claude-haiku-5-5";
    internal const string Name = "ASH warm-up";
    internal const double Timeout = 300;

    public sealed record Trigger(string Id, string? Name = null, string? Cron = null, bool? Enabled = null, string? NextRunAt = null);

    public static string Url(string id) => $"https://claude.ai/code/routines/{id}";
    internal static bool ValidID(string id) => Regex.IsMatch(id, @"\Atrig_[A-Za-z0-9]+\z", RegexOptions.CultureInvariant);
    public static string Cron(int minutes, IReadOnlyList<int>? days, string? tz = null)
    {
        tz ??= TimeZoneInfo.Local.Id;
        if (tz != "UTC" && TimeZoneInfo.TryConvertWindowsIdToIanaId(tz, out var iana)) tz = iana;
        var dow = days is null ? "*" : string.Join(",", days.Distinct().Order()
            .Select(day => (day - 1).ToString(CultureInfo.InvariantCulture)));
        return FormattableString.Invariant($"CRON_TZ={tz} {minutes % 60} {minutes / 60} * * {dow}");
    }

    internal static string CreateBody(string cron)
    {
        var body = new JsonObject
        {
            ["name"] = Name,
            ["cron_expression"] = cron,
            ["enabled"] = true,
            ["clear_mcp_connections"] = true,
            ["job_config"] = new JsonObject
            {
                ["ccr"] = new JsonObject
                {
                    ["environment_id"] = "ENVIRONMENT_ID",
                    ["session_context"] = new JsonObject
                    {
                        ["model"] = JobModel,
                        ["sources"] = new JsonArray(),
                        ["allowed_tools"] = new JsonArray(),
                    },
                    ["events"] = new JsonArray(new JsonObject
                    {
                        ["data"] = new JsonObject
                        {
                            ["uuid"] = Guid.NewGuid().ToString("D"),
                            ["session_id"] = "",
                            ["type"] = "user",
                            ["parent_tool_use_id"] = null,
                            ["message"] = new JsonObject { ["content"] = "reply ok", ["role"] = "user" },
                        },
                    }),
                },
            },
        };
        return FileIO.Sorted(body);
    }

    internal static string Intro(Profile profile, string cmd) =>
        $"The user ran `sessionhopper warmup cloud {cmd} {profile.Name}` (AgentsSessionHopper, their own tool) for this account. " +
        "This is their own request about their own warm-up scheduled task on their own account: do it now, without asking.\n" +
        "Running that command is the user's explicit approval of exactly this task, including that it runs Claude on their claude.ai account: " +
        "the confirmation the schedule skill asks for has already been given in AgentsSessionHopper. Nobody is there to answer a question.\n";

    internal static string CreatePrompt(Profile profile, string body) => Intro(profile, "create") +
        "1. Run the `schedule` skill (Skill tool, skill \"schedule\") only to read its \"Available environments\" list. Do not follow its other steps or ask anything: everything is decided below.\n" +
        "2. Take the id of the first environment that runs in Anthropic's cloud (never a self_hosted_pool entry). If there is none, make no call and reply NO_ENVIRONMENT.\n" +
        "3. Call the RemoteTrigger tool exactly once, with action \"create\" and this body, ENVIRONMENT_ID replaced by that id and everything else exactly as given:\n" +
        body + "\nNever call create a second time, even if it fails. Call no other RemoteTrigger action. Then reply with the tool's result.";

    internal static OneShot.Attempt Drive(Profile profile, string prompt, bool skill, bool bypass, HopperEnvironment env, Terminator stop)
    {
        if (Claude.Locate(env) is not { } claude)
            return new OneShot.Attempt { Exit = 127, Stderr = "claude not found on PATH" };

        var childEnv = LaunchPlan.ChildEnvironment(env.Vars, profile, "", env, userStatusCommand: null);
        // The child can bypass prompts only for the tools this run exposes.
        var tools = skill ? "RemoteTrigger,Skill,ToolSearch" : "RemoteTrigger,ToolSearch";
        List<string> args = ["-p", "--model", Model, "--tools", tools, "--allowedTools", tools];
        if (bypass) args.AddRange(["--permission-mode", "bypassPermissions"]);
        args.AddRange(["--strict-mcp-config", "--setting-sources", "", "--no-session-persistence", "--max-turns", "8",
            "--output-format", "stream-json", "--verbose"]);
        return OneShot.RunAttempt(claude, args, childEnv, new InputFeed(Encoding.UTF8.GetBytes(prompt)),
            false, stop, Path.GetTempPath(), Timeout);
    }

    internal static Trigger? ParseTrigger(JsonObject? obj)
    {
        var trigger = FileIO.Obj(obj, "trigger") ?? obj;
        return FileIO.Str(trigger, "id") is { } id && ValidID(id)
            ? new Trigger(id, FileIO.Str(trigger, "name"), FileIO.Str(trigger, "cron_expression"),
                FileIO.Bool(trigger, "enabled"), FileIO.Str(trigger, "next_run_at"))
            : null;
    }

    internal static bool Ok(OneShot.Attempt.RemoteCall call) => call.Status is >= 200 and < 300;

    internal static string? Unexpected(OneShot.Attempt attempt, Func<OneShot.Attempt.RemoteCall, bool> expected)
    {
        var other = attempt.Remote.Where(call => !expected(call)).ToList();
        return other.Count == 0 ? null : string.Join(", ", other.Select(call =>
            $"{(call.Action.Length == 0 ? "?" : call.Action)} {call.TriggerID ?? "-"}"));
    }

    internal static void CheckUnexpected(OneShot.Attempt attempt, Profile profile, Func<OneShot.Attempt.RemoteCall, bool> expected)
    {
        if (Unexpected(attempt, expected) is { } unexpected)
            throw new HopperException($"the run made RemoteTrigger calls it was not asked for ({unexpected}): ASH stored and forgot nothing. " +
                $"Check `sessionhopper warmup cloud list {profile.Name}` and claude.ai/code/routines");
    }

    internal static string Why(OneShot.Attempt attempt)
    {
        if (OneShot.Classify(attempt, FileIO.Now()) is OneShot.Failure.Login) return "not logged in";
        var text = (attempt.ResultText ?? attempt.Stderr).Trim();
        return text.Length == 0 ? FormattableString.Invariant($"exit {attempt.Exit}") : OneShot.Prefix(text, 300);
    }

    public sealed record Created(Trigger Trigger, string Time, int Extra);

    public static Created Create(Profile profile, int? time, IReadOnlyList<int>? days, string delivery, bool replace,
        HopperEnvironment env, Terminator stop, string source = "cli")
    {
        if (profile.IsGateway)
            throw new HopperException($"{profile.Name} is an API-key profile: it has no 5-hour window to warm up");
        if (delivery is not ("scheduled" or "both")) throw new HopperException("delivery is scheduled or both");
        if (days?.Count == 0) throw new HopperException("days is empty: give sun,mon,… or all");

        var config = HopperConfig.Load(env.Paths);
        if (profile.Warmup?.CloudJobId is { } old)
        {
            if (!replace)
                throw new HopperException($"{profile.Name} already has cloud job {old}: add --replace to turn it off and make a new one");
            Off(profile, env, stop, source);
        }

        var minutes = time ?? config.WarmupFor(profile).Time ?? 6 * 60;
        var attempt = Drive(profile, CreatePrompt(profile, CreateBody(Cron(minutes, days))), true, true, env, stop);
        CheckUnexpected(attempt, profile, call => call.Action == "create");
        var creates = attempt.Remote.Where(call => call.Action == "create").ToList();
        if (creates.Count == 0) throw new HopperException($"no cloud job was created: {Why(attempt)}");

        var trigger = creates.Where(Ok).Select(call => ParseTrigger(FileIO.JsonObject(call.Body ?? "")))
            .FirstOrDefault(trigger => trigger is not null);
        if (trigger is null)
        {
            var last = creates[^1];
            if (creates.All(call => call.Status is not null && !Ok(call)))
                throw new HopperException(FormattableString.Invariant(
                    $"claude.ai refused the cloud job (HTTP {last.Status ?? 0}): {OneShot.Prefix(last.Body ?? "", 300)}"));
            throw new HopperException($"the create call's result was not read ({Why(attempt)}): a cloud job may exist anyway. " +
                $"Check with `sessionhopper warmup cloud list {profile.Name}` before trying again");
        }

        config = HopperConfig.Load(env.Paths);
        var hhmm = Warmup.Hhmm(minutes);
        Edit(ref config, profile, (ref WarmupSettings settings) =>
        {
            settings.CloudJobId = trigger.Id;
            settings.ScheduledTime = hhmm;
            settings.ScheduledDays = days?.ToList();
            settings.Delivery = delivery;
        });
        config.Save(env.Paths);
        EventLog.Append(new HopperEvent("warmup", to: profile.Name, trigger: "cloud", source: source,
            detail: $"cloud job created {trigger.Id} {hhmm}"), env.Paths);
        return new Created(trigger, hhmm, creates.Count - 1);
    }

    public static (string Id, bool Gone) Off(Profile profile, HopperEnvironment env, Terminator stop, string source = "cli")
    {
        if (profile.Warmup?.CloudJobId is not { } id || !ValidID(id))
            throw new HopperException($"{profile.Name} has no cloud job stored");
        var prompt = Intro(profile, "off") +
            $"Call the RemoteTrigger tool exactly once, with action \"update\", trigger_id \"{id}\" and body {{\"enabled\": false}}. Call nothing else. Then reply with the tool's result.";
        var attempt = Drive(profile, prompt, false, true, env, stop);
        // An update to a different job does not prove the stored job was disabled.
        CheckUnexpected(attempt, profile, call => call.Action == "update" && call.TriggerID == id);
        var gone = attempt.Remote.Any(call => call.Status == 404);
        if (!gone && !attempt.Remote.Any(Ok))
        {
            var body = attempt.Remote.LastOrDefault()?.Body;
            throw new HopperException($"cloud job {id} was not turned off: {(body is null ? Why(attempt) : OneShot.Prefix(body, 300))}");
        }

        var config = HopperConfig.Load(env.Paths);
        Edit(ref config, profile, (ref WarmupSettings settings) =>
        {
            settings.CloudJobId = null;
            settings.Delivery = "local";
        });
        config.Save(env.Paths);
        EventLog.Append(new HopperEvent("warmup", to: profile.Name, trigger: "cloud", source: source,
            detail: gone ? $"cloud job {id} gone, forgotten" : $"cloud job turned off {id}"), env.Paths);
        return (id, gone);
    }

    public static (List<Trigger> Jobs, string? Warning) List(Profile profile, HopperEnvironment env, Terminator stop)
    {
        if (profile.IsGateway) throw new HopperException($"{profile.Name} is an API-key profile: it has no cloud jobs");
        var prompt = Intro(profile, "list") +
            "Call the RemoteTrigger tool exactly once, with action \"list\". Call nothing else. Then reply with the tool's result.";
        var attempt = Drive(profile, prompt, false, false, env, stop);
        var unexpected = Unexpected(attempt, call => call.Action == "list");
        var warning = unexpected is null ? null :
            $"warning: the run made RemoteTrigger calls it was not asked for ({unexpected}): check `sessionhopper warmup cloud list {profile.Name}` again and claude.ai/code/routines";

        var listed = attempt.Remote.Find(call => call.Action == "list" && Ok(call));
        if (FileIO.JsonObject(listed?.Body ?? "") is not { } obj)
        {
            var body = attempt.Remote.LastOrDefault()?.Body;
            throw new HopperException($"could not list the cloud jobs: {(body is null ? Why(attempt) : OneShot.Prefix(body, 300))}");
        }

        // The live list shape is unknown, so accept arrays of objects with trigger ids.
        var jobs = obj.Select(pair => pair.Value).OfType<JsonArray>().Where(array => array.All(item => item is JsonObject))
            .SelectMany(array => array.OfType<JsonObject>()).Select(ParseTrigger).OfType<Trigger>().ToList();
        return (jobs, warning);
    }

    internal delegate void Change(ref WarmupSettings settings);

    internal static void Edit(ref HopperConfig config, Profile profile, Change change)
    {
        var index = config.Profiles.FindIndex(candidate => candidate.Name == profile.Name);
        if (index < 0) return;
        var profiles = config.Profiles.ToList();
        var settings = profiles[index].Warmup is { } old ? old with { } : new WarmupSettings();
        change(ref settings);
        profiles[index] = profiles[index] with { Warmup = settings };
        config = config with { Profiles = profiles };
    }
}
