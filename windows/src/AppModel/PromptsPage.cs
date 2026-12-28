namespace SessionHopper.App;

/// <summary>The prompts AgentsSessionHopper gives sessions: after a move, and at every start.</summary>
public sealed class PromptsPage : SettingsPage
{
    internal const string Example = "When you need Fable for a subagent and this account's Fable or Opus limit is spent, run the task on another account instead: `sessionhopper delegate --model fable \"<a self-contained task>\"` (add `-- --permission-mode acceptEdits` if it must edit files) and use its answer.";

    internal PromptsPage(AppModel app) : base(app, "Prompts", Symbol.Speech)
    {
        var builtIn = LaunchPlan.DefaultContinuePrompt;
        EditorLine prompt = null!, rules = null!;
        ContinuePrompt = prompt = new("Continue prompt", 126, _ => Outcome.Done)
        {
            NoteText = () => Config.ContinuePrompt is null ? "Built-in" : "Your own",
            Buttons =
            [
                new("Reset to Built-in", "Use the app's own prompt", () => { prompt.Text = builtIn; return app.Update(c => c.ContinuePrompt = null); }),
                new("Save", "Keep your prompt", () =>
                {
                    var text = prompt.Text;
                    return app.Update(c => c.ContinuePrompt = text == builtIn ? null : text);
                }, () => prompt.Text != (Config.ContinuePrompt ?? builtIn)),
            ],
        };
        // Applies as you type. Also stored when it equals Config: that is the last look, and an older text can still be on its way to the file.
        SessionRules = rules = new("Session rules", 90, text => app.Update(c => c.SessionRules = string.IsNullOrWhiteSpace(text) ? null : text))
        {
            Buttons =
            [
                new("Insert Example", "Add an example rule", () => rules.Set(rules.Text.Length == 0 ? Example : rules.Text + "\n" + Example)),
                new("Clear", "Remove your rules", () => rules.Set(""), () => rules.Text.Length > 0),
            ],
        };
        Groups =
        [
            new("Continue Prompt", "Sent when a move cut work off. Placeholders: {reason} why it stopped, {jobs} and {crons} what was running, {from} and {to} profile names. \"[sessionhopper] \" is always put in front.",
                ContinuePrompt),
            new("Session Rules", "Your own instructions, given to every session started or resumed through AgentsSessionHopper. `sessionhopper delegate` hands one self-contained task to another of your accounts that still has that model and prints the answer; it counts against that account's own limits, and a spent account stays spent until its reset.",
                SessionRules),
        ];
        Opened();
    }

    public override IReadOnlyList<SettingGroup> Groups { get; }

    /// <summary>The message a session that was cut off by a move resumes with. Stored with its own Save button.</summary>
    public EditorLine ContinuePrompt { get; }

    /// <summary>The user's own instructions for every session. Stored with every change.</summary>
    public EditorLine SessionRules { get; }

    internal override void Opened()
    {
        ContinuePrompt.Text = Config.ContinuePrompt ?? LaunchPlan.DefaultContinuePrompt;
        SessionRules.Text = Config.SessionRules ?? "";
    }
}
