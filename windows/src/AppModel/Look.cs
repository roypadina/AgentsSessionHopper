namespace SessionHopper.App;

/// <summary>What a colour means. The same names as the shared look's <c>PDRole</c>.</summary>
public enum Role { Fix, Turn, Ready, Waiting, Quiet, Done, News }

/// <summary>The pictures the texts come with. The app has one glyph for each; the Mac's symbol stands beside it.</summary>
public enum Symbol
{
    Question,          // questionmark
    Check,             // checkmark
    Exclamation,       // exclamationmark
    Cross,             // xmark
    Pause,             // pause.fill
    Dollar,            // dollarsign
    LimitReset,        // arrow.counterclockwise
    CheckCircle,       // checkmark.circle.fill
    EmptyCircle,       // circle
    WarningTriangle,   // exclamationmark.triangle.fill
    Gear,              // gearshape
    Swap,              // arrow.triangle.swap
    Card,              // creditcard, creditcard.fill
    Sunrise,           // sunrise, sunrise.fill
    Speech,            // text.bubble
    Bell,              // bell, bell.fill
    People,            // person.2
    Terminal,          // terminal
    List,              // list.bullet.rectangle
    Info,              // info.circle
    StopSign,          // xmark.octagon.fill
    FullTray,          // tray.full.fill
    Hourglass,         // hourglass
    Memory,            // memorychip.fill
    PersonWarning,     // person.crop.circle.badge.exclamationmark
    UpCircle,          // arrow.up.circle.fill
    PauseCircle,       // pause.circle.fill
    Person,            // person.fill
    ArrowRight,        // arrow.right
    PersonCheck,       // person.fill.checkmark
    TrayWindow,        // menubar.rectangle
    Lock,              // lock.shield
    QuestionCircle,    // questionmark.circle
}

/// <summary>Where a profile stands. In a card it is a picture and a colour, so the state never rests on colour alone.</summary>
public enum Severity { Unknown, Ok, Near, Full, Paused }

public static class SeverityLook
{
    extension(Severity severity)
    {
        public Symbol Symbol => severity switch
        {
            Severity.Ok => Symbol.Check,
            Severity.Near => Symbol.Exclamation,
            Severity.Full => Symbol.Cross,
            Severity.Paused => Symbol.Pause,
            _ => Symbol.Question,
        };

        public string Spoken => severity switch
        {
            Severity.Ok => "within its limits",
            Severity.Near => "near its limit",
            Severity.Full => "at its limit",
            Severity.Paused => "paused",
            _ => "no usage data yet",
        };

        public Role Role => severity switch
        {
            Severity.Ok => Role.Ready,
            Severity.Near => Role.Turn,
            Severity.Full => Role.Fix,
            _ => Role.Quiet,
        };
    }
}
