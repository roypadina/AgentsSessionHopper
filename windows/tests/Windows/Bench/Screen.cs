using System.Text;

namespace SessionHopper.Tests.Bench;

/// <summary>
/// What a terminal of this size would show, as plain text. Colours, titles and mouse modes are passed over.
/// shortcut: every character is one cell wide; count two for wide ones when a test needs Chinese or emoji in columns.
/// </summary>
internal sealed class Screen(int cols, int rows)
{
    private readonly char[][] grid = [.. Enumerable.Range(0, rows).Select(_ => Blank(cols))];
    private readonly StringBuilder seen = new();
    private readonly StringBuilder sequence = new();
    private int x, y, savedX, savedY;
    private State state;

    private enum State { Text, Escape, Csi, String, StringEscape, Skip }

    private static char[] Blank(int n) => [.. Enumerable.Repeat(' ', n)];

    /// <summary>The screen now, a line per row.</summary>
    public string Text => string.Join('\n', grid.Select(r => new string(r).TrimEnd())).TrimEnd();

    /// <summary>Everything that was ever printed, in the order it came. For things that may have been painted over since.</summary>
    public string Seen => seen.ToString();

    /// <summary>What a program asked the terminal; the answer has to be typed back.</summary>
    public Action<string>? Reply { get; set; }

    public void Write(string s)
    {
        foreach (var c in s) Next(c);
    }

    private void Next(char c)
    {
        switch (state)
        {
            case State.Escape:
                state = State.Text;
                sequence.Clear();
                switch (c)
                {
                    case '[': state = State.Csi; break;
                    case ']' or 'P' or '_' or '^' or 'X': state = State.String; break;
                    case '(' or ')' or '#' or ' ': state = State.Skip; break;
                    case '7': (savedX, savedY) = (x, y); break;
                    case '8': (x, y) = (savedX, savedY); break;
                    case 'M': if (y == 0) Scroll(-1); else y--; break;
                    case 'c': Clear(0, rows * cols); (x, y) = (0, 0); break;
                }
                return;
            case State.Skip: state = State.Text; return;
            case State.Csi:
                if (c is < '@' or > '~') { sequence.Append(c); return; }
                state = State.Text;
                Control(sequence.ToString(), c);
                return;
            case State.String:
                if (c == '\a') state = State.Text;
                else if (c == '\u001b') state = State.StringEscape;
                return;
            case State.StringEscape: state = c == '\\' ? State.Text : State.String; return;
        }
        switch (c)
        {
            case '\u001b': state = State.Escape; break;
            case '\r': x = 0; break;
            case '\n': Down(); seen.Append('\n'); break;
            case '\b': x = Math.Max(0, x - 1); break;
            case '\t': x = Math.Min(cols - 1, (x / 8 + 1) * 8); seen.Append(' '); break;
            case < ' ' or '\u007f': break;
            default:
                if (x >= cols) { x = 0; Down(); }
                grid[y][x++] = c;
                seen.Append(c);
                break;
        }
    }

    private void Control(string body, char end)
    {
        if (body.Length > 0 && body[0] is '?' or '>' or '<' or '=')
        {
            if (body == "?1049") Clear(0, rows * cols);
            return;
        }
        var n = body.Split(';').Select(p => int.TryParse(p, out var v) ? v : 0).ToArray();
        var one = Math.Max(1, n[0]);
        int row = Math.Min(y, rows - 1), here = row * cols + Math.Min(x, cols - 1);
        // A move to another place separates words, or the text of two columns would run together.
        if (end is 'A' or 'B' or 'C' or 'D' or 'G' or 'H' or 'f' or 'd' && seen.Length > 0 && seen[^1] is not (' ' or '\n')) seen.Append(' ');
        switch (end)
        {
            case 'A': y = Math.Max(0, y - one); break;
            case 'B': y = Math.Min(rows - 1, y + one); break;
            case 'C': x = Math.Min(cols - 1, x + one); break;
            case 'D': x = Math.Max(0, x - one); break;
            case 'E': (x, y) = (0, Math.Min(rows - 1, y + one)); break;
            case 'F': (x, y) = (0, Math.Max(0, y - one)); break;
            case 'G': x = Math.Min(cols, one) - 1; break;
            case 'd': y = Math.Min(rows, one) - 1; break;
            case 'H' or 'f': (x, y) = (Math.Min(cols, Math.Max(1, n.Length > 1 ? n[1] : 1)) - 1, Math.Min(rows, one) - 1); break;
            case 'J': if (n[0] == 0) Clear(here, rows * cols); else if (n[0] == 1) Clear(0, here + 1); else Clear(0, rows * cols); break;
            case 'K': Clear(n[0] == 0 ? here : row * cols, n[0] == 1 ? here + 1 : (row + 1) * cols); break;
            case 'X': Clear(here, Math.Min(here + one, (row + 1) * cols)); break;
            case 'S': Scroll(one); break;
            case 'T': Scroll(-one); break;
            case 'c': Reply?.Invoke("\u001b[?62;22c"); break;
            case 'n' when n[0] == 6: Reply?.Invoke($"\u001b[{y + 1};{Math.Min(x, cols - 1) + 1}R"); break;
        }
    }

    private void Clear(int from, int to)
    {
        for (var i = from; i < to; i++) grid[i / cols][i % cols] = ' ';
    }

    private void Down()
    {
        if (y == rows - 1) Scroll(1);
        else y++;
    }

    private void Scroll(int n)
    {
        for (; n > 0; n--) { Array.Copy(grid, 1, grid, 0, rows - 1); grid[rows - 1] = Blank(cols); }
        for (; n < 0; n++) { Array.Copy(grid, 0, grid, 1, rows - 1); grid[0] = Blank(cols); }
    }
}
