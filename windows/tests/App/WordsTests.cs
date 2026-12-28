using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace SessionHopper.App.Tests;

/// <summary>
/// Every word of the screens against the Mac app's own source: a text either stands there, character for character (with its values left open),
/// or it is on the list of those that are Windows' own. On the Mac only, because <see cref="Words"/> says "PC" on a PC.
/// </summary>
public sealed class WordsTests
{
    /// <summary>What the Mac app says otherwise or not at all. A text that is no longer needed here fails the test too.</summary>
    private static readonly string[] WindowsOwn =
    [
        // The number is in the icon, not beside it.
        "Usage in the icon",
        "\"In use\" means a session runs on it now. The icon has room for one number: the profiles one by one are in its tip, for each profile in use or the ones you choose. Give a profile a short label in Profiles to choose its name there.",
        // Windows' settings, windows and keys.
        "Allow in Startup Apps…", "Open Windows Settings", "Close this window (Enter)", "Close and check the login (Enter)", "Add the profile (Enter)",
        "Make the profile's folder (Enter)", "Save the name (Enter)", "Open it in the browser", "Open the issues on GitHub",
        // No update check, usage data, bug reports and shared MCP logins in this app.
        "AgentsSessionHopper makes no network requests of its own (besides ntfy alerts and API-key spend you turn on) and never reads your Claude login. Usage comes from what Claude Code shows its own status line; a profile not seen for 6 hours (or every profile, on Refresh) is checked with one tiny `claude -p` on Haiku, a small request on that account; opt-in warm-up sends the same.",
        "Alerts can also go to your phone through ntfy (ntfy.sh or your own server): the only requests the app sends by itself besides API-key spend, and only while a topic is set. Clear the topic to turn ntfy off. Press Return to store the token in the Keychain.",
        "Never reads your Claude login; it keeps only secrets you give it.",
        "Makes no network requests of its own (besides ntfy alerts and API-key spend, if you turn them on). Usage comes from Claude Code's status line, or a tiny `claude -p` refresh (one small request on that account; opt-in warm-up sends the same).",
        "It never reads your Claude login and makes no network requests of its own (besides ntfy alerts and API-key spend you turn on) (a usage refresh or opt-in warm-up runs `claude`). Use it only with accounts that are yours.",
        // The wrapper instead of an alias, a program instead of a link.
        "Run sessionhopper instead of claude, or let Setup make claude start it. Near a limit you are asked whether to continue on another profile. Nothing moves until you confirm.",
        "Windows keeps new icons behind the arrow in the taskbar: drag it out to keep it in sight. Open AgentsSessionHopper again from the Start menu to get Settings.",
        "Every new terminal then starts AgentsSessionHopper when you type `claude`. Only sessions started this way can move; restart open ones once. Without it, start sessions with `sessionhopper`.",
        "Turn on", "Turn off", "Make these changes", "Put everything back as it was", "Looking at your terminals…",
        "JetBrains and other tools (optional)",
        "Tools that ask for a Claude binary path get a program that behaves like `claude` but is supervised. For the VS Code side panel, set the extension's Claude Process Wrapper to the sessionhopper command.",
        "Make the file", "Make the program at this path", "Copy the path",
        "With \"claude in every terminal\" on, new terminals know `sessionhopper` by its name. Without it, use the whole path, as below; in PowerShell put `&` in front.",
        "claude in every terminal", "Open Setup…", "Turn it on or off in the setup window",
        "Start sessions with `sessionhopper` instead of `claude`. To make every interactive `claude` a supervised session, turn it on in setup, which first shows what it changes. The app changes your PATH and your shells' files only when you click Turn on there, and Turn off puts everything back.",
        "An IDE",
        "For an IDE that asks for a Claude binary path, use this path. The file is made when you turn on `claude` in every terminal, or with Make the file in setup. Subcommands, -p and --version still go straight to claude.",
    ];

