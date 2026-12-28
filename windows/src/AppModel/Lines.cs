namespace SessionHopper.App;

/// <summary>Something to press. Its words, and whether it can be pressed, change with the state.</summary>
public sealed class Press : Observable
{
    private readonly Func<string> title, tip;
    private readonly Func<bool> enabled;
    private readonly Func<Task<Outcome>> run;

    internal Press(Func<string> title, Func<string> tip, Func<Task<Outcome>> run, Func<bool>? enabled = null, bool filled = false) =>
        (this.title, this.tip, this.run, this.enabled, Filled) = (title, tip, run, enabled ?? (() => true), filled);

    internal Press(string title, string tip, Func<Task<Outcome>> run, Func<bool>? enabled = null, bool filled = false)
        : this(() => title, () => tip, run, enabled, filled) { }

    public string Title => title();
    public string Tip => tip();
    public bool Enabled => enabled();

    /// <summary>The one main button of its place.</summary>
    public bool Filled { get; }

    /// <summary>Why the last press did not work, in a sentence. Null after one that did.</summary>
    public string? Problem { get; private set; }

    /// <summary>Does it. Pressed while it is not <see cref="Enabled"/>, nothing happens.</summary>
    public async Task<Outcome> Run()
    {
        if (!Enabled) return default;
        var outcome = await run();
        Problem = outcome.Problem;
        Ran?.Invoke(outcome);
        Tell();
        return outcome;
    }

    /// <summary>For the line it stands on.</summary>
    internal Action<Outcome>? Ran { get; set; }
}

/// <summary>One item of a menu.</summary>
/// <param name="Run">Null for an item that only opens <paramref name="Items"/>. What fails shows in the place the menu belongs to.</param>
/// <param name="Key">The key to show beside it.</param>
/// <param name="Tip">Why it is off, or what it does, where the title does not say it.</param>
public sealed record MenuEntry(string Title, Action? Run = null, bool Enabled = true, IReadOnlyList<MenuEntry>? Items = null, string? Key = null, string? Tip = null)
{
    public static readonly MenuEntry Separator = new("-");
    public bool IsSeparator => ReferenceEquals(this, Separator);
}

/// <summary>
/// One line of a Settings page: its words, its value and the one call that changes it. The object stays the same as long as the page lives, so a
/// screen can keep its control and only read the values again. Which kind of control it is: the class.
/// </summary>
public abstract class SettingLine : Observable
{
    private readonly Func<string> title;

    private protected SettingLine(Func<string> title) => this.title = title;

    internal Func<string?>? CaptionText { get; init; }
    internal Func<bool>? EnabledWhen { get; init; }

    public string Title => title();

    /// <summary>Smaller text under the title.</summary>
    public string? Caption => CaptionText?.Invoke();
    public bool Enabled => EnabledWhen?.Invoke() ?? true;

    /// <summary>It belongs to the line above and stands a step to the right.</summary>
    public bool Indented { get; init; }

    /// <summary>The name for a screen reader, where the title alone does not say enough.</summary>
    public string Spoken => SpokenText?.Invoke() ?? Title;
    internal Func<string>? SpokenText { get; init; }

    /// <summary>Why the last change did not work, to show at this line. Null after one that did.</summary>
    public string? Problem { get; private protected set; }

    /// <summary>Remembers how a change went, and has the screen read the value again.</summary>
    private protected async Task<Outcome> Keep(Task<Outcome> change)
    {
        var outcome = await change;
        Problem = outcome.Problem;
        Tell();
        return outcome;
    }
}

/// <summary>A switch.</summary>
public sealed class ToggleLine : SettingLine
{
    private readonly Func<bool> on;
    private readonly Func<bool, Task<Outcome>> set;

    internal ToggleLine(Func<string> title, Func<bool> on, Func<bool, Task<Outcome>> set) : base(title) => (this.on, this.set) = (on, set);
    internal ToggleLine(string title, Func<bool> on, Func<bool, Task<Outcome>> set) : this(() => title, on, set) { }

    public bool On => on();
    public Task<Outcome> Set(bool value) => Keep(set(value));
}

/// <summary>A number with two small buttons.</summary>
public sealed class StepperLine : SettingLine
{
    private readonly Func<double> value;
    private readonly Func<double, Task<Outcome>> set;
    private readonly Func<double, string> words;

    internal StepperLine(string title, Func<double> value, Func<double, Task<Outcome>> set, Func<double, string> words, double least, double most, double step = 1)
        : base(() => title) => (this.value, this.set, this.words, Least, Most, Step) = (value, set, words, least, most, step);

    public double Value => value();
    public double Least { get; }
    public double Most { get; }
    public double Step { get; }

