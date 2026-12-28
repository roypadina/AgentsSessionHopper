using System.Text;

namespace SessionHopper.Tests.Bench;

/// <summary>
/// <c>… world</c>: a test folder with two profiles and the fake API, for trying the program by hand in a real terminal window. It writes
/// <c>go.cmd</c>, which gives a Command Prompt the safe variables and nothing of the user's: <c>cmd /d /k "…\go.cmd"</c>, then
/// <c>sessionhopper</c>. It stays until a file <c>stop</c> is put into the folder, 40 minutes at most, then ends everything and removes it.
/// </summary>
internal static class World
{
    internal static int Run(string[] more)
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var (_, vars) = Engine.Settings(t, TestFolder.Claude ?? throw new InvalidOperationException("no claude.exe"),
            [.. more.Select(m => m.Split('=', 2)).Select(p => (p[0], p[1]))]);
        SafeEnvironment.Check(vars);
        vars["PATH"] = Path.GetDirectoryName(Engine.Built) + ";" + vars["PATH"];
        var text = new StringBuilder("@echo off\r\nchcp 65001 >nul\r\n");
        // What the user's own terminal may carry.
        text.Append("for /f \"delims==\" %%v in ('set CLAUDE 2^>nul ^& set ANTHROPIC 2^>nul ^& set SESSIONHOPPER 2^>nul') do set \"%%v=\"\r\n");
        foreach (var (name, value) in vars) text.Append($"set \"{name}={value.Replace("%", "%%")}\"\r\n");
        text.Append($"cd /d \"{t.Work}\"\r\ntitle ASH TEST\r\nprompt ASH-TEST$G\r\n");
        File.WriteAllText(t["go.cmd"], text.ToString(), new UTF8Encoding(false));
        Console.WriteLine(t.Root);
        for (var end = Environment.TickCount64 + 40 * 60_000; Environment.TickCount64 < end && !File.Exists(t["stop"]);) Thread.Sleep(200);
        return 0;
    }
}