    [Fact]
    public async Task TestEveryTextIsTheMacs()
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(), "the words for the computer are Windows' own there");
        using var w = Samples.World();
        var s = w.App.Settings;
        await s.General.TrayUsage.Set((int)TrayMode.Chosen);
        await s.General.ShowSpend.Set(true);
        await s.HandOff.WeeklyHold.Set(true);
        await ((ToggleLine)s.HandOff.Groups[4].Lines[0]).Set(true);
        var texts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in s.Pages) Collect(page, texts);
        await s.Warmup.Mode.Set(1);
        await s.Warmup.Delivery.Set(1);
        Collect(s.Warmup, texts);
        foreach (var kind in Enum.GetValues<ProfileKind>())
        {
            var add = s.Profiles.Add();
            await add.Kind.Set((int)kind);
            Collect(add, texts);
        }
        object[] others = [w.App.Panel, w.App.Setup, w.App.Welcome, w.App.About, s.Profiles.Rename("work"), w.App.Popups];
        foreach (var o in others) Collect(o, texts);
        foreach (var kind in Enum.GetValues<AlertKind>()) Collect(Samples.Popup(kind), texts);
        void Menu(IEnumerable<MenuEntry> items) { foreach (var i in items) { texts.Add(i.Title); texts.Add(i.Tip ?? ""); Menu(i.Items ?? []); } }
        Menu(w.App.Tray.Menu());
        Menu(w.App.Panel.SessionsMenu("work"));
        Menu(s.Profiles.LoginMenu("work"));
        Menu(s.Profiles.RowMenu("work", () => { }, () => { }));

        Collect(Samples.Group(7), texts);
        var made = s.Profiles.Add();
        await made.Name.Set("client");
        await made.Buttons[1].Run();
        Collect(made, texts);
        // What shows only for a moment.
        var job = s.Warmup.Groups[2].Lines.OfType<CloudJobLine>().First();
        await job.Buttons[0].Run();
        Collect(job, texts);
        w.Outside.HoldWork = true;
        _ = job.Buttons[0].Run();
        _ = w.App.Panel.Refresh.Run();
        _ = s.Profiles.CheckLogins.Run();
        texts.UnionWith([job.Text!, w.App.Panel.Refresh.Tip, s.Profiles.CheckLogins.Title]);
        w.Outside.Release();

        var mac = Literals();
        // What is not a text of the app: names and paths of the sample, numbers, engine texts, units.
        bool Known(string t) => t.Length < 2 || mac.Any(m => m.Letters * 3 >= t.Length && m.Pattern.IsMatch(t));
        var missing = texts.Where(t => !Known(t) && !WindowsOwn.Contains(t) && !IsData(t)).Order(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "Not in the Mac app:\n" + string.Join("\n", missing));
        Assert.True(texts.Count > 300, $"only {texts.Count} texts were found");
        Assert.Equal([], WindowsOwn.Except(texts));
    }

    /// <summary>Names of the sample, and words that come from the engine or are made of a stored value.</summary>
    private static readonly HashSet<string> Data = ["personal", "Personal", "work", "spare", "openrouter", HopperInfo.Disclaimer, .. Enum.GetNames<AlertStyle>(), .. Enum.GetValues<AlertKind>().Select(k => k.Label)];

    private static bool IsData(string t) => Data.Contains(t) || t.Contains("~/", StringComparison.Ordinal) || t.Contains(@"C:\", StringComparison.Ordinal)
        || Regex.IsMatch(t, @"\A[\d:.,%$ ]+(min|h)?\z") || t.Contains("example.com", StringComparison.Ordinal)
        || t.Contains("hopper-app-", StringComparison.Ordinal) || t.StartsWith("reset at", StringComparison.Ordinal)
        // "3. spare", and "work (88%)", "work · 5h 88%" with the values of the sample.
        || Regex.IsMatch(t, @"\A(\d\. )?(Personal|work|spare|openrouter)( \([^)]*%?\)| · .*%.*)?( · .*)?\z");

    /// <summary>All texts an object shows, with those of the objects in it.</summary>
    private static void Collect(object? o, HashSet<string> texts, int depth = 0)
    {
        switch (o)
        {
            case null or Delegate: return;
            case string text:
                texts.Add(text);
                return;
            case System.Collections.IEnumerable list:
                foreach (var item in list) Collect(item, texts, depth);
                return;
        }
        var type = o.GetType();
        if (depth > 6 || type.IsEnum || (type.IsPrimitive) || type == typeof(decimal)) return;
        if (type.IsValueType && type.FullName!.StartsWith("System.ValueTuple", StringComparison.Ordinal))
        {
            foreach (var field in type.GetFields()) Collect(field.GetValue(o), texts, depth + 1);
            return;
        }
        if (type.Namespace != "SessionHopper.App" || o is LogPage.Row or DayChoice) return;
        // Ids, stored values, what the user typed, and texts put together from parts that the other tests look at.
        string[] skip = ["Word", "Key", "Name", "Kind", "Id", "Text", "State", "Spoken", "SpokenValue", "CloseName", "CountsTip", "Next", "Detail"];
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0))
        {
            if (skip.Contains(property.Name) && o is not (WelcomeModel or WelcomeRow or SetupModel or SetupStep or AboutModel or ChoiceOption or InfoLine)) continue;
            Collect(property.GetValue(o), texts, depth + 1);
        }
    }

    /// <summary>Every text in the Mac app's source, as a pattern in which its values are open.</summary>
    private static List<(Regex Pattern, int Letters)> Literals()
    {
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "swift"), "*.swift"))
        {
            var source = File.ReadAllText(file);
            for (var i = 0; i < source.Length; i++)
            {
                if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '/') { while (i < source.Length && source[i] != '\n') i++; continue; }
                if (source[i] == '"') Read(source, ref i, patterns);
            }
        }
        // One that is little more than its values ("\(a) (\(b))") would match anything.
        return [.. patterns.Select(p => (new Regex($@"\A{p}\z", RegexOptions.Singleline | RegexOptions.CultureInvariant), Regex.Replace(p, @"\.\*|\\", "").Length))];
    }

    /// <summary>Reads the text that starts at <paramref name="i"/> and leaves it at the closing quote. Texts inside a value are texts of their own.</summary>
    private static void Read(string source, ref int i, HashSet<string> patterns)
    {
        var pattern = new StringBuilder();
        for (i++; i < source.Length && source[i] != '"'; i++)
        {
            if (source[i] != '\\') { pattern.Append(Regex.Escape(source[i].ToString())); continue; }
            i++;
            if (source[i] != '(') { pattern.Append(source[i] == 'n' ? "\n" : Regex.Escape(source[i].ToString())); continue; }
            var depth = 1;
            for (i++; depth > 0; i++)
            {
                if (source[i] == '"') Read(source, ref i, patterns);
                else if (source[i] == '(') depth++;
                else if (source[i] == ')') depth--;
            }
            i--;
            pattern.Append(".*");
        }
        patterns.Add(pattern.ToString());
    }
}