    /// <summary>The value as it is shown: "85%", "20 min", "1 h 30 min".</summary>
    public string Text => words(Value);
    public string TextOf(double value) => words(value);
    public Task<Outcome> Set(double value) => Keep(set(Math.Clamp(value, Least, Most)));
}

/// <param name="Divided">A dividing line stands before it.</param>
public sealed record ChoiceOption(int Value, string Text, bool Divided = false);

/// <summary>One of several.</summary>
public sealed class ChoiceLine : SettingLine
{
    private readonly Func<int> value;
    private readonly Func<int, Task<Outcome>> set;

    private readonly Func<IReadOnlyList<ChoiceOption>> options;

    internal ChoiceLine(Func<string> title, Func<IReadOnlyList<ChoiceOption>> options, Func<int> value, Func<int, Task<Outcome>> set)
        : base(title) => (this.options, this.value, this.set) = (options, value, set);
    internal ChoiceLine(Func<string> title, IReadOnlyList<ChoiceOption> options, Func<int> value, Func<int, Task<Outcome>> set) : this(title, () => options, value, set) { }
    internal ChoiceLine(string title, IReadOnlyList<ChoiceOption> options, Func<int> value, Func<int, Task<Outcome>> set) : this(() => title, () => options, value, set) { }

    public IReadOnlyList<ChoiceOption> Options => options();

    /// <summary>All of them stand there to pick from; else a pop-up list.</summary>
    public bool Radio { get; init; }

    /// <summary>A small button beside the list, for example "Preview".</summary>
    public Press? Button { get; init; }

    /// <summary>
    /// The <see cref="ChoiceOption.Value"/> of the picked one, already while it is being stored: a quick second key counts from it. A value
    /// written by hand may be none of them.
    /// </summary>
    public int Value => waiting ?? value();
    private int? waiting;
    private int turns;

    public Task<Outcome> Set(int value)
    {
        return Keep(Store());

        async Task<Outcome> Store()
        {
            var turn = ++turns;
            waiting = value;
            try { return await set(value); }
            finally { if (turn == turns) waiting = null; }
        }
    }

    internal override void Tell() { Button?.Tell(); base.Tell(); }
}

/// <summary>A time of day.</summary>
public sealed class TimeLine : SettingLine
{
    private readonly Func<int> minutes;
    private readonly Func<int, Task<Outcome>> set;

    internal TimeLine(string title, Func<int> minutes, Func<int, Task<Outcome>> set) : base(() => title) => (this.minutes, this.set) = (minutes, set);

    /// <summary>Minutes since midnight.</summary>
    public int Minutes => minutes();
    public Task<Outcome> Set(int minutes) => Keep(set(minutes));
}

/// <param name="Number">1 is Sunday, 7 Saturday.</param>
/// <param name="Short">"Mon", in the user's language.</param>
/// <param name="Name">The whole word, for a screen reader.</param>
public sealed record DayChoice(int Number, string Short, string Name, bool On);

/// <summary>The seven days of the week, each on or off.</summary>
public sealed class DaysLine : SettingLine
{
    private readonly Func<IReadOnlyList<DayChoice>> days;
    private readonly Func<int, bool, Task<Outcome>> set;

    internal DaysLine(string title, Func<IReadOnlyList<DayChoice>> days, Func<int, bool, Task<Outcome>> set) : base(() => title) => (this.days, this.set) = (days, set);

    public IReadOnlyList<DayChoice> Days => days();
    public Task<Outcome> Set(int day, bool on) => Keep(set(day, on));
}

/// <summary>One line of text to type.</summary>
public sealed class FieldLine : SettingLine
{
    private readonly Func<string> hint;
    private readonly Func<string, Task<Outcome>> typed;
    private readonly Func<Task<Outcome>>? submit;

    internal FieldLine(string title, Func<string> hint, Func<string, Task<Outcome>> typed, Func<Task<Outcome>>? submit = null)
        : base(() => title) => (this.hint, this.typed, this.submit) = (hint, typed, submit);

    /// <summary>What is in the field. For a secret only what was typed and not stored yet.</summary>
    public string Text { get; internal set; } = "";

    /// <summary>Grey text in the empty field.</summary>
    public string Hint => hint();
    public bool Secret { get; init; }
    public Press? Button { get; init; }

    /// <summary>For every change of the text. Where the page saves while typing, it says why this text is not saved.</summary>
    public Task<Outcome> Set(string text)
    {
        Text = text;
        return Keep(typed(text));
    }

    /// <summary>Return was pressed.</summary>
    public Task<Outcome> Submit() => submit is null ? Outcome.Done : Keep(submit());
    internal override void Tell() { Button?.Tell(); base.Tell(); }
}

