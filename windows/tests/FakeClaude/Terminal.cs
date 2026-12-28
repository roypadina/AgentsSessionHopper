using System.Runtime.InteropServices;

namespace SessionHopper.FakeClaude;

/// <summary>
/// The console as Claude Code uses it on Windows: raw mode, so Ctrl-C is a key. A graceful end gives the old modes back, a hard kill does not.
/// </summary>
internal sealed class Terminal : IDisposable
{
    [DllImport("kernel32")] private static extern nint GetStdHandle(int which);
    [DllImport("kernel32")] private static extern bool GetConsoleMode(nint h, out uint mode);
    [DllImport("kernel32")] private static extern bool SetConsoleMode(nint h, uint mode);

    private static readonly nint input = GetStdHandle(-10), output = GetStdHandle(-11);
    private readonly uint inputMode, outputMode;

    public Terminal(Action quit)
    {
        GetConsoleMode(input, out inputMode);
        GetConsoleMode(output, out outputMode);
        SetConsoleMode(input, 0x208);
        SetConsoleMode(output, outputMode | 5);
        var keys = Console.OpenStandardInput();
        new Thread(() =>
        {
            var last = DateTime.MinValue;
            var b = new byte[256];
            while (keys.Read(b) is var n and > 0)
                foreach (var key in b.AsSpan(0, n))
                {
                    if (key != 3) continue;
                    if (DateTime.UtcNow - last < TimeSpan.FromSeconds(1)) quit();
                    last = DateTime.UtcNow;
                }
        }) { IsBackground = true }.Start();
    }

    public void Dispose()
    {
        SetConsoleMode(input, inputMode);
        SetConsoleMode(output, outputMode);
    }
}
