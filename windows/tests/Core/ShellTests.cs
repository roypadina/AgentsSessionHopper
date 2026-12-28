using System.Diagnostics;
using System.Text;

namespace SessionHopper.Tests;

/// <summary>
/// Swift has no tests of its own for <c>Shell</c>. These run on both systems: with <c>/bin/sh</c>, or on Windows with what
/// <c>UserShell</c> finds. The commands are written so that Git Bash and PowerShell both know them.
/// </summary>
public class ShellTests
{
    private static readonly double Long = 30;

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void OutputAndExitCode()
    {
        Assert.Equal(new(0, "שלום\n"), Normal(Shell.Run("echo שלום", Long)));
        Assert.Equal(3, Shell.Run("exit 3", Long).Status);
    }

    private static Shell.Result Normal(Shell.Result r) => r with { Stdout = r.Stdout.Replace("\r\n", "\n") };

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void WhatIsNotThereIs127() => Assert.Equal(new(127, ""), Shell.Run(Path.Combine(Path.GetTempPath(), "no-such-program"), [], Long));

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void TooLongIs124AndDoesNotWait()
    {
        var clock = Stopwatch.StartNew();
        Assert.Equal(new(124, ""), Shell.Run("sleep 20", 1.5));
        Assert.True(clock.Elapsed.TotalSeconds < 10);
    }

    /// <summary>More than any pipe holds, in both directions: whoever does not read at the same time as it writes stands still here.</summary>
    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void MuchInputAndOutputAtOnce()
    {
        var bash = Os();
        Assert.SkipWhen(bash == null, "no cat without a Unix shell");
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 400_000).Select(i => $"{i}\n")));
        var r = Shell.Run(bash!, ["-c", "cat; head -c 3000000 /dev/zero >&2"], Long, input);
        Assert.Equal(0, r.Status);
        Assert.Equal(Encoding.UTF8.GetString(input), r.Stdout);

        static string? Os()
        {
            var (exe, args) = Platform.Os.Processes.UserShell("", HopperEnvironment.Current().Vars);
            return args[0] == "-c" ? exe : null;
        }
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void InputThatNobodyReadsIsNoError() => Assert.Equal(0, Shell.Run("exit 0", Long, new byte[5_000_000]).Status);

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void OnlyTheGivenVariables()
    {
        var env = new Dictionary<string, string>(HopperEnvironment.Current().Vars, HopperEnvironment.VariableComparer) { ["ASH_TEST_WORD"] = "a \"b\" $c" };
        var command = Platform.Os.Processes.UserShell("", env).Args[0] == "-c" ? "printf '%s' \"$ASH_TEST_WORD\"" : "[Console]::Write($env:ASH_TEST_WORD)";
        Assert.Equal("a \"b\" $c", Shell.Run(command, Long, env: env).Stdout);
    }
}
