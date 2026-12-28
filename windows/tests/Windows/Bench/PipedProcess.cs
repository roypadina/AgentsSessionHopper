using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SessionHopper.Tests.Bench;

/// <summary>A program without a window, its three streams as pipes. Output and error are read at the same time, or a full one would stop it.</summary>
internal sealed class PipedProcess : IDisposable
{
    private readonly FileStream input;
    private readonly Thread[] readers;
    private readonly List<string> output = [], error = [];

    public NativeProcess Process { get; }

    /// <summary>Called for every line of the output, on the thread that reads it.</summary>
    public PipedProcess(string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string> env, string folder, nint job, uint flags = Win32.NoWindow,
                        Action<string>? onOutput = null, Action<string>? onError = null)
    {
        var (inRead, inWrite) = Win32.Pipe(true);
        var (outRead, outWrite) = Win32.Pipe(false);
        var (errRead, errWrite) = Win32.Pipe(false);
        input = new FileStream(new SafeFileHandle(inWrite, true), FileAccess.Write, 0);
        try { Process = Win32.Start(exe, args, env, folder, flags, job: job, streams: (inRead, outWrite, errWrite)); }
        finally { foreach (var h in new[] { inRead, outWrite, errWrite }) Win32.CloseHandle(h); }
        readers = [Reader(outRead, output, onOutput), Reader(errRead, error, onError)];
    }

    private static Thread Reader(nint handle, List<string> lines, Action<string>? each)
    {
        var t = new Thread(() =>
        {
            using var r = new StreamReader(new FileStream(new SafeFileHandle(handle, true), FileAccess.Read, 0), new UTF8Encoding(false));
            try
            {
                while (r.ReadLine() is { } line)
                {
                    lock (lines) lines.Add(line);
                    each?.Invoke(line);
                }
            }
            catch (IOException) { }
        }) { IsBackground = true };
        t.Start();
        return t;
    }

    public string[] Output { get { lock (output) return [.. output]; } }
    public string[] Error { get { lock (error) return [.. error]; } }

    /// <summary>False when the program no longer reads.</summary>
    public bool Send(string line)
    {
        try { input.Write(Encoding.UTF8.GetBytes(line + "\n")); return true; }
        catch (IOException) { return false; }
    }

    public void CloseInput() => input.Dispose();

    /// <summary>Waits until both streams have ended. A child that inherited them keeps them open, so there is a limit.</summary>
    public bool Drained(int ms = 5000) => readers.All(r => r.Join(ms));

    public void Dispose()
    {
        input.Dispose();
        Process.Dispose();
    }
}
