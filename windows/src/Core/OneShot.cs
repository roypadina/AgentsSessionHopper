using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SessionHopper.Platform;

namespace SessionHopper;

public static class OneShot
{
    public enum Format { Text, Json, StreamJSON }

    public const int AllFullExit = 75;

    public static (List<string> Args, Format Format) Prepare(IReadOnlyList<string> args)
    {
        var output = new List<string>();
        var format = Format.Text;
        const string flag = "--output-format";
        for (var i = 0; i < args.Count; i++)
        {
            string? value;
            if (args[i] == flag && i + 1 < args.Count)
                value = args[++i];
            else if (args[i].StartsWith(flag + "=", StringComparison.Ordinal))
                value = args[i][(flag.Length + 1)..];
            else
            {
                output.Add(args[i]);
                continue;
            }

            format = value switch { "json" => Format.Json, "stream-json" => Format.StreamJSON, _ => Format.Text };
        }

        if (!output.Contains("-p") && !output.Contains("--print")) output.Insert(0, "-p");
        output.AddRange([flag, "stream-json"]);
        if (!output.Contains("--verbose")) output.Add("--verbose");
        return (output, format);
    }

    public static string? SessionID(IReadOnlyList<string> args)
    {
        var arguments = args.ToList();
        foreach (var flag in new[] { "--session-id", "--resume", "-r" })
        {
            var index = arguments.IndexOf(flag);
            if (index >= 0 && index + 1 < args.Count) return args[index + 1];
            var value = args.FirstOrDefault(arg => arg.StartsWith(flag + "=", StringComparison.Ordinal));
            if (value is not null) return value[(flag.Length + 1)..];
        }
        return null;
    }

    public static List<string> RetryArgs(IReadOnlyList<string> args, string projects)
    {
        const string flag = "--session-id";
        var output = args.ToList();
        var equals = output.FindIndex(arg => arg.StartsWith(flag + "=", StringComparison.Ordinal));
        if (equals >= 0)
        {
            output[equals] = flag;
            output.Insert(equals + 1, args[equals][(flag.Length + 1)..]);
        }

        var index = output.IndexOf(flag);
        if (index < 0 || index + 1 == output.Count || Transcripts.Find(output[index + 1], projects) is null)
            return args.ToList();

        output[index] = "--resume";
        return output;
    }

    public sealed record Attempt
    {
        public ProfileLimits? Limits { get; set; }
        public (string Type, double? ResetsAt)? Rejected { get; set; }
        public string? Status { get; set; }
        public bool Overage { get; set; }
        public string? ResultLine { get; set; }
        public string? ResultText { get; set; }
        public bool IsError { get; set; }
        public string Stderr { get; set; } = "";
        public int Exit { get; set; }
        public List<RemoteCall> Remote { get; set; } = [];

        public sealed record RemoteCall
        {
            public string Id { get; set; }
            public string Action { get; set; }
            public string? TriggerID { get; set; }
            public int? Status { get; set; }
            public string? Body { get; set; }

            public RemoteCall(string id, string action, string? triggerID = null, int? status = null, string? body = null)
            {
                Id = id;
                Action = action;
                TriggerID = triggerID;
                Status = status;
                Body = body;
            }
        }

