using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using static SessionHopper.Platform.WindowsProcessNative;

namespace SessionHopper.Platform;

/// <summary>
/// The settings of the console before a child gets it. Claude Code puts them back when it ends by itself; ended by force it leaves a terminal
/// that shows no typing and sends codes for every mouse move.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class ConsoleState
{
    // Leave the alternate screen (7: that also moves the cursor to where it was last saved, so save it first), mouse, focus, paste,
    // held-back drawing, keyboard modes of two kinds, cursor and keypad keys, scroll area, wrapping, cursor shape and visibility, link, colours.
    private const string Reset = "\e7\e[?1049l\e[?1000l\e[?1002l\e[?1003l\e[?1005l\e[?1006l\e[?1004l\e[?2004l\e[?2026l\e[<u\e[>4m\e[?1l\e>\e7\e[r\e8\e[?7h\e[0 q\e[?25h\e]8;;\e\\\e[0m\r\n";

    private static readonly int[] Streams = [STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE];

    // Null for a stream that is redirected or not there: it is left alone.
    private readonly uint?[] modes = [.. Streams.Select(s => Mode(GetStdHandle(s)))];
    private readonly uint inputPage = GetConsoleCP(), outputPage = GetConsoleOutputCP();

    internal static uint? Mode(nint handle) => GetConsoleMode(handle, out var mode) ? mode : null;

    /// <summary>
    /// Puts everything back. A child that left the keyboard in another mode did not get to clean up, however it ended, so the screen is
    /// reset too. A call that fails here means the console itself is gone, and with it what there was to repair.
    /// </summary>
    internal void Restore(bool forced)
    {
        if (forced || (modes[0] is { } input && Mode(GetStdHandle(STD_INPUT_HANDLE)) != input))
        {
            for (var i = 1; i < Streams.Length; i++)
            {
                if (modes[i] == null) continue;
                var screen = GetStdHandle(Streams[i]);
                // An old console does not know the codes and would print them.
                if (SetConsoleMode(screen, modes[i]!.Value | ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING)) Write(screen, Reset);
                break;
            }
        }
        for (var i = 0; i < Streams.Length; i++) if (modes[i] is { } mode) SetConsoleMode(GetStdHandle(Streams[i]), mode);
        if (inputPage != 0 && GetConsoleCP() != inputPage) SetConsoleCP(inputPage);
        if (outputPage != 0 && GetConsoleOutputCP() != outputPage) SetConsoleOutputCP(outputPage);
    }

    internal static void Write(nint screen, string text)
    {
        fixed (char* p = text)
            for (var done = 0; done < text.Length;)
            {
                if (!WriteConsoleW(screen, p + done, text.Length - done, out var written, 0) || written <= 0) return;
                done += written;
            }
    }
}

