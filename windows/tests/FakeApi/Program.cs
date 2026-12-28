using SessionHopper.FakeApi;

// fakeapi [--port <n>] [--log <file>] [--token <token>=<limit|auth>]...
// Prints its address and runs until its input is closed.
var port = 0;
string? log = null;
var tokens = new List<string[]>();
for (var i = 0; i + 1 < args.Length; i += 2)
{
    if (args[i] == "--port") port = int.Parse(args[i + 1]);
    else if (args[i] == "--log") log = args[i + 1];
    else if (args[i] == "--token") tokens.Add(args[i + 1].Split('=', 2));
}
using var server = new Server(port, log);
foreach (var t in tokens) server.PerToken[t[0]] = t[1];
Console.WriteLine(server.Url);
while (Console.ReadLine() != null) { }
return 0;
