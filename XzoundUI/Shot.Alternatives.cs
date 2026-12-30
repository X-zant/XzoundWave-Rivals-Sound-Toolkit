using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using CUE4Parse.UE4.Wwise.Objects.HIRC;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit.UI;

public static partial class Shot
{
    /// <summary>
    /// XzoundWave --shot-alternatives &lt;dir&gt; &lt;audio&gt; &lt;audio2&gt;: right-click › Add as an alternative… on
    /// the announcer's Double KO, twice, then Build mod. The built bank's event plays a container
    /// holding the game's line and both files, and its manifest names them as alternatives; opening
    /// the built mod and building again puts them in once, not twice.
    ///
    /// Builds into &lt;dir&gt;, and the window writes its settings as a save does, so run it under a
    /// settings folder of its own.
    /// </summary>
    public static int TakeAlternatives(string dir, string audio, string audio2)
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
                while (t is { IsCompleted: false }) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(20); }
                for (var i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
            }
            Pump();
            main.ToldForShot = [];
            var failures = 0;
            void Check(string what, bool ok, string detail = "")
            {
                Console.WriteLine($"  {(ok ? "ok  " : "FAIL")}  {what}{(detail.Length > 0 ? "   " + detail : "")}");
                if (!ok) failures++;
            }

            const string ev = "vo_40170030_system_nm_ko_double_play";
            main.ShowSkinSync("bnk_vo_system");
            Pump();
            var grid = main.FindControl<DataGrid>("Grid_");
            var row = main.SoundsForShot.Rows.FirstOrDefault(r => r.EventName == ev);
            Check("the announcer's Double KO is in the list", row is not null, $"{main.SoundsForShot.Rows.Count} rows");
            if (row is null) return 1;

            grid.SelectedItem = row;
            Pump();
            Pump(main.AddAlternativeForShot(audio));
            grid.SelectedItem = row;
            Pump();
            Pump(main.AddAlternativeForShot(audio2));
            var layers = main.CurrentProject.Layers;
            Check("the project has two alternatives on it", layers.Count == 2 && layers.All(l => l.Alternative && l.Event == VoiceLine.Fnv(ev)),
                  main.Status.Text);
            Check("both on the game's Sound", layers.Count == 2 && layers[0].Template == layers[1].Template &&
                                             main.CurrentSession.Bank(layers[0].Bank) is not null);
            Check("their audio is staged", layers.All(l => main.StagedFiles.Any(p => p.MediaId == l.MediaId)));
            if (layers.Count != 2) return 1;
            var gameSound = layers[0].Template;

            var settings = Settings.Load();
            string Verify(string pak)
            {
                var bytes = ModBank.Open(pak, settings, withMedia: true).Banks
                                   .FirstOrDefault(b => Path.GetFileName(b.Name).Equals("bnk_vo_system.bnk", StringComparison.OrdinalIgnoreCase))?.Bytes;
                if (bytes is null) return "no bnk_vo_system in the mod";
                var hb = HircBank.Parse("built", bytes);
                var wrap = EventAlternative.WrapId(gameSound);
                var plays = ((HierarchyEvent)hb.Nodes[VoiceLine.Fnv(ev)]).EventActionIds.Select(a => hb.Nodes[a]).OfType<HierarchyEventAction>()
                              .Any(a => a.EventActionType == CUE4Parse.UE4.Wwise.Enums.EAkActionType.Play && a.ReferencedId == wrap);
                if (!plays) return "the event does not play the container";
                if (hb.Nodes.GetValueOrDefault(wrap) is not HierarchyRandomSequenceContainer c) return "no container";
                var kids = c.ChildIds.OrderBy(x => x).ToArray();
                var want = new[] { gameSound }.Concat(layers.Select(l => l.Ids.SoundId)).OrderBy(x => x).ToArray();
                if (!kids.SequenceEqual(want)) return $"container holds {string.Join(",", kids)}";
                if (!layers.All(l => hb.Media.Any(m => m.Id == l.MediaId))) return "audio missing";
                var named = LayerManifest.Entries(LayerManifest.Read(hb)).Count(e => e.Alternative);
                return named == 2 ? $"ok; container {wrap} holds {kids.Length}" : $"the manifest names {named} alternative(s)";
            }

            var built = Path.Combine(dir, "built");
            Pump(main.BuildForShot(built));
            var pak = Directory.Exists(built) ? Directory.GetFiles(built, "*.pak").FirstOrDefault() : null;
            Check("Build mod writes a .pak", pak is not null, main.Status.Text);
            if (pak is null) return 1;
            var v1 = Verify(pak);
            Check("its bank: the event plays a container with the game's line and both files; the manifest names them", v1.StartsWith("ok"), v1);

            // The built mod opened and built on again: its alternatives are the project's, taken out and put back once.
            main.AnswerForShot = title => title == "Building on a loaded mod";
            Pump(main.OpenModForShot(pak));
            var again = Path.Combine(dir, "again");
            Pump(main.BuildForShot(again));
            var pak2 = Directory.Exists(again) ? Directory.GetFiles(again, "*.pak").FirstOrDefault() : null;
            var v2 = pak2 is null ? "no pak" : Verify(pak2);
            Check("built again on the opened mod: still the game's line and the two files, once each", v2.StartsWith("ok"), v2);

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
