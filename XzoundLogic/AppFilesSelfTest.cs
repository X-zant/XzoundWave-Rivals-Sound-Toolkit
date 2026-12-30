using System.IO;

namespace MRAudioKit;

/// <summary>
/// --appfilestest: a rename of the running program is refused while it is held, and once its
/// libraries are loaded the game still loads after the file has gone from where it was.
/// Needs the published single file; a build folder has its libraries beside it.
/// </summary>
public static class AppFilesSelfTest
{
    public static int Run()
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("Windows only"); return 0; }
        var failures = 0;
        void Check(string what, bool ok, string detail = "")
        {
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")}  {what}{(detail.Length > 0 ? "   " + detail : "")}");
            if (!ok) failures++;
        }

        var at = AppFiles.ProgramPath;
        var away = at + ".moved";
        bool Move(string from, string to)
        {
            try { File.Move(from, to); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        AppFiles.Secure();
        var refused = !Move(at, away);
        if (!refused) File.Move(away, at);
        Check("a rename while it is open is refused", refused);

        var missing = AppFiles.Missing();
        Check("every library loads", missing.Count == 0, $"{AppFiles.Loaded} in {clock.ElapsedMilliseconds} ms {string.Join("; ", missing)}");

        AppFiles.Release();
        var moved = Move(at, away);
        Check("let go of, it can be renamed", moved);
        try
        {
            var settings = Settings.Load();
            settings.AutoDetect();
            var session = new GameSession();
            session.Mount(settings, _ => { });
            Check("the game loads with the file gone", session.Characters.Count > 0, $"{session.Characters.Count} characters");
        }
        catch (Exception ex) { Check("the game loads with the file gone", false, Trouble.Of(ex)); }
        finally { if (moved) File.Move(away, at); }

        var asked = Trouble.Of(new FileNotFoundException("x", "UE4Config, Version=0.7.2.97, Culture=neutral"));
        Check("a library failure says what to do", asked.StartsWith(AppFiles.LibraryAdvice, StringComparison.Ordinal));
        Check("a missing game file does not", !AppFiles.IsLibraryFailure(new FileNotFoundException("x", @"C:\game\a.pak")));

        Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
        return failures == 0 ? 0 : 1;
    }
}
