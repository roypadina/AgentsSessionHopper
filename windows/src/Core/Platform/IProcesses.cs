namespace SessionHopper.Platform;

/// <summary>A process, as far as this user may see it. <paramref name="Command"/> is the command line, or the program's path when it is hidden.</summary>
internal readonly record struct ProcessFact(int Pid, int Parent, string Command);

internal interface IProcesses
{
    /// <summary>
    /// Starts a program that takes over this terminal (Swift: <c>Spawn.run</c>).
    /// <paramref name="supervised"/>: a <c>claude</c> we may have to end. On Windows it gets its own process group, because only then
    /// can Ctrl-Break reach it without reaching the user's shell, and a job of its own, so it never outlives us. What it started may.
    /// Not supervised (pass-through, sign-in): the same group, so Ctrl-C reaches it directly.
    /// Throws <see cref="HopperException"/> "cannot start …".
    /// </summary>
    ITerminalChild StartInTerminal(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, bool supervised);

    /// <summary>
    /// Starts a program nobody sees, with its three streams as pipes. It and everything it starts end when we end or call
    /// <see cref="IHiddenChild.Kill"/>. Throws <see cref="HopperException"/>.
    /// </summary>
    IHiddenChild StartHidden(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, string? folder);

    /// <summary>
    /// Starts a helper that must outlive us and whoever started us: no terminal, no shared handles, no job, own group. Errors are ignored.
    /// </summary>
    void StartDetached(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env);

    /// <summary>
    /// <paramref name="started"/>: what <see cref="StartTime"/> said when the id was written down. Windows gives ids out again
    /// quickly, so an id alone proves little. Null (an older record): the id has to do.
    /// </summary>
    bool IsAlive(int pid, long? started = null);

    /// <summary>When the process started, in the system's own units: only good for comparing. Null: gone or hidden.</summary>
    long? StartTime(int pid);

    /// <summary>The same in seconds since 1970, to compare with what others wrote down.</summary>
    double? StartedAt(int pid);

    /// <summary>Every process this user can see.</summary>
    IReadOnlyList<ProcessFact> All();

    /// <summary>The id of the process that started us. It may be gone, and its id somebody else's.</summary>
    int Parent { get; }

    /// <summary>Tells whether the process that started us still runs. Holds on to it, so a reused id cannot fool it.</summary>
    Func<bool> WatchParent();

    /// <summary>Seconds this computer was awake since it started. Sleep does not count.</summary>
    double Uptime();

    /// <summary>Private memory in bytes, of <paramref name="pid"/> or of this process.</summary>
    ulong? Footprint(int? pid = null);

    /// <summary>
    /// The program <paramref name="name"/> stands for: a path as it is, a bare name looked up in <paramref name="path"/>. On Windows a
    /// npm <c>.cmd</c> is followed to the <c>.exe</c> behind it, a file for which <paramref name="skip"/> says true is passed over, and
    /// the current folder is never searched.
    /// </summary>
    string? Which(string name, string? path, Func<string, bool>? skip = null);

    /// <summary>
    /// How the user's own commands are run (their status line, on-switch, on-wake): the shell Claude Code itself would use. On Windows
    /// that is Git Bash when it is installed, else PowerShell; elsewhere <c>/bin/sh</c>.
    /// </summary>
    (string Exe, string[] Args) UserShell(string command, IReadOnlyDictionary<string, string> env);

    /// <summary>
    /// Takes over what the terminal sends to this process, until disposed. <paramref name="ending"/> runs once when we are asked to end
    /// (window closed, sign-out, SIGTERM, SIGHUP, and Ctrl-C while <see cref="ITerminalSignals.Waiting"/>), on another thread. It must not wait for the
    /// caller's own thread. The caller then leaves with an exit code of its choice: a child stopped by Ctrl-C may well say 0. After a closed window
    /// Windows ends us 4.9 seconds later at the latest, or as soon as the main thread returns; until then nothing new can be started. Disposing waits
    /// for an <paramref name="ending"/> that still runs.
    /// </summary>
    ITerminalSignals TakeSignals(Action ending);

    ITerminal Terminal { get; }
}

internal interface ITerminalSignals : IDisposable
{
    /// <summary>
    /// False (the start): Ctrl-C belongs to the child. In raw mode it is a key and we never see it; when it does come as an event it is
    /// passed to <see cref="Child"/> as an end request, since its own group does not get it. True: nothing runs in this terminal, Ctrl-C (on Windows
    /// Ctrl-Break too) is a request to us and runs <c>ending</c>. A second one ends us at once.
    /// </summary>
    bool Waiting { get; set; }

    /// <summary>What made us end was Ctrl-C while <see cref="Waiting"/>, not a closed window or a signal.</summary>
    bool Interrupted { get; }

    ITerminalChild? Child { get; set; }
}

internal interface ITerminalChild
{
    int Pid { get; }
    long? StartTime { get; }

    /// <summary>
    /// The exit code, or null while it runs. 128 + n when a signal ended it, or when we ended it by force. Once it is over the terminal
    /// is as it was before the start.
    /// </summary>
    int? Reap(bool block);

    /// <summary>
    /// Asks it to end, as SIGTERM does. Claude Code then runs its SessionEnd hooks, ends its commands and gives the terminal back. On Windows one that
    /// cannot be asked (no console, or not supervised) is killed.
    /// </summary>
    void Terminate();

    /// <summary>Ends it at once. On Windows a supervised one with everything it started, its commands too, and a helper one of its hooks had detached.</summary>
    void Kill();
}

internal interface IHiddenChild : IDisposable
{
    int Pid { get; }
    Stream Input { get; }
    Stream Output { get; }
    Stream Error { get; }
    bool HasExited { get; }

    /// <summary>Waits; the exit code, 128 + n for a signal, or null when <paramref name="timeout"/> passed.</summary>
    int? Wait(TimeSpan? timeout = null);

    /// <summary>
    /// Asks it to end, as SIGTERM does; on Windows with Ctrl-Break, which takes a short run of our own program to send. When that is not possible its input is closed. One
    /// that does not end has to be killed by the caller.
    /// </summary>
    void Terminate();

    void Kill();
}

internal interface ITerminal
{
    /// <summary>Standard input is a real terminal.</summary>
    bool InputIsTerminal { get; }
    bool ErrorIsTerminal { get; }
    bool OutputIsTerminal { get; }

    /// <summary>Writes to the error stream, a terminal: <paramref name="coloured"/>, or <paramref name="plain"/> where it would print the codes as text.</summary>
    void WriteError(string coloured, string plain);

    /// <summary>One line. Null: with <paramref name="block"/> the input has ended, without it none is ready. "q": without it, the input has ended.</summary>
    string? ReadLine(bool block);

    /// <summary>Reads until the end mark (Ctrl-Z Enter, or Ctrl-D) or an empty line without showing it. The terminal is as before afterwards, also after Ctrl-C.</summary>
    string ReadHidden();
}
