using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SessionHopper.Tests.Bench;

/// <summary>A program in a console window of its own that nobody sees. The bench is its keyboard and its screen.</summary>
internal sealed class PseudoConsole : IDisposable
{
    private readonly object gate = new();
    private readonly Screen screen;
    private readonly FileStream keys;
    private readonly Thread reader;
    private nint pty;

    public NativeProcess Program { get; }

    public PseudoConsole(TestFolder t, string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string> env, string? folder = null, short cols = 150, short rows = 40)
    {
        screen = new Screen(cols, rows);
        var (inRead, inWrite) = Win32.Pipe(null);
        var (outRead, outWrite) = Win32.Pipe(null);
        pty = Win32.PseudoConsoleOf(cols, rows, inRead, outWrite);
        keys = new FileStream(new SafeFileHandle(inWrite, true), FileAccess.Write, 0);
        screen.Reply = s => { try { Send(s); } catch (IOException) { } };
        var output = new FileStream(new SafeFileHandle(outRead, true), FileAccess.Read, 0);
        reader = new Thread(() => Read(output)) { IsBackground = true };
        reader.Start();
        try { Program = Win32.Start(exe, args, env, folder ?? t.Work, pty: pty, job: t.Job); }
        catch { CloseWindow(); throw; }
        finally { Win32.CloseHandle(inRead); Win32.CloseHandle(outWrite); }
        t.Owns(this);
    }

    private void Read(FileStream output)
    {
        using var _ = output;
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[65536];
        var chars = new char[65536];
        while (true)
        {
            int n;
            try { n = output.Read(bytes); } catch (IOException) { return; }
            if (n == 0) return;
            var c = decoder.GetChars(bytes, 0, n, chars, 0);
            lock (gate) screen.Write(new string(chars, 0, c));
        }
    }

    /// <summary>What the window shows now.</summary>
    public string Text { get { lock (gate) return screen.Text; } }

    /// <summary>Everything it ever showed.</summary>
    public string Seen { get { lock (gate) return screen.Seen; } }

    /// <summary>Keys, as a terminal sends them: <c>\u0003</c> is Ctrl-C.</summary>
    public void Send(string text) => keys.Write(Encoding.UTF8.GetBytes(text));

    /// <summary>A line and Enter. Apart, or a program that watches for pasted text takes the Enter as part of it.</summary>
    public void Type(string text)
    {
        Send(text);
        // A busy computer shows it late, and only then the program has taken it.
        for (var end = Environment.TickCount64 + 2000; Environment.TickCount64 < end && !Text.Contains(text[^Math.Min(8, text.Length)..], StringComparison.Ordinal);) Thread.Sleep(20);
        Thread.Sleep(400);
        Send("\r");
    }

    /// <summary>Closes the window, as with its X: Windows tells every program in it and ends those that stay.</summary>
    public void CloseWindow()
    {
        var p = Interlocked.Exchange(ref pty, 0);
        // Older Windows waits in this call until the programs are gone.
        if (p != 0) new Thread(() => Win32.ClosePseudoConsole(p)) { IsBackground = true }.Start();
    }

    public void Dispose()
    {
        CloseWindow();
        reader.Join(3000);
        keys.Dispose();
        Program?.Dispose();
    }
}
