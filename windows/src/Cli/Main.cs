using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SessionHopper.Platform;

namespace SessionHopper.Cli;

internal sealed partial class CommandLine(HopperEnvironment env)
{
    private static ITerminal Terminal => Os.Processes.Terminal;
    private readonly bool colour = Terminal.ErrorIsTerminal && string.IsNullOrEmpty(env.Vars.GetValueOrDefault("NO_COLOR"));
    private bool warnedStaleBin;

    private void Say(string text)
    {
        var plain = $"[sessionhopper] {text}\n";
        if (colour) Terminal.WriteError($"\u001b[2m[sessionhopper]\u001b[0m {text}\n", plain);
        else Console.Error.Write(plain);
    }
    private static int Die(string text) => throw new HopperException(text);
    private static void Out(string text) => Console.Out.Write(text + "\n");

    // Hooks and the status line do not start Claude.
    private void WarnStaleClaudeBin()
    {
        if (warnedStaleBin || env.StaleClaudeBin is not { } bad) return;
        warnedStaleBin = true;
        Say($"SESSIONHOPPER_CLAUDE_BIN={bad} is missing — using the normal claude; unset it or restart the app that set it");
    }

    private static string? Take(string flag, List<string> args)
    {
        var i = args.IndexOf(flag);
        if (i < 0 || i + 1 == args.Count) return null;
        var value = args[i + 1];
        args.RemoveRange(i, 2);
        return value;
    }

    private static bool Has(string flag, List<string> args) => args.Remove(flag);

    private static string Pop(List<string> args)
    {
        var first = args[0];
        args.RemoveAt(0);
        return first;
    }

    private static byte[] ReadStdin()
    {
        using var input = Console.OpenStandardInput();
        using var data = new MemoryStream();
        input.CopyTo(data);
        return data.ToArray();
    }

    private static string StdinText() => Encoding.UTF8.GetString(ReadStdin());
    private static string ReadSecret() => Terminal.InputIsTerminal ? Terminal.ReadHidden() : StdinText();
    private static string[] SplitNames(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private static int? Int(string? text) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
    private static double? Number(string text) =>
        double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string Pct(double? value) => value is { } v
        ? FormattableString.Invariant($"{Math.Round(v, MidpointRounding.AwayFromZero):0}%") : "-";

    private static string Ago(double time, double now)
    {
        var minutes = (long)((now - time) / 60);
        return minutes < 90 ? $"{minutes}m ago" : minutes < 48 * 60 ? $"{minutes / 60}h ago" : $"{minutes / 1440}d ago";
    }

    private static string Pad(string text, int width) => text + new string(' ', Math.Max(0, width - new StringInfo(text).LengthInTextElements));
    private static string Prefix(string text, int count)
    {
        var info = new StringInfo(text);
        return info.LengthInTextElements > count ? info.SubstringByTextElements(0, count) : text;
    }

    private static string OnOff(bool value) => value ? "on" : "off";

    private static JsonNode Json<T>(T value) => JsonSerializer.SerializeToNode(value, CoreJson.Compact.TypeInfo<T>())!;

    private static void OutJson<T>(T value, bool pretty = true)
    {
        try
        {
            var sorted = FileIO.Sorted(value is JsonNode node ? node : Json(value));
            var text = pretty ? PrettyJson(sorted) : sorted;
            Out(JsonUnicodeEscape().Replace(text, match =>
            {
                // Leave literal backslashes, control characters, and unpaired surrogates encoded.
                if (!match.Groups["first"].Success) return match.Value;
                var first = (char)int.Parse(match.Groups["first"].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (match.Groups["second"].Success)
                {
                    var second = (char)int.Parse(match.Groups["second"].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    return $"{first}{second}";
                }
                return first >= '\u00a0' && !char.IsSurrogate(first) ? first.ToString() : match.Value;
            }));
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            Out("");
        }
    }

    // Foundation puts a space before the colon and prints empty collections on separate lines.
    private static string PrettyJson(string sorted)
    {
        var indented = JsonNode.Parse(sorted)!.ToJsonString(CoreJson.Pretty.Options);
        var spaced = JsonPropertyLine().Replace(indented, "$1 : ");
        return EmptyJsonCollection().Replace(spaced, match =>
        {
            var indent = match.Groups[1].Value;
            var prefix = match.Groups[2].Value;
            var pair = match.Groups[3].Value;
            return $"{indent}{prefix}{pair[0]}\n\n{indent}{pair[1]}";
        });
    }

    [GeneratedRegex("""(?m)^( *"(?:[^"\\]|\\.)*"): """)]
    private static partial Regex JsonPropertyLine();

    [GeneratedRegex("""(?m)^( *)(.*?)(\{\}|\[\])(?=,?$)""")]
    private static partial Regex EmptyJsonCollection();

    [GeneratedRegex("""\\\\|\\u(?<first>[dD][89a-bA-B][0-9a-fA-F]{2})\\u(?<second>[dD][c-fC-F][0-9a-fA-F]{2})|\\u(?<first>[0-9a-fA-F]{4})""")]
    private static partial Regex JsonUnicodeEscape();

    internal int Run(string[] args, string invokedAs)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var name = Path.GetFileName(invokedAs);
            if (Os.Processes is WindowsProcesses && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = Path.GetFileNameWithoutExtension(name);
            var all = args.ToList();
            if (HopperEnvironment.VariableComparer.Equals(name, "claude")
                || name.EndsWith("-shim", Os.Processes is WindowsProcesses ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return ShimCommand(all);
            // The wrapper takes an absolute path as its first argument.
            if (args.FirstOrDefault() is { } first && Path.IsPathFullyQualified(first) && PanelWrapper.IsWrapperCall(args))
                return PanelWrapper.Run(env, args, Say);
            if (all.Count == 0) return Launch(all);
            var a = all.Skip(1).ToList();
            return all[0] switch
            {
                "shim" => ShimCommand(a),
                "run" => RunCommand(a),
                "hook" => HookCommand(a),
                "statusline" => StatusLineCommand(a),
                "status" => StatusCommand(a),
                "refresh" => RefreshCommand(a),
                "sessions" => SessionsCommand(a),
                "switch" => SwitchCommand(a),
                "hold" => HoldCommand(a),
                "guard" => GuardCommand(a),
                "profiles" => ProfilesCommand(a),
                "login" => LoginCommand(a),
                "mcp" => Die(CliWords.McpUnavailable),
                "alerts" => AlertsCommand(a),
                "delegate" => DelegateCommand(a),
                "plugins" => PluginsCommand(a),
                "config" => ConfigCommand(a),
                "shell" => ShellCommand(a),
                "plugin" => PluginCommand(a),
                "log" => LogCommand(a),
                "doctor" => DoctorCommand(),
                "warmup" => WarmupCommand(a),
                "install-hooks" => HooksCommand(a, install: true),
                "uninstall-hooks" => HooksCommand(a, install: false),
                // For the uninstaller: what of ours outside our own folders would point to a program that is gone.
                "__uninstall" => RemoveTraces(),
                "help" or "--help" => HelpCommand(),
                "version" or "--version" or "-v" => VersionCommand(),
                _ => Launch(all),
            };
        }
        catch (Exception e) when (FileIO.IsFileError(e))
        {
            Say(e.Message);
            return 1;
        }
    }

    private static int VersionCommand()
    {
        Out($"sessionhopper {HopperInfo.Version}");
        return 0;
    }
}
