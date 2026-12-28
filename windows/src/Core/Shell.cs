using System.Text;
using SessionHopper.Platform;

namespace SessionHopper;

/// <summary>Runs a command nobody sees, with input and a time limit, and gives back what it printed. Its error stream is dropped.</summary>
internal static class Shell
{
    internal sealed record Result(int Status, string Stdout);

    /// <summary>A command the user wrote, in the shell Claude Code would use for it. Never one we put together from values.</summary>
    internal static Result Run(string command, double timeout, byte[]? stdin = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var (exe, args) = Os.Processes.UserShell(command, env ?? HopperEnvironment.Current().Vars);
        return Run(exe, args, timeout, stdin, env);
    }

    /// <summary>Status 127: it could not be started; 124: it took too long, and was ended.</summary>
    internal static Result Run(string exe, IReadOnlyList<string> args, double timeout, byte[]? stdin = null, IReadOnlyDictionary<string, string>? env = null)
    {
        IHiddenChild child;
        try { child = Os.Processes.StartHidden(exe, args, env, null); }
        catch (HopperException) { return new(127, ""); }
        using (child)
        {
            var box = new OutputBox();
            var reader = Background(() => box.Set(Drain(child.Output)));
            // Read as well, or a talkative command stops at a full pipe.
            Background(() => Drain(child.Error));
            Background(() =>
            {
                // The command may end without reading its input.
                try { child.Input.Write(stdin ?? []); child.Input.Close(); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            });
            if (!reader.Join(TimeSpan.FromSeconds(timeout)))
            {
                child.Kill();
                return new(124, "");
            }
            return new(child.Wait()!.Value, Encoding.UTF8.GetString(box.Get()));
        }
    }

    private static Thread Background(ThreadStart body)
    {
        var thread = new Thread(body) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static byte[] Drain(Stream stream)
    {
        var all = new MemoryStream();
        try { stream.CopyTo(all); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        return all.ToArray();
    }

    /// <summary>Looks <paramref name="name"/> up in <paramref name="path"/>; a path stands for itself.</summary>
    internal static string? Which(string name, string? path) => Os.Processes.Which(name, path);
}

internal sealed class OutputBox
{
    private readonly Lock gate = new();
    private byte[] data = [];

    internal void Set(byte[] value) { lock (gate) data = value; }
    internal byte[] Get() { lock (gate) return data; }
}
