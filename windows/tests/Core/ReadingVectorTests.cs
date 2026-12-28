using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

public sealed class ReadingVectorTests
{
    public static IEnumerable<object[]> TranscriptCases => Cases("transcripts");
    public static IEnumerable<object[]> HookCases => Cases("hooks");
    public static IEnumerable<object[]> StatusLineCases => Cases("status_line");
    public static IEnumerable<object[]> SnapshotCases => Cases("snapshot");

    [Theory]
    [MemberData(nameof(TranscriptCases))]
    public void TranscriptsMatchSwift(string group, string name)
    {
        using var box = new ReadingSandbox();
        var test = GetCase("transcripts", group, name);
        var expected = test["out"];
        if (group == "dir_name")
        {
            Assert.Equal(Str(test, "out"), Transcripts.DirName(Str(test, "in")));
            return;
        }
        if (group is "list" or "resolve")
        {
            var now = Num(test["now"])!.Value;
            foreach (var file in test["files"]!.AsArray().OfType<JsonObject>())
            {
                var prompt = new JsonObject
                {
                    ["type"] = "user",
                    ["message"] = new JsonObject { ["content"] = Str(file, "prompt") },
                };
                if (FileIO.Bool(file, "sidechain") == true) prompt["isSidechain"] = true;
                var lines = new List<string> { prompt.ToJsonString() };
                if (FileIO.Str(file, "title") is { } title)
                    lines.Add(new JsonObject { ["customTitle"] = title }.ToJsonString());
                var path = box.Write($"projects/{Str(file, "folder")}/{Str(file, "id")}.jsonl", string.Join('\n', lines) + "\n");
                File.SetLastWriteTimeUtc(path, DateTimeOffset.UnixEpoch.AddSeconds(now - Num(file["age"])!.Value).UtcDateTime);
            }
            box.Write("projects/-w-app/notes.txt", "x");
            var live = test["live"]!.AsArray().Select(node => node!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            if (group == "resolve")
            {
                Assert.Equal(FileIO.Str(test, "out"), Transcripts.Resolve(Str(test, "in"), Str(test, "cwd"), box.Projects, live));
                return;
            }
            var actual = new JsonArray();
            foreach (var item in Transcripts.List(Str(test, "cwd"), box.Projects, live, test["limit"]!.GetValue<int>(),
                         test["all_folders"]!.GetValue<bool>()))
            {
                actual.Add(new JsonObject
                {
                    ["id"] = item.Id, ["modified"] = Seconds(item.Modified), ["first_prompt"] = item.FirstPrompt,
                    ["title"] = item.Title, ["cwd"] = item.Cwd,
                });
            }
            Same(expected, actual);
            return;
        }

        var folder = FileIO.Str(test, "folder") ?? "-w-app";
        var relative = $"projects/{folder}/session.jsonl";
        var url = test["lines"] is JsonArray records
            ? box.Write(relative, string.Concat(records.SelectMany(TranscriptLines)))
            : Path.Combine(box.Root, relative);
        if (group == "cwd")
        {
            Assert.Equal(FileIO.Str(test, "out"), Transcripts.Cwd(url));
            return;
        }
        if (group == "prompt_origin")
        {
            var origin = Transcripts.GetPromptOrigin(url, Str(test, "prompt_id"));
            var value = origin == Transcripts.PromptOrigin.TaskNotification ? "taskNotification" : origin?.ToString().ToLowerInvariant();
            Assert.Equal(FileIO.Str(test, "out"), value);
            return;
        }

        Assert.Equal("read", group);
        var turn = Transcripts.LastTurn(url);
        var head = Transcripts.Scan(url);
        var summary = Transcripts.Summarize(url);
        Same(expected, new JsonObject
        {
            ["finished"] = turn.Finished, ["interrupted"] = turn.Interrupted, ["at"] = turn.At,
            ["title"] = Transcripts.Title(url), ["cwd"] = Transcripts.Cwd(url), ["first_prompt"] = head.Prompt,
            ["sidechain"] = head.Sidechain,
            ["summary"] = new JsonObject
            {
                ["name"] = summary.Name, ["about"] = summary.About, ["started"] = Seconds(summary.Started),
                ["last_active"] = Seconds(summary.LastActive), ["recent"] = Strings(summary.Recent),
            },
        });
    }

    [Theory]
    [MemberData(nameof(HookCases))]
    public void HooksMatchSwift(string group, string name)
    {
        var test = GetCase("hooks", group, name);
        if (group == "suggestion_text")
        {
            Assert.Equal(Str(test, "out"), HookHandler.SuggestionText(Decode<Suggestion>(test["suggestion"])!));
            return;
        }
        Assert.Equal("hook", group);
        // Windows follows `/resume` inside Claude Code: a move would go on with the conversation the user has left (windows/PORTING.md).
        if (name == "a resume does not change the conversation") test["steps"]![0]!["files"]!["state/sessions/S.current"] = "T";
        CheckSteps(test, (input, env, installed) => FileIO.JsonObject(HookHandler.Handle(input, env, installed) ?? ""));
    }

    [Theory]
    [MemberData(nameof(StatusLineCases))]
    public void StatusLineMatchesSwift(string group, string name)
    {
        var test = GetCase("status_line", group, name);
        switch (group)
        {
            case "run":
                CheckSteps(test, (input, env, installed) =>
                {
                    // The fixtures contain POSIX shell commands. Exercise equivalent commands on the fallback shell.
                    var vars = env.Vars;
                    if (FileIO.Bool(test, "needs_shell") == true && ReadingSandbox.UsesPowerShell(vars)
                        && vars.GetValueOrDefault("SESSIONHOPPER_USER_STATUSLINE") is { } command)
                    {
                        vars["SESSIONHOPPER_USER_STATUSLINE"] = command switch
                        {
                            "printf 'mine '; cat" => "[Console]::Write('mine ' + [Console]::In.ReadToEnd())",
                            "echo partly; exit 3" => "[Console]::Write(\"partly`n\"); exit 3",
                            _ => throw new InvalidOperationException(command),
                        };
                    }
                    return JsonValue.Create(StatusLineBridge.Run(input, env, installed));
                }, adaptSavedStatusLine: true);
                break;
            case "effective":
                using (var box = new ReadingSandbox())
                {
                    box.PutFiles(test["files"]!.AsObject());
                    var profile = Decode<Profile>(box.Expand(test["profile"]))!;
                    Same(test["out"], StatusLineBridge.EffectiveUserStatusLine(
                        box.Expand(Str(test, "cwd")), profile, box.Env().Paths));
                }
                break;
            case "is_ours":
                Assert.Equal(test["out"]!.GetValue<bool>(), StatusLineBridge.IsOurs(FileIO.Str(test, "command"), Str(test, "kind")));
                break;
            default:
                Assert.Fail($"Unexpected vector group {group}");
                break;
        }
    }

    [Theory]
    [MemberData(nameof(SnapshotCases))]
    public void SnapshotMatchesSwift(string group, string name)
    {
        var test = GetCase("snapshot", group, name);
        switch (group)
        {
            case "questions":
                var snapshot = Decode<HopperSnapshot>(test["snapshot"])!;
                Same(test["worst_live_percent"], JsonValue.Create(snapshot.WorstLivePercent));
                Same(test["needs_attention"], Strings(snapshot.NeedsAttention.Select(session => session.Id)));
                Same(test["on_a"], Strings(snapshot.SessionsOn("a").Select(session => session.Id)));
                Same(test["groups"], new JsonArray([.. snapshot.AttentionGroups.Select(item => new JsonObject
                {
                    ["id"] = item.Id, ["suggestion"] = Encode(item.Suggestion), ["sessions"] = Strings(item.Sessions.Select(session => session.Id)),
                })]));
                break;
            case "suggestion_plan":
                var plan = Suggestion.PlanFor(Decode<Suggestion>(test["old"]), Decode<Suggestion>(test["new"]));
                var actual = plan switch
                {
                    Suggestion.Plan.Keep => new JsonObject { ["do"] = "keep" },
                    Suggestion.Plan.Remove => new JsonObject { ["do"] = "remove" },
                    Suggestion.Plan.Write write => new JsonObject { ["do"] = "write", ["suggestion"] = Encode(write.Suggestion) },
                    _ => throw new InvalidOperationException(),
                };
                Same(test["out"], actual);
                break;
            case "load":
                using (var box = new ReadingSandbox())
                {
                    var since = FileIO.Now();
                    box.PutFiles(test["files"]!.AsObject());
                    var status = HopperSnapshot.Load(box.Env().Paths, box.Home, test["events"]!.GetValue<int>());
                    Same(test["out"], box.Settle(Encode(status), since));
                }
                break;
            default:
                Assert.Fail($"Unexpected vector group {group}");
                break;
        }
    }

    private static void CheckSteps(JsonObject test, Func<byte[], HopperEnvironment, string?, JsonNode?> run,
        bool adaptSavedStatusLine = false)
    {
        using var box = new ReadingSandbox();
        box.PutFiles(test["files"]!.AsObject());
        var needsShell = FileIO.Bool(test, "needs_shell") == true;
        const string saved = "state/profiles/a.statusline.json";
        var adapt = adaptSavedStatusLine && needsShell && test["files"]![saved] is not null
            && ReadingSandbox.UsesPowerShell(box.Env(shell: true).Vars);
        foreach (var step in test["steps"]!.AsArray().OfType<JsonObject>())
        {
            var since = FileIO.Now();
            var vars = step["env"]!.AsObject().ToDictionary(pair => pair.Key, pair => box.Expand(pair.Value!.GetValue<string>()));
            var env = box.Env(vars, shell: needsShell);
            var input = FileIO.Str(step, "raw") ?? box.Expand(step["in"])!.ToJsonString();
            if (adapt)
                box.Write(saved, """{"type":"command","command":"[Console]::Write(\"kept`n\")"}""");
            var answer = run(Encoding.UTF8.GetBytes(input), env, FileIO.Str(step, "installed"));
            if (adapt) box.Write(saved, Str(test["files"]!.AsObject(), saved));
            Same(step["out"], box.Settle(answer, since));
            Same(step["files"], box.StateFiles(since));
        }
    }

    private static IEnumerable<object[]> Cases(string file)
    {
        foreach (var (group, cases) in Load(file))
        {
            if (group == "settings") continue;
            foreach (var test in cases!.AsArray().OfType<JsonObject>())
                yield return [group, Str(test, "name")];
        }
    }

    private static JsonObject GetCase(string file, string group, string name) =>
        Load(file)[group]!.AsArray().OfType<JsonObject>().Single(item => Str(item, "name") == name);

    private static JsonObject Load(string file) =>
        VectorTests.Read(file);

    private static IEnumerable<string> TranscriptLines(JsonNode? node) => node is JsonObject repeated
        ? Enumerable.Repeat(Str(repeated, "repeat") + "\n", repeated["times"]!.GetValue<int>())
        : [node!.GetValue<string>() + "\n"];

    private static string Str(JsonObject node, string name) => node[name]!.GetValue<string>();
    private static double? Num(JsonNode? node) => node?.GetValue<double>();
    private static double? Seconds(DateTimeOffset? value) => (value - DateTimeOffset.UnixEpoch)?.TotalSeconds;
    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(value => JsonValue.Create(value))]);
    internal static T? Decode<T>(JsonNode? node) => node.Deserialize(CoreJson.Compact.TypeInfo<T>());
    internal static JsonNode? Encode<T>(T value) => JsonSerializer.SerializeToNode(value, CoreJson.Compact.TypeInfo<T>());

    private static void Same(JsonNode? expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected?.ToJsonString() ?? "null"}\nActual {actual?.ToJsonString() ?? "null"}");
}

