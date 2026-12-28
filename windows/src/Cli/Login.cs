using System.Globalization;
using System.Text;
using SessionHopper.Platform;

namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int RunLogin(Profile profile)
    {
        Out($"Logging in {profile.Name}: {Profiles.LoginCommand(profile, env.Tilde)}");
        if (Claude.Locate(env) is not { } claude) return Die("claude not found on PATH");
        var code = Claude.RunInTerminal(claude, ["auth", "login"], Profiles.Environment(profile, env.Vars));
        Claude.Recheck([profile], env);
        return code;
    }

    private int LoginCommand(List<string> a)
    {
        var token = Has("--token", a);
        if (a.FirstOrDefault() is not { } name || HopperConfig.Load(env.Paths).Profile(name) is not { } profile)
            return Die("usage: sessionhopper login <profile> [--token]");
        if (profile.IsGateway) return Die($"{name} runs on an API key: sessionhopper profiles key {name} < keyfile");
        if (!token) return RunLogin(profile);
        var code = TokenLogin(profile);
        Claude.Recheck([profile], env);
        return code;
    }

    private const string TokenPrefix = "sk-ant-oat01-";

    private static string ParseSetupToken(string raw)
    {
        var token = string.Concat(raw.Where(c => !char.IsWhiteSpace(c)));
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
            throw new HopperException($"that does not look like a setup-token ({TokenPrefix}…). Nothing stored.");
        var count = new StringInfo(token).LengthInTextElements;
        if (count < 100)
            throw new HopperException($"the token is only {count} characters: the paste was cut off (a full one is about 108). Nothing stored.");
        if (token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new HopperException("the token has unexpected characters. Nothing stored.");
        return token;
    }

    private static bool SameAccount(ProfileLimits a, ProfileLimits b) =>
        a.FiveHour is { ResetsAt: { } a5 } af && b.FiveHour is { ResetsAt: { } b5 } bf &&
        a.SevenDay is { ResetsAt: { } a7 } aw && b.SevenDay is { ResetsAt: { } b7 } bw &&
        Math.Abs(a5 - b5) < 1 && Math.Abs(a7 - b7) < 1 && af.UsedPercentage == bf.UsedPercentage && aw.UsedPercentage == bw.UsedPercentage;

    private int TokenLogin(Profile profile)
    {
        if (Claude.Locate(env) is not { } claude) return Die("claude not found on PATH");
        var config = HopperConfig.Load(env.Paths);
        var tmp = Path.Combine(Path.GetTempPath(), $"ash-login-{Guid.NewGuid()}");
        Os.Files.MakePrivateFolder(tmp);
        try
        {
            var who = Profiles.Email(profile, env.Home) ?? $"the account for {profile.DisplayName}";
            Out($"=== Profile {profile.DisplayName}: sign in as {who} ===");
            Out($"1. Open the link below in a PRIVATE browser window and sign in as {who}.");
            Out("   (A window already signed in to another account makes a token that works but bills that account.)");
            Out($"2. Copy the token it prints at the end (starts with {TokenPrefix}).");
            var vars = new Dictionary<string, string>(env.Vars, HopperEnvironment.VariableComparer);
            foreach (var key in new[] { "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN",
                "DISABLE_LOGIN_COMMAND", "DISABLE_LOGOUT_COMMAND", "CLAUDE_SECURESTORAGE_CONFIG_DIR" }) vars.Remove(key);
            vars["CLAUDE_CONFIG_DIR"] = tmp;
            var status = Claude.RunInTerminal(claude, ["setup-token"], vars);
            if (status != 0) return Die($"claude setup-token failed (exit {status}). Nothing stored.");

            Out("Paste the token (hidden). It may span several lines; then press Enter on an empty line.");
            var token = ParseSetupToken(ReadPastedToken());
            Out("Checking the token works (one tiny request)...");
            var file = Path.Combine(tmp, "token");
            Gateway.WritePrivate(Encoding.UTF8.GetBytes(token), file);
            var trial = profile with { KeyFile = file };
            var stop = new Terminator();
            var check = UsageRefresh.Run([trial], env, stop);
            if (!check.Ok) return Die($"Claude rejected the token ({string.Join("; ", check.Lines)}). Nothing stored; run this again.");
            Out($"Stored in {Gateway.StoreKey(token, profile, env)}.");

            var others = config.Profiles.FindAll(p => !p.IsGateway && p.Name != profile.Name);
            if (others.Count > 0)
            {
                Out("Checking it is not another profile's account (one tiny request each)...");
                UsageRefresh.Run(others, env, stop);
                if (LimitStore.Read(profile.Name, env.Paths) is { } mine)
                {
                    var twins = others.FindAll(p => LimitStore.Read(p.Name, env.Paths) is { } limits && SameAccount(mine, limits));
                    if (twins.Count > 0)
                    {
                        Say($"WARNING: {profile.DisplayName} has the same usage and reset times as {string.Join(", ", twins.Select(p => p.DisplayName))}: it is probably the SAME Claude account. Sign out in the browser (or use a private window) and run: sessionhopper login {profile.Name} --token");
                        return 2;
                    }
                }
            }
            Out($"OK: {profile.DisplayName} runs on its token.");
            return 0;
        }
        finally
        {
            // On its own first: the folder may still be in use, and the token must not stay behind.
            FileIO.Remove(Path.Combine(tmp, "token"));
            FileIO.Try(() => Directory.Delete(tmp, recursive: true));
        }
    }

    private static string ReadPastedToken()
    {
        if (Terminal.InputIsTerminal) return Terminal.ReadHidden();
        var text = new StringBuilder();
        while (Console.In.ReadLine() is { } line && !string.IsNullOrWhiteSpace(line)) text.Append(line);
        return text.ToString();
    }
}