        public void Read(string line, double now)
        {
            var obj = FileIO.JsonObject(line);
            switch (FileIO.Str(obj, "type"))
            {
                case "rate_limit_event":
                    if (FileIO.Obj(obj, "rate_limit_info") is not { } info) return;
                    Limits = OneShot.Limits(info, now) ?? Limits;
                    Status = FileIO.Str(info, "status");
                    if (FileIO.Bool(info, "isUsingOverage") == true ||
                        (FileIO.Str(info, "overageStatus")?.StartsWith("allowed", StringComparison.Ordinal) == true &&
                         Status?.StartsWith("allowed", StringComparison.Ordinal) != true))
                        Overage = true;
                    if (Status == "rejected")
                        Rejected = (FileIO.Str(info, "rateLimitType") ?? "five_hour", LimitWindow.KnownReset(FileIO.Num(info, "resetsAt")));
                    break;

                case "assistant":
                    foreach (var content in MessageContent(obj))
                    {
                        if (FileIO.Str(content, "type") != "tool_use" || FileIO.Str(content, "name") != "RemoteTrigger")
                            continue;
                        var input = FileIO.Obj(content, "input");
                        Remote.Add(new RemoteCall(FileIO.Str(content, "id") ?? "", FileIO.Str(input, "action") ?? "",
                            FileIO.Str(input, "trigger_id")));
                    }
                    break;

                case "user":
                    foreach (var content in MessageContent(obj))
                    {
                        if (FileIO.Str(content, "type") != "tool_result") continue;
                        var id = FileIO.Str(content, "tool_use_id");
                        var call = Remote.Find(call => call.Id == id);
                        if (call is null) continue;
                        var text = FileIO.Str(content, "content");
                        if (text is null && FileIO.Arr(content, "content") is { } blocks &&
                            blocks.All(block => block is JsonObject))
                            text = string.Concat(blocks.OfType<JsonObject>().Select(block => FileIO.Str(block, "text")));
                        if (text is null) continue;

                        var newline = text.IndexOf('\n');
                        var head = newline < 0 ? text : text[..newline];
                        call.Status = head.StartsWith("HTTP ", StringComparison.Ordinal) &&
                            int.TryParse(head.AsSpan(5), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var status)
                            ? status : null;
                        // Create and update can append a summary after the JSON.
                        var end = text.LastIndexOfAny(['}', ']']);
                        call.Body = newline < 0 ? null : end > newline ? text[(newline + 1)..(end + 1)] : text[(newline + 1)..];
                    }
                    break;

                case "result":
                    ResultLine = line;
                    ResultText = FileIO.Str(obj, "result");
                    IsError = FileIO.Bool(obj, "is_error") ?? FileIO.Str(obj, "subtype") != "success";
                    break;
            }
        }

        private static IEnumerable<JsonObject> MessageContent(JsonObject? obj) =>
            FileIO.Arr(FileIO.Obj(obj, "message"), "content") is { } content && content.All(block => block is JsonObject)
                ? content.OfType<JsonObject>() : [];
    }

    public static ProfileLimits? Limits(JsonObject info, double now)
    {
        var windows = FileIO.Obj(info, "unifiedWindows");
        LimitWindow? Window(string key)
        {
            var obj = FileIO.Obj(windows, key);
            return FileIO.Num(obj, "utilization") is double used ? new(used * 100, LimitWindow.KnownReset(FileIO.Num(obj, "resetsAt"))) : null;
        }

        var five = Window("five_hour");
        var week = Window("seven_day");
        return five is null && week is null ? null : new ProfileLimits(five, week, now);
    }

    public abstract record Failure
    {
        private Failure() { }

        public sealed record None : Failure;
        public sealed record Limit(double? Until, bool Weekly) : Failure;
        public sealed record Credits : Failure;
        public sealed record Login : Failure;
        public sealed record Other : Failure;
    }

    internal static readonly string[] LimitPhrases = ["usage limit", "session limit", "weekly limit", "rate limit", "limit reached", "hit your limit"];
    internal static readonly string[] CreditPhrases = ["402", "requires more credits", "insufficient credits", "credit balance is too low", "insufficient_quota"];
    internal static readonly string[] LoginPhrases =
    [
        "not logged in", "please run /login", "oauth access token is invalid", "failed to authenticate", "authentication_error",
        "invalid bearer token", "invalid api key", "401",
    ];

    public static Failure Classify(Attempt attempt, double now)
    {
        if (attempt.Rejected is { } rejected)
            return new Failure.Limit(rejected.ResetsAt, rejected.Type.Contains("seven", StringComparison.Ordinal));
        if (!attempt.IsError && attempt.Exit == 0 && attempt.ResultLine is not null) return new Failure.None();

        var blob = ((attempt.ResultText ?? "") + "\n" + attempt.Stderr).ToLowerInvariant();
        if (CreditPhrases.Any(phrase => blob.Contains(phrase, StringComparison.Ordinal))) return new Failure.Credits();
        if (LimitPhrases.Any(phrase => blob.Contains(phrase, StringComparison.Ordinal)))
            return new Failure.Limit(ResetEpoch(blob, now),
                blob.Contains("weekly", StringComparison.Ordinal) || blob.Contains("7-day", StringComparison.Ordinal));
        if (LoginPhrases.Any(phrase => blob.Contains(phrase, StringComparison.Ordinal))) return new Failure.Login();
        return new Failure.Other();
    }

