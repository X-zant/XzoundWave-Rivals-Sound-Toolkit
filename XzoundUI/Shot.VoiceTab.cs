using System.IO;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace MRAudioKit.UI;

public static partial class Shot
{
    /// <summary>
    /// XzoundWave --shot-voicetab &lt;dir&gt; &lt;audio&gt;: the voice-lines window in use. The game's lines of a
    /// moment heard, one replaced, files dropped on a group, a search, every hero opened, and the
    /// result built and read back. Nothing is played aloud and nothing opens on screen.
    /// </summary>
    public static int TakeVoiceTab(string dir, string audio)
    {
        try
        {
            AppBuilder.Configure<App>().UseBundledFonts().UseSkia()
                      .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
            Directory.CreateDirectory(dir);
            var main = new MainWindow { Width = 1440, Height = 840 };
            main.Show();
            main.LoadGameSync();
            void Pump(Task t = null)
            {
                while (t is { IsCompleted: false }) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
                t?.GetAwaiter().GetResult();
                for (var i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
            }
            Pump();
            main.ToldForShot = [];
            main.AnswerForShot = _ => true;
            main.ScopeForShot = _ => 0;
            var failures = 0;
            void Check(string what, bool ok, string detail = "")
            {
                Console.WriteLine($"  {(ok ? "ok  " : "FAIL")}  {what}{(detail.Length > 0 ? "   " + detail : "")}");
                if (!ok) failures++;
            }
            var w = main.OpenVoiceLinesForShot();
            void Shoot(string name) { Pump(); w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png")); }

            Pump(w.TestVoiceTab(dir, audio, Check, Shoot, () => Pump()));

            Pump(w.TestSpeakers(dir, audio, Check, Shoot, () => Pump()));

            var outDir = Path.Combine(dir, "out");
            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            var session = main.CurrentSession;
            if (!session.BankIndexReady) session.IndexBanks(_ => { });
            Pump(main.BuildForShot(outDir));
            Console.WriteLine("        " + main.Status.Text);
            var banks = Directory.Exists(outDir) && Directory.GetFiles(outDir, "*.utoc").FirstOrDefault() is { } utoc
                ? ModBank.Open(utoc, Settings.Load(), withMedia: true).Banks.Where(b => GameSession.LanguageOf(b.MountedAt) == session.Language).ToList() : [];
            foreach (var p in main.StagedFiles)
                Check($"built: media {p.MediaId} holds {p.FileName}", p.Payload is not null &&
                      banks.Any(k => ModUpdate.MediaIn(k.Bytes, p.MediaId) is { } b && b.AsSpan().SequenceEqual(p.Payload)));
            var system = banks.FirstOrDefault(b => b.Name.Contains("bnk_vo_system"));
            var hirc = system is null ? null : HircBank.Parse(system.Name, system.Bytes);
            var picks = hirc is not null && EventAlternative.TargetFor(hirc, VoiceLine.Fnv("vo_40170030_system_nm_ko_double_play"), out _) is { } c
                ? (hirc.Nodes[c] as CUE4Parse.UE4.Wwise.Objects.HIRC.Containers.HierarchyRandomSequenceContainer)?.ChildIds.Length : null;
            Check("built: the Double KO event has three", picks == 3, $"{picks}");
            var how = hirc is null ? null : EventPlayback.Entries(LayerManifest.Read(hirc)).SingleOrDefault();
            var now = how is null ? null : EventPlayback.Read((CUE4Parse.UE4.Wwise.Objects.HIRC.Containers.HierarchyRandomSequenceContainer)hirc.Nodes[how.Container]);
            Check("built: it plays as set", now is { Order: PlayOrder.InOrder, All: true, Between: PlayBetween.Pause, Seconds: 0.5 } &&
                  now.Items.Count(i => i.Chance > 0) == 2 && now.Items[0].Sound == main.CurrentProject.Playbacks[0].Rule.Items.First(i => i.Chance > 0).Sound, now?.Said() ?? "");

            // The same panel from the main window, on a set of the game's own with nothing added.
            main.ShowSkinSync("bnk_ui_battle");
            Pump();
            var row = main.SoundsForShot.Rows.First(r => r.EventName == "ui_1022002_right_ingame_shields_broken_play_p2");
            var pw = main.PlaybackWindowFor(row);
            pw.Show();
            Pump(pw.Panel.Ready);
            var had = pw.Panel.Rule;
            pw.Panel.SetChance(had.Items[0].Sound, 5);
            Pump();
            pw.CaptureRenderedFrame()?.Save(Path.Combine(dir, "12-event.png"));
            Check("the game's own set can be changed", main.CurrentProject.Playbacks.Count == 2 && pw.Panel.Look.Now is not null, pw.Panel.Rule.Said());
            pw.Panel.Set(null);
            Check("and reset", main.CurrentProject.Playbacks.Count == 1 && pw.Panel.Rule.SameAs(had));
            pw.Panel.SetChance(had.Items[0].Sound, 5);
            var out2 = Path.Combine(dir, "out2");
            if (Directory.Exists(out2)) Directory.Delete(out2, true);
            Pump(main.BuildForShot(out2));
            var ui = Directory.GetFiles(out2, "*.utoc").FirstOrDefault() is { } u2
                ? ModBank.Open(u2, Settings.Load(), withMedia: true).Banks.FirstOrDefault(b => b.Name.Contains("bnk_ui_battle")) : null;
            var c2 = ui is null ? null : HircBank.Parse(ui.Name, ui.Bytes).Nodes[pw.Panel.Look.Template.Value] as CUE4Parse.UE4.Wwise.Objects.HIRC.Containers.HierarchyRandomSequenceContainer;
            Check("built: its weights are set", c2?.Playlist.Any(p => p.PlayId == had.Items[0].Sound && p.Weight == 5000) == true, main.Status.Text);

            Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
            return failures == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
            return 1;
        }
    }
}
