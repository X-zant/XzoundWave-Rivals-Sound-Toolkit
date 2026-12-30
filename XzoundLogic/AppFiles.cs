using System.IO;
using System.Reflection;

namespace MRAudioKit;

/// <summary>
/// Keeps the program able to read its own libraries for as long as it runs.
///
/// The release is one file, and the runtime opens that file again, by the path it was
/// started from, each time a library is needed for the first time. Renamed, moved or
/// taken away in between, whatever was needed next fails with "Could not load file or
/// assembly", naming a library that was never missing. So on Windows the file is held
/// open, which refuses a rename or a delete, and every library is loaded at the start,
/// after which the file is not needed again.
/// </summary>
public static class AppFiles
{
    private static FileStream _held;
    private static readonly object Gate = new();
    private static Task<List<string>> _loading;

    /// <summary>The file this was started from.</summary>
    public static string ProgramPath => Environment.ProcessPath ?? "";

    /// <summary>Hold the program's file and load its libraries in the background. For a host that stays open.</summary>
    public static void Secure()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { _held ??= new FileStream(ProgramPath, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch { /* a file that cannot be held can still be read, which is what the loading below finds out */ }
        _ = Loading();
    }

    /// <summary>Let go of the file again, for the check that takes it away.</summary>
    internal static void Release() { _held?.Dispose(); _held = null; }

    /// <summary>The libraries that could not be loaded, each with why. Waits for the loading to finish.</summary>
    public static List<string> Missing() => Loading().GetAwaiter().GetResult();

    /// <summary>How many libraries of its own the program has loaded.</summary>
    public static int Loaded { get; private set; }

    private static Task<List<string>> Loading()
    {
        lock (Gate) return _loading ??= Task.Run(LoadAll);
    }

    private static List<string> LoadAll()
    {
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var next = new Queue<Assembly>();
        foreach (var root in new[] { Assembly.GetEntryAssembly(), typeof(AppFiles).Assembly })
            if (root is not null && seen.Add(root.GetName().Name)) next.Enqueue(root);
        while (next.TryDequeue(out var from))
        {
            Loaded++;
            foreach (var name in from.GetReferencedAssemblies())
            {
                if (!seen.Add(name.Name)) continue;
                try
                {
                    var found = Assembly.Load(name);
                    // The runtime's own come from its folder and are not this file's to lose.
                    if (IsOurs(found)) next.Enqueue(found);
                }
                catch (Exception ex) { missing.Add($"{name.Name}: {ex.Message}"); }
            }
        }
        return missing;
    }

    private static readonly string RuntimeDir = Path.GetDirectoryName(PathOf(typeof(object).Assembly)) ?? "";

    private static bool IsOurs(Assembly a) =>
        PathOf(a) is not { Length: > 0 } at || RuntimeDir.Length == 0 ||
        !at.StartsWith(RuntimeDir, StringComparison.OrdinalIgnoreCase);

    // Empty for a library inside the single file, which is the answer wanted here.
#pragma warning disable IL3000
    private static string PathOf(Assembly a) => a.Location;
#pragma warning restore IL3000

    /// <summary>Whether an error is one of the program's own libraries failing to load, at any depth.</summary>
    public static bool IsLibraryFailure(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is FileNotFoundException { FileName: { } a } && a.Contains(", Version=") ||
                e is FileLoadException { FileName: { } b } && b.Contains(", Version="))
                return true;
        return false;
    }

    /// <summary>What to do about it, in a sentence.</summary>
    public static string LibraryAdvice =>
        (File.Exists(ProgramPath)
            ? "XzoundWave could not read part of its own file. "
            : "XzoundWave was moved, renamed or removed while it was open. ") +
        "Close it, put it in a normal folder on this PC (not OneDrive, not inside a zip) and start it again. " +
        "If it still happens, download it again and check that antivirus is not blocking it.";
}

/// <summary>The errors of this run, for the diagnostics: the status line shows one and the next message replaces it.</summary>
public static class Trouble
{
    private const int Keep = 20;
    private static readonly Queue<string> Entries = new();

    /// <summary>Remember an error and give back what to tell the reader.</summary>
    public static string Of(Exception ex)
    {
        Note(ex.ToString());
        return AppFiles.IsLibraryFailure(ex) ? $"{AppFiles.LibraryAdvice} ({ex.Message})" : ex.Message;
    }

    public static void Note(string what)
    {
        lock (Entries)
        {
            Entries.Enqueue($"{DateTime.Now:HH:mm:ss}  {what}");
            while (Entries.Count > Keep) Entries.Dequeue();
        }
    }

    public static List<string> Recent() { lock (Entries) return [.. Entries]; }
}