    public static double? ResetEpoch(string text, double now)
    {
        text = text.ToLowerInvariant();
        var epoch = Regex.Match(text, @"limit reached\|([0-9]{9,13})", RegexOptions.CultureInvariant);
        if (epoch.Success)
        {
            var digits = double.Parse(epoch.Groups[1].Value, CultureInfo.InvariantCulture);
            return digits > 1e11 ? digits / 1000 : digits;
        }

        var match = Regex.Match(text, @"resets (?:([a-z]{3}) (\d{1,2}), )?(\d{1,2})(?::(\d{2}))?\s*([ap]m) \(utc\)",
            RegexOptions.CultureInvariant);
        if (!match.Success) return null;

        var words = match.Value[7..].Replace(",", "").Replace("(utc)", "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
        var month = words.Length >= 3 ? Array.IndexOf(months, words[0]) + 1 : 0;
        var today = DateTimeOffset.UnixEpoch.AddSeconds(now);
        var date = today.Date;
        var clock = words[^1];
        if (month != 0 && int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var day))
        {
            date = new DateTime(today.Year, month, 1).AddDays(day - 1);
            clock = string.Concat(words.Skip(2));
        }

        var parts = clock[..^2].Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hour))
            return null;

        var minute = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : 0;
        date = date.AddHours(hour % 12 + (clock.EndsWith("pm", StringComparison.Ordinal) ? 12 : 0)).AddMinutes(minute);
        var at = (date - DateTime.UnixEpoch).TotalSeconds;
        if (month != 0 && at < now - 86_400) return (date.AddYears(1) - DateTime.UnixEpoch).TotalSeconds;
        return month == 0 && at <= now ? at + 86_400 : at;
    }

    internal static void MarkFull(Profile profile, Failure failure, Attempt attempt, StatePaths paths, double now, string? model = null)
    {
        if (failure is Failure.Limit specific && attempt.Rejected is { } rejected && !ModelLimits.AccountWide.Contains(rejected.Type))
        {
            ModelLimits.MarkFull(profile.Name, [rejected.Type, model ?? ModelLimits.DefaultModel], specific.Until ?? now + 3600, paths, now);
            return;
        }

        switch (failure)
        {
            case Failure.Credits:
                Gateway.MarkFull(profile, Gateway.NextReset(profile, now), paths, now);
                break;
            case Failure.Limit limit:
                // A missing reset gets one hour, until the next sample corrects it.
                var full = new LimitWindow(100, limit.Until ?? now + 3600);
                FileIO.Try(() => LimitStore.Update(profile.Name, paths, stored =>
                {
                    var limits = (attempt.Limits ?? stored ?? new ProfileLimits(null, null, now)) with { SampledAt = now };
                    if (profile.IsGateway) limits.SpendLimit = full;
                    else if (limit.Weekly) limits.SevenDay = full;
                    else limits.FiveHour = full;
                    return limits;
                }));
                break;
        }
    }

    public static int Run(HopperEnvironment env, IReadOnlyList<string> prefer, bool only, IReadOnlyList<string> args, InputFeed stdin, Action<string> say)
    {
        var config = HopperConfig.Load(env.Paths);
        if (config.Profiles.Count == 0)
        {
            say("no profiles yet. Run: sessionhopper profiles import");
            return 1;
        }
        if (Claude.Locate(env) is not { } claude)
        {
            say("claude not found on PATH");
            return 127;
        }

        List<Profile> order;
        try { order = config.Order(prefer, only); }
        catch (HopperException ex) { say(ex.Message); return 2; }
        var asked = order;
        var model = ModelArg(args) ?? ModelLimits.DefaultModel;
        var sampledAt = FileIO.Now();
        var spent = order.Where(p => ModelLimits.IsFull(p.Name, model, env.Paths, sampledAt))
            .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (spent.Count > 0)
        {
            say($"{model} is spent on {string.Join(", ", spent.Order(StringComparer.Ordinal))} until its reset; skipping");
            order = order.Where(p => !spent.Contains(p.Name)).ToList();
        }

        var projects = Profiles.ProjectsDir(config, env.Home);
        var (childArgs, format) = Prepare(args);
        var session = SessionID(args);
        using var stop = new Terminator();
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        var current = EventLog.LastServed(session, env.Paths);
        Attempt? last = null;
        Profile? lastProfile = null;
        Claude.RecheckSignedOut(order, env);

        while (!stop.Requested)
        {
            var policy = Policy.Load(config, env.Paths, FileIO.Now());
            // Skipping a Claude profile under gateway manual cannot leave just the key to pick.
            var remaining = order.Where(p => !skipped.Contains(p.Name)).ToList();
            if (policy.Pick(Policy.ManualFiltered(remaining, asked, config.GatewayUse), current: current) is not { } profile) break;
            var loggedIn = Claude.IsLoggedIn(profile, env);
            if (profile.IsGateway ? loggedIn != true : loggedIn == false)
            {
                say(Claude.NotLoggedIn(profile, env) + ", skipping it");
                skipped.Add(profile.Name);
                continue;
            }
            if (lastProfile is not null)
            {
                say($"{lastProfile.Name} cannot take this run, retrying on {profile.Name}");
                childArgs = RetryArgs(childArgs, projects);
            }

            var childEnv = LaunchPlan.ChildEnvironment(env.Vars, profile, "", env, userStatusCommand: null);
            var attempt = RunAttempt(claude, profile.IsGateway ? Gateway.ModelArgs(childArgs, profile) : childArgs,
                childEnv, stdin, format == Format.StreamJSON, stop);
            if (stop.Requested) return Terminator.StoppedExit;
            if (attempt.Limits is { } limits && !profile.IsGateway)
            {
                FileIO.Try(() => LimitStore.Write(limits, profile.Name, env.Paths));
                Alerts.Usage(profile.Name, env);
            }

            var failure = Classify(attempt, FileIO.Now());
            if (stop.Requested) return Terminator.StoppedExit;
            var cwd = Directory.GetCurrentDirectory();
            var detail = Prefix(attempt.ResultText ?? attempt.Stderr, 200);
            if (failure is Failure.None or Failure.Other)
            {
                var ok = failure is Failure.None;
                var served = new HopperEvent("run", session, cwd, from: lastProfile?.Name, to: profile.Name,
                    trigger: ok ? "ok" : "error", source: "run", detail: ok ? null : detail);
                EventLog.Append(served, env.Paths);
                Alerts.Event(served, env);
                if (!profile.IsGateway) Warmup.RecordPrompt(env, interactive: false);
                if (ok && Policy.Load(config, env.Paths, FileIO.Now()).OnExtra(profile))
                    Alerts.Event(new HopperEvent("extra", session, cwd, from: profile.Name, to: profile.Name,
                        trigger: "extra", source: "run"), env);
                if (stop.Requested) return Terminator.StoppedExit;
                Emit(attempt, format);
                return attempt.Exit;
            }

            if (failure is Failure.Limit limit &&
                (attempt.Rejected is not { } rejected || ModelLimits.AccountWide.Contains(rejected.Type)) &&
                Policy.Load(config, env.Paths, FileIO.Now()).ExtraRoom(profile))
                ExtraStore.MarkSpent(profile.Name, limit.Until ?? FileIO.Now() + 3600, env.Paths);

            MarkFull(profile, failure, attempt, env.Paths, FileIO.Now(), model);
            var why = failure switch { Failure.Login => "login", Failure.Credits => "credits", _ => "limit" };
            EventLog.Append(new HopperEvent("limit", session, cwd, from: profile.Name, trigger: why, source: "run",
                detail: detail, profiles: EventLog.Samples(config, env.Paths, FileIO.Now())), env.Paths);
            skipped.Add(profile.Name);
            attempt.Stderr = "";
            last = attempt;
            lastProfile = profile;
        }

        if (stop.Requested) return Terminator.StoppedExit;
        var finalPolicy = Policy.Load(config, env.Paths, FileIO.Now());
        var next = finalPolicy.NextRoom(order) is { } reset ? $" First reset: {reset.Profile.Name}, {ProfileLimits.ResetAt(reset.At)}." : "";
        say("no profile can take this run." + next);
        foreach (var profile in order)
        {
            var label = finalPolicy.SignedOut.Contains(profile.Name) ? $"not logged in (sessionhopper login {profile.Name})"
                : skipped.Contains(profile.Name) && LimitStore.Read(profile.Name, env.Paths) is null ? "unusable"
                : ProfileLimits.Label(finalPolicy.Limits.GetValueOrDefault(profile.Name), finalPolicy.Now);
            var name = profile.Name.Length > 10 ? profile.Name[..10] : profile.Name.PadRight(10);
            say($"  {name} {label}");
        }
        if (last is not null) Emit(last, format);
        return stop.Requested ? Terminator.StoppedExit : AllFullExit;
    }

    internal static string Prefix(string value, int count)
    {
        var boundaries = StringInfo.ParseCombiningCharacters(value);
        return boundaries.Length <= count ? value : value[..boundaries[count]];
    }

    internal static string? ModelArg(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--model" && i + 1 < args.Count) return args[i + 1];
            if (arg.StartsWith("--model=", StringComparison.Ordinal)) return arg[8..];
        }
        return null;
    }

    internal static void Emit(Attempt attempt, Format format, Stream? output = null)
    {
        var text = format switch { Format.Text => attempt.ResultText, Format.Json => attempt.ResultLine, _ => null };
        if (text is null) return;
        (output ?? Console.OpenStandardOutput()).Write(Encoding.UTF8.GetBytes(text + "\n"));
    }

    internal static Attempt RunAttempt(string claude, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env,
        InputFeed stdin, bool passThrough, Terminator stop, string? cwd = null, double? timeout = null,
        Stream? output = null, Stream? error = null)
    {
        if (stop.Requested) return new Attempt { Exit = Terminator.StoppedExit };
        var turn = stdin.Turn;
        IHiddenChild child;
        try { child = stop.Processes.StartHidden(claude, args, env, cwd); }
        catch (HopperException ex) { return new Attempt { Exit = 127, Stderr = $"cannot run {claude}: {ex.Message}" }; }

        using (child)
        {
            stop.Child = child;
            var attempt = new Attempt();
            var errors = new LockedData();
            var standardError = error ?? Console.OpenStandardError();
            var writer = new Thread(() => stdin.Copy(child.Input, turn)) { IsBackground = true };
            var reader = new Thread(() =>
            {
                var buffer = new byte[8192];
                int count;
                while ((count = ReadPipe(child.Error, buffer)) > 0)
                {
                    errors.Append(buffer.AsSpan(0, count), 64 * 1024);
                    try { standardError.Write(buffer, 0, count); }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException) { standardError = Stream.Null; }
                }
            }) { IsBackground = true };

            var gate = new object();
            var finished = false;
            var timedOut = false;
            using var watchdog = new Timer(_ =>
            {
                lock (gate)
                {
                    if (!finished) timedOut = stop.Kill(child);
                }
            }, null, timeout is double seconds ? TimeSpan.FromSeconds(seconds) : System.Threading.Timeout.InfiniteTimeSpan,
                System.Threading.Timeout.InfiniteTimeSpan);
            using var cutWatchdog = new Timer(_ =>
            {
                lock (gate)
                {
                    // A synchronous pipe write cannot deliver EOF while the child refuses to read.
                    if (!finished && writer.IsAlive) stop.Kill(child);
                }
            });
            var cut = false;
            void ReadLine(ReadOnlySpan<byte> bytes)
            {
                if (!bytes.IsEmpty && bytes[^1] == '\r') bytes = bytes[..^1];
                var line = Encoding.UTF8.GetString(bytes);
                attempt.Read(line, FileIO.Now());
                if (!cut && attempt.ResultLine == line &&
                    Classify(attempt, FileIO.Now()) is Failure.Limit or Failure.Credits or Failure.Login)
                {
                    cut = true;
                    stdin.Cut();
                    cutWatchdog.Change(TimeSpan.FromSeconds(1), System.Threading.Timeout.InfiniteTimeSpan);
                }
            }

            writer.Start();
            reader.Start();
            try
            {
                var standardOutput = passThrough ? output ?? Console.OpenStandardOutput() : Stream.Null;
                var buffer = new byte[8192];
                using var pending = new MemoryStream();
                int count;
                while ((count = ReadPipe(child.Output, buffer)) > 0)
                {
                    standardOutput.Write(buffer, 0, count);
                    var start = 0;
                    for (var end = Array.IndexOf(buffer, (byte)'\n', start, count); end >= 0;
                         end = Array.IndexOf(buffer, (byte)'\n', start, count - start))
                    {
                        pending.Write(buffer, start, end - start);
                        ReadLine(pending.GetBuffer().AsSpan(0, (int)pending.Length));
                        pending.SetLength(0);
                        start = end + 1;
                    }
                    pending.Write(buffer, start, count - start);
                }
                if (pending.Length > 0) ReadLine(pending.GetBuffer().AsSpan(0, (int)pending.Length));

                var exit = child.Wait()!.Value;
                lock (gate) attempt.Exit = stop.Requested || timedOut ? Terminator.StoppedExit : exit;
            }
            finally
            {
                lock (gate)
                {
                    finished = true;
                    stop.Kill(child);
                }
                stdin.Cut();
                writer.Join();
                reader.Join();
                stop.Child = null;
            }

            attempt.Stderr = Encoding.UTF8.GetString(errors.Data);
            return attempt;
        }
    }

    private static int ReadPipe(Stream stream, byte[] buffer)
    {
        try { return stream.Read(buffer, 0, buffer.Length); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { return 0; }
    }
}