/// <summary>
/// Reads keys itself instead of asking the console for a line: such a request would still be pending when the next <c>claude</c> starts, and take
/// its first line. It also needs no change of the console's settings, so there is nothing to put back after Ctrl-C.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsTerminal : ITerminal
{
    private readonly StringBuilder typed = new();
    private readonly List<byte> piped = [];

    private static nint Input => GetStdHandle(STD_INPUT_HANDLE);

    public bool InputIsTerminal => ConsoleState.Mode(Input) != null;
    public bool OutputIsTerminal => ConsoleState.Mode(GetStdHandle(STD_OUTPUT_HANDLE)) != null;
    public bool ErrorIsTerminal => ConsoleState.Mode(GetStdHandle(STD_ERROR_HANDLE)) != null;

    /// <summary>Only while we write: the setting stays with the window, and the classic console starts without it.</summary>
    public void WriteError(string coloured, string plain)
    {
        var screen = GetStdHandle(STD_ERROR_HANDLE);
        if (ConsoleState.Mode(screen) is not { } mode || !SetConsoleMode(screen, mode | ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING))
        {
            Console.Error.Write(plain);
            return;
        }
        Console.Error.Write(coloured);
        SetConsoleMode(screen, mode);
    }

    /// <summary>At the end of the input: null when it may block, and "q" when it may not, because null says "nothing yet" there (Swift: <c>LaunchMenu.readLine</c>).</summary>
    public string? ReadLine(bool block)
    {
        if (!InputIsTerminal) return PipedLine(block);
        if (Key(block, echo: true) is not { } end) return null;
        var line = typed.ToString();
        typed.Clear();
        return end == Enter ? line : block ? null : "q";
    }

    /// <summary>Every line until the end mark or an empty line, put together: a terminal wraps a pasted token over several lines.</summary>
    public string ReadHidden()
    {
        var text = new StringBuilder();
        if (!InputIsTerminal)
        {
            while (PipedLine(block: true) is { } line && !string.IsNullOrWhiteSpace(line)) text.Append(line);
            return text.ToString();
        }
        while (true)
        {
            var end = Key(block: true, echo: false);
            var line = typed.ToString();
            typed.Clear();
            text.Append(line);
            if (end != Enter || string.IsNullOrWhiteSpace(line)) break;
        }
        Echo("\r\n");
        return text.ToString();
    }

    private const char Enter = '\r', CtrlD = '\u0004', CtrlZ = '\u001a';

    /// <summary>
    /// Takes keys into <see cref="typed"/> until one that ends the line, and says which. Null: none yet, or the console is gone, which counts
    /// as the end when we may block.
    /// </summary>
    private char? Key(bool block, bool echo)
    {
        INPUT_RECORD record;
        while (true)
        {
            if (!block && (!GetNumberOfConsoleInputEvents(Input, out var waiting) || waiting == 0)) return null;
            if (!ReadConsoleInputW(Input, &record, 1, out var read) || read == 0) return block ? CtrlD : null;
            // A character typed as Alt and a number, and some pasted ones, come when Alt is let go.
            const ushort key = 1, alt = 0x12;
            if (record.EventType != key || record.UnicodeChar == 0 || (record.bKeyDown == 0 && record.wVirtualKeyCode != alt)) continue;
            for (var i = 0; i < Math.Max(record.wRepeatCount, (ushort)1); i++)
            {
                switch (record.UnicodeChar)
                {
                    case '\r' or '\n':
                        // Ctrl-Z counts at the start of a line, once Enter follows, as everywhere on Windows.
                        if (typed.Length > 0 && typed[0] == CtrlZ) { typed.Clear(); return CtrlZ; }
                        if (echo) Echo("\r\n");
                        return Enter;
                    case CtrlD: return CtrlD;
                    case '\b' or '\u007f' when typed.Length > 0:
                        typed.Length -= typed.Length > 1 && char.IsLowSurrogate(typed[^1]) ? 2 : 1;
                        if (echo) Echo("\b \b");
                        break;
                    case CtrlZ or >= ' ' and not '\u007f':
                        typed.Append(record.UnicodeChar);
                        if (echo && record.UnicodeChar != CtrlZ) Echo(record.UnicodeChar.ToString());
                        break;
                }
            }
        }
    }

    private static void Echo(string text)
    {
        foreach (var stream in new[] { STD_ERROR_HANDLE, STD_OUTPUT_HANDLE })
        {
            var screen = GetStdHandle(stream);
            if (ConsoleState.Mode(screen) == null) continue;
            ConsoleState.Write(screen, text);
            return;
        }
    }

    /// <summary>One byte at a time: what is behind the line belongs to whoever reads next.</summary>
    private string? PipedLine(bool block)
    {
        while (true)
        {
            // Fails for a file, which always has an answer, and for a pipe that was closed, where reading says so.
            if (!block && PeekNamedPipe(Input, 0, 0, 0, out var available, 0) && available == 0) return null;
            byte b;
            var ended = !ReadFile(Input, &b, 1, out var read, 0) || read == 0;
            if (ended && piped.Count == 0) return block ? null : "q";
            if (!ended && b != '\n') { piped.Add(b); continue; }
            var line = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(piped)).TrimEnd('\r');
            piped.Clear();
            return line;
        }
    }
}