/// <summary>Several lines of text to type, in a typewriter font, with buttons under it.</summary>
public sealed class EditorLine : SettingLine
{
    private readonly Func<string, Task<Outcome>> typed;

    internal EditorLine(string title, double height, Func<string, Task<Outcome>> typed) : base(() => title) => (Height, this.typed) = (height, typed);

    /// <summary>The title is for a screen reader only.</summary>
    public string Text { get; internal set; } = "";
    public double Height { get; }

    /// <summary>A word at the left of the buttons, or null.</summary>
    public string? Note => NoteText?.Invoke();
    internal Func<string?>? NoteText { get; init; }
    public IReadOnlyList<Press> Buttons { get; internal set; } = [];

    public Task<Outcome> Set(string text)
    {
        Text = text;
        return Keep(typed(text));
    }

    internal override void Tell() { foreach (var b in Buttons) b.Tell(); base.Tell(); }
}

/// <summary>A title and, at the right or under it, a text.</summary>
public sealed class InfoLine : SettingLine
{
    private readonly Func<string> text;

    internal InfoLine(Func<string> title, Func<string> text) : base(title) => this.text = text;
    internal InfoLine(string title, Func<string> text) : this(() => title, text) { }

    /// <summary>May have several lines.</summary>
    public string Text => text();

    /// <summary>The text is a warning.</summary>
    public bool Warning => WarningWhen?.Invoke() ?? false;
    internal Func<bool>? WarningWhen { get; init; }
}

/// <summary>A title and buttons. A press that fails shows at the line as <see cref="SettingLine.Problem"/>.</summary>
public sealed class ButtonsLine : SettingLine
{
    internal ButtonsLine(string title, params IReadOnlyList<Press> buttons) : base(() => title)
    {
        Buttons = buttons;
        foreach (var b in buttons) b.Ran = outcome => { Problem = outcome.Problem; Tell(); };
    }

    public IReadOnlyList<Press> Buttons { get; }

    /// <summary>What the last press did, before the buttons, or null.</summary>
    public string? Note { get; internal set; }
    internal override void Tell() { foreach (var b in Buttons) b.Tell(); base.Tell(); }
}

/// <summary>A command to copy.</summary>
public sealed class CopyLine : SettingLine
{
    private readonly Func<string> text;

    internal CopyLine(Func<string> text, Func<string, Task<Outcome>> copy) : base(text) =>
        (this.text, Copy) = (text, new Press("Copy", "Copy the command", () => copy(text())));

    public string Text => text();
    public Press Copy { get; }
    internal override void Tell() { Copy.Tell(); base.Tell(); }
}

/// <summary>A title and several boxes to tick, each with its own words and its own <see cref="SettingLine.Problem"/>.</summary>
public sealed class ChecksLine : SettingLine
{
    internal ChecksLine(string title, params IReadOnlyList<ToggleLine> boxes) : base(() => title) => Boxes = boxes;

    /// <summary>The last ones stand under each other down the page.</summary>
    public IReadOnlyList<ToggleLine> Boxes { get; }
    internal override void Tell() { foreach (var b in Boxes) b.Tell(); base.Tell(); }
}

/// <summary>
/// Lines that belong together. <see cref="Lines"/> has those that show now, in order: when they are other objects than before, build the group
/// anew; else only read the values again.
/// </summary>
public sealed class SettingGroup
{
    private readonly Func<string?> title, caption;
    private readonly Func<IEnumerable<SettingLine>> lines;

    internal SettingGroup(Func<string?> title, Func<string?> caption, Func<IEnumerable<SettingLine>> lines) => (this.title, this.caption, this.lines) = (title, caption, lines);
    internal SettingGroup(string? title, Func<string?> caption, Func<IEnumerable<SettingLine>> lines) : this(() => title, caption, lines) { }
    internal SettingGroup(string? title, string? caption, Func<IEnumerable<SettingLine>> lines) : this(title, () => caption, lines) { }
    internal SettingGroup(string? title, string? caption, params SettingLine[] lines) : this(title, caption, () => lines) { }

    /// <summary>Null: the group has no title and does not show in the sidebar.</summary>
    public string? Title => title();

    /// <summary>Text under the title. <c>`code`</c> stands between back quotes.</summary>
    public string? Caption => caption();
    public IReadOnlyList<SettingLine> Lines => [.. lines()];
}

/// <summary>Keeps the lines of a profile as long as the page lives.</summary>
internal sealed class PerProfile<T>(Func<string, T> make)
{
    private readonly Dictionary<string, T> made = new(StringComparer.Ordinal);

    internal T this[string name] => made.TryGetValue(name, out var line) ? line : made[name] = make(name);
}