public sealed class Terminator : IDisposable
{
    internal const int StoppedExit = 143;
    private readonly object gate = new();
    private readonly ITerminalSignals? signals;
    private IHiddenChild? child;
    private bool requested;
    private bool killed;

    internal IProcesses Processes { get; }

    public Terminator(bool handleSignals = true) : this(Os.Processes, handleSignals) { }

    internal Terminator(IProcesses processes, bool handleSignals = true)
    {
        Processes = processes;
        if (!handleSignals) return;
        signals = processes.TakeSignals(Fire);
        // A hidden child has no console group to receive Ctrl-C.
        signals.Waiting = true;
    }

    internal IHiddenChild? Child
    {
        get { lock (gate) return child; }
        set
        {
            lock (gate)
            {
                child = value;
                killed = false;
                if (requested && value is not null) Kill(value);
            }
        }
    }

    internal bool Requested { get { lock (gate) return requested; } }

    internal bool Kill(IHiddenChild expected)
    {
        lock (gate)
        {
            if (!ReferenceEquals(child, expected) || killed || expected.HasExited) return false;
            killed = true;
            expected.Kill();
            return true;
        }
    }

    private void Fire()
    {
        lock (gate)
        {
            requested = true;
            if (child is { } active) Kill(active);
        }
    }

