using SessionHopper.Tests.Bench;

// The test program is also every small program its tests need: `… bench <mode>`.
if (args is ["bench", var mode, .. var rest]) return Helper.Run(mode, rest);
if (args is ["world", .. var more]) return World.Run(more);

// Started over ssh or by another tool, Ctrl-C may be switched off for us, and every program we start would inherit that.
if (OperatingSystem.IsWindows()) Win32.SetConsoleCtrlHandler(null, false);
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
return Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(args, SessionHopper.Tests.SelfRegisteredExtensions.AddSelfRegisteredExtensions).GetAwaiter().GetResult();
