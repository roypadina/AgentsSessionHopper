using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace SessionHopper.Platform;

/// <summary>
/// We ship one file, and .NET opens it again by its path for each library in it that is needed for the first time. An update replaces that file
/// while sessions run, and turning the shell setup off removes the name they were started by: a session would then fail hours later, as it ends or
/// at a limit. So everything is taken into memory first; it costs a hook one millisecond.
/// </summary>
internal static class OwnCode
{
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "A library that was trimmed away is one that is never needed.")]
    internal static void Load()
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        var open = new Stack<Assembly>();
        if (Assembly.GetEntryAssembly() is { } program) open.Push(program);
        while (open.TryPop(out var assembly))
            foreach (var name in assembly.GetReferencedAssemblies())
                if (known.Add(name.Name ?? ""))
                    try { open.Push(Assembly.Load(name)); }
                    catch (Exception e) when (e is IOException or BadImageFormatException) { }
    }
}