    public void Dispose() => signals?.Dispose();
}

public sealed class InputFeed
{
    private readonly object gate = new();
    private readonly MemoryStream seen = new();
    private bool ended;
    private int cuts;

    public InputFeed(byte[] data)
    {
        seen.Write(data);
        ended = true;
    }

    public InputFeed(Stream source)
    {
        new Thread(() =>
        {
            try
            {
                var buffer = new byte[8192];
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    lock (gate)
                    {
                        seen.Write(buffer, 0, count);
                        Monitor.PulseAll(gate);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            finally
            {
                lock (gate)
                {
                    ended = true;
                    Monitor.PulseAll(gate);
                }
            }
        }) { IsBackground = true }.Start();
    }

    internal int Turn { get { lock (gate) return cuts; } }

    internal void Copy(Stream output, int turn)
    {
        try
        {
            using (output)
            {
                var sent = 0;
                var buffer = new byte[8192];
                while (true)
                {
                    int count;
                    lock (gate)
                    {
                        while (sent == seen.Length && !ended && cuts == turn) Monitor.Wait(gate);
                        if (cuts != turn || sent == seen.Length) break;
                        count = (int)Math.Min(buffer.Length, seen.Length - sent);
                        seen.GetBuffer().AsSpan(sent, count).CopyTo(buffer);
                    }
                    output.Write(buffer, 0, count);
                    output.Flush();
                    sent += count;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    internal void Cut()
    {
        lock (gate)
        {
            cuts++;
            Monitor.PulseAll(gate);
        }
    }
}

internal sealed class LockedData
{
    private readonly object gate = new();
    private readonly MemoryStream buffer = new();

    internal void Append(ReadOnlySpan<byte> data, int cap)
    {
        lock (gate)
            if (buffer.Length < cap) buffer.Write(data[..(int)Math.Min(data.Length, cap - buffer.Length)]);
    }

    internal byte[] Data { get { lock (gate) return buffer.ToArray(); } }
}