internal sealed class ReadingSandbox : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("hopper-reading-").FullName;
    internal string State => Path.Combine(Root, "state");
    internal string Home => Path.Combine(Root, "home");
    internal string Projects => Path.Combine(Root, "projects");

    internal HopperEnvironment Env(Dictionary<string, string>? extra = null, bool shell = false)
    {
        var vars = new Dictionary<string, string>(HopperEnvironment.VariableComparer);
        if (shell)
        {
            var inherited = Environment.GetEnvironmentVariables();
            foreach (var key in new[] { "PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "COMSPEC", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432" })
                if (inherited[key] is string value) vars[key] = value;
            vars["HOME"] = Home;
            vars["USERPROFILE"] = Home;
            vars["APPDATA"] = Home;
            vars["LOCALAPPDATA"] = Home;
            vars["TMPDIR"] = Root;
            vars["TMP"] = Root;
            vars["TEMP"] = Root;
        }
        if (extra is not null)
            foreach (var (key, value) in extra) vars[key] = value;
        return new HopperEnvironment(Home, State, Path.Combine(Root, "hopper-test"), vars: vars);
    }

    internal static bool UsesPowerShell(IReadOnlyDictionary<string, string> vars)
    {
        if (Os.Processes is not WindowsProcesses) return false;
        var (exe, _) = Os.Processes.UserShell("", vars);
        return Path.GetFileNameWithoutExtension(exe).Equals("powershell", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileNameWithoutExtension(exe).Equals("pwsh", StringComparison.OrdinalIgnoreCase);
    }

    internal string Write(string relative, string text)
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    internal void PutFiles(JsonObject files)
    {
        foreach (var (key, value) in files) Write(key, Expand(value!.GetValue<string>()));
    }

    internal string Expand(string text) => text
        .Replace("@ROOT@", Root.Replace('\\', '/'), StringComparison.Ordinal)
        .Replace("@PID@", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    internal JsonNode? Expand(JsonNode? node) => Transform(node, (_, scalar) => ScalarString(scalar) is { } text
        ? JsonValue.Create(Expand(text)) : scalar.DeepClone());

    internal JsonNode? Settle(JsonNode? root, double since)
    {
        var until = FileIO.Now() + 2;
        return Transform(root, (key, scalar) =>
        {
            if (ScalarString(scalar) is { } text)
            {
                if (key == "ts") return JsonValue.Create("@TS@");
                return JsonValue.Create(text.Replace(Root.Replace('\\', '/'), "@ROOT@", StringComparison.Ordinal)
                    .Replace(Root, "@ROOT@", StringComparison.Ordinal));
            }
            if (scalar.GetValueKind() == JsonValueKind.Number)
            {
                var number = scalar.GetValue<double>();
                if (key == "pid" && number == Environment.ProcessId) return JsonValue.Create("@PID@");
                if (number >= since - 2 && number <= until) return JsonValue.Create("@NOW@");
            }
            return scalar.DeepClone();
        });
    }

    internal JsonNode? StateFiles(double since)
    {
        var files = new JsonObject();
        if (!Directory.Exists(State)) return files;
        foreach (var file in Directory.EnumerateFiles(State, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(file).StartsWith('.')) continue;
            var path = Path.GetRelativePath(Root, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            files[path] = Path.GetExtension(file) == ".jsonl"
                ? new JsonArray([.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(FileIO.JsonObject)])
                : (JsonNode?)FileIO.JsonObject(text) ?? JsonValue.Create(text);
        }
        return Settle(files, since);
    }

    private static string? ScalarString(JsonNode node) =>
        node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    private static JsonNode? Transform(JsonNode? node, Func<string?, JsonNode, JsonNode> scalar, string? key = null) => node switch
    {
        null => null,
        JsonObject obj => new JsonObject(obj.Select(pair => KeyValuePair.Create(pair.Key, Transform(pair.Value, scalar, pair.Key)))),
        JsonArray arr => new JsonArray([.. arr.Select(item => Transform(item, scalar))]),
        _ => scalar(key, node),
    };

    public void Dispose() => TestFolders.Remove(Root);
}
