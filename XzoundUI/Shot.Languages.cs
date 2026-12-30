using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit.UI;

public static partial class Shot
{
    /// <summary>
    /// XzoundWave --shot-languages &lt;dir&gt; &lt;audio&gt; &lt;audio2&gt;: voice lines staged in the open language, one of
    /// them with a file of its own in another, a mute and an alternative, built with every language
    /// ticked. Each built bank is read back and compared by Sound id with the game's own. Then the mod
    /// is opened and built on with one more line, which must keep every language's earlier change.
    ///
    /// Builds into &lt;dir&gt;; run it under a settings folder of its own.
    /// </summary>
    public static int TakeLanguages(string dir, string audio, string audio2)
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
                t?.GetAwaiter().GetResult();
                for (var i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
            }
            Pump();
            main.ToldForShot = [];
            main.AnswerForShot = title => title == "Building on a loaded mod";
            var failures = 0;
            void Check(string what, bool ok, string detail = "")
            {
                Console.WriteLine($"  {(ok ? "ok  " : "FAIL")}  {what}{(detail.Length > 0 ? "   " + detail : "")}");
                if (!ok) failures++;
            }

            var session = main.CurrentSession;
            if (!session.BankIndexReady) session.IndexBanks(_ => { });
            while (!session.BankIndexReady) Pump();
            var open = session.Language;
            var others = GameSession.Languages.Where(l => l != open).ToArray();
            string PathIn(string stem, string l) => $"Marvel/Content/WwiseAudio/{l}/{stem}.bnk";
            Dictionary<uint, uint> Plays(HircBank b) => b.Nodes.Values.OfType<HierarchySoundSfxVoice>().ToDictionary(s => s.Id, s => s.Source.SourceId);
            HircBank Game(string stem, string l) => HircBank.Parse(l, session.Bank(PathIn(stem, l)).Read());

            // Lines of one hero bank whose media are embedded there and differ in every language.
            const string hero = "bnk_vo_1016001";
            var game = GameSession.Languages.ToDictionary(l => l, l => Game(hero, l));
            var plays = game.ToDictionary(kv => kv.Key, kv => Plays(kv.Value));
            var lines = plays[open].Where(kv => plays.Values.All(p => p.ContainsKey(kv.Key)) &&
                                                plays.Values.Select(p => p[kv.Key]).Distinct().Count() == GameSession.Languages.Length &&
                                                plays.All(p => p.Value.Count(x => x.Value == p.Value[kv.Key]) == 1 &&
                                                               game[p.Key].Media.Any(m => m.Id == p.Value[kv.Key]) &&
                                                               session.BanksForMedia(p.Value[kv.Key]).Count == 1))
                                   .Select(kv => kv.Key).Order().Take(4).ToArray();
            if (lines.Length < 4)
                foreach (var l in GameSession.Languages)
                    Console.WriteLine($"        {l}: {plays[l].Count} Sounds, {game[l].Media.Count} media, embedded {plays[l].Count(kv => game[l].Media.Any(m => m.Id == kv.Value))}, " +
                        $"in one bank {plays[l].Count(kv => session.BanksForMedia(kv.Value).Count == 1)}, in no bank {plays[l].Count(kv => session.BanksForMedia(kv.Value).Count == 0)}, " +
                        $"shared Sound ids {plays[l].Keys.Count(plays[open].ContainsKey)}, own media {plays[l].Count(kv => plays[open].GetValueOrDefault(kv.Key) != kv.Value)}");
            Check("the hero bank has lines to test with", lines.Length == 4, string.Join(", ", lines));
            if (lines.Length < 4) return 1;

            var files = Directory.CreateDirectory(Path.Combine(dir, "staged")).FullName;
            string Named(uint id, string from) { var to = Path.Combine(files, $"{id}-line{Path.GetExtension(from)}"); File.Copy(from, to, true); return to; }
            main.ShowSkinSync("1016001", hero);
            Pump();
            // Line 0 everywhere; line 1 with a file of its own in the first other language; line 2 muted.
            main.StageSync([Named(plays[open][lines[0]], audio), Named(plays[open][lines[1]], audio), Named(plays[others[0]][lines[1]], audio2)]);
            var grid = main.FindControl<DataGrid>("Grid_");
            grid.SelectedItem = main.SoundsForShot.Rows.First(r => r.MediaId == plays[open][lines[2]]);
            Pump();
            main.MuteForShot();
            Pump();
            byte[] Clip(uint media) => main.StagedFiles.First(p => p.MediaId == media).Payload ?? File.ReadAllBytes(main.StagedFiles.First(p => p.MediaId == media).FullPath);
            var first = Clip(plays[open][lines[0]]);
            var own = Clip(plays[others[0]][lines[1]]);

            main.FindControl<ListBox>("Tabs").SelectedIndex = 2;
            Pump();
            Dictionary<string, HircBank> Built(string folder, string stem)
            {
                var pak = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.pak").FirstOrDefault() : null;
                if (pak is null) return [];
                return ModBank.Open(pak, Settings.Load(), withMedia: true).Banks
                              .Where(b => Path.GetFileNameWithoutExtension(b.Name).Equals(stem, StringComparison.OrdinalIgnoreCase) && GameSession.LanguageOf(b.MountedAt) is not null)
                              .ToDictionary(b => GameSession.LanguageOf(b.MountedAt), b => HircBank.Parse("built", b.Bytes));
            }
            byte[] Heard(HircBank b, uint sound) { var id = Plays(b)[sound]; return b.Media.Any(m => m.Id == id) ? b.MediaBytes(id) : null; }
            bool Same(byte[] a, byte[] b) => a is not null && b is not null && a.AsSpan().SequenceEqual(b);

            // Nothing ticked: the open language alone, plus the file staged on another language's own line.
            var alone = Path.Combine(dir, "alone");
            Pump(main.BuildForShot(alone));
            var one = Built(alone, hero);
            Check("nothing ticked: the third language is left alone", one.ContainsKey(open) && !one.ContainsKey(others[1]), string.Join(", ", one.Keys));

            main.SetVoiceLanguagesForShot(GameSession.Languages);
            Pump();
            Check("ticking all says so and is the project's", main.CurrentProject.VoiceLanguages.Count == GameSession.Languages.Length, main.Status.Text);

            const string ev = "vo_40170030_system_nm_ko_double_play";
            main.ShowSkinSync("bnk_vo_system");
            Pump();
            grid.SelectedItem = main.SoundsForShot.Rows.First(r => r.EventName == ev);
            Pump();
            Pump(main.AddAlternativeForShot(audio));
            var layer = main.CurrentProject.Layers.Single();
            // Back to the hero, whose mute belongs to the bank on screen.
            main.ShowSkinSync("1016001", hero);
            Pump();
            if (!main.SoundsForShot.Rows.First(r => r.MediaId == plays[open][lines[2]]).Muted)
            {
                grid.SelectedItem = main.SoundsForShot.Rows.First(r => r.MediaId == plays[open][lines[2]]);
                Pump(); main.MuteForShot(); Pump();
            }

            var all = Path.Combine(dir, "all");
            Pump(main.BuildForShot(all));
            Console.WriteLine("        " + main.Status.Text);
            var banks = Built(all, hero);
            Check("one bank per language in the mod", banks.Count == GameSession.Languages.Length, string.Join(", ", banks.Keys));
            if (banks.Count != GameSession.Languages.Length) return 1;
            var reference = Heard(banks[open], lines[0]);
            foreach (var (l, b) in banks)
            {
                Check($"{l}: the line has the staged clip", Same(Heard(b, lines[0]), reference) && !Same(reference, Heard(game[l], lines[0])), $"media {Plays(b)[lines[0]]}");
                Check($"{l}: the muted line is not the game's", !Same(Heard(b, lines[2]), Heard(game[l], lines[2])));
                var touched = lines.Take(3).ToHashSet();
                var strays = plays[l].Count(kv => !touched.Contains(kv.Key) && !Same(Heard(b, kv.Key), Heard(game[l], kv.Key)) && Heard(game[l], kv.Key) is not null);
                Check($"{l}: every other line is the game's own", strays == 0, $"{plays[l].Count} Sounds, {strays} differ");
            }
            Check($"{others[0]}: its own file is used on its line", !Same(Heard(banks[others[0]], lines[1]), Heard(banks[open], lines[1])) &&
                                                                  Heard(banks[others[0]], lines[1])?.Length is { } n && Math.Abs(n - own.Length) < 512, $"{own.Length} B staged");
            Check($"{others[1]}: gets the open language's file there", Same(Heard(banks[others[1]], lines[1]), Heard(banks[open], lines[1])));
            var system = Built(all, "bnk_vo_system");
            Check("the alternative is on the event in every language",
                  system.Count == GameSession.Languages.Length && system.Values.All(b => b.Nodes.ContainsKey(EventAlternative.WrapId(layer.Template)) && b.Media.Any(m => m.Id == layer.MediaId)),
                  string.Join(", ", system.Keys));

            // Saved and read back.
            var saved = Path.Combine(dir, "languages.xzw");
            main.CurrentProject.Save(saved);
            Check("the project file keeps the choice", Project.Load(saved).VoiceLanguages.Count == GameSession.Languages.Length);

            // Opened and built on, with only a new line staged: each language keeps its own earlier changes.
            // One language's bank picked: the mod's other languages of it come along.
            main.PickBanksForShot = found => [.. found.Where(b => b.MountedAt.Contains($"/{open}/{hero}", StringComparison.OrdinalIgnoreCase))];
            Pump(main.OpenModForShot(Directory.GetFiles(all, "*.pak").First()));
            main.ClearStagedForShot();
            main.ShowSkinSync("1016001", hero);
            Pump();
            main.StageSync([Named(plays[open][lines[3]], audio2)]);
            var on = Path.Combine(dir, "on");
            Pump(main.BuildForShot(on));
            Console.WriteLine("        " + main.Status.Text);
            var second = Built(on, hero);
            Check("built on the opened mod: every language again", second.Count == GameSession.Languages.Length, string.Join(", ", second.Keys));
            foreach (var (l, b) in second)
            {
                Check($"{l}: keeps the first line", Same(Heard(b, lines[0]), Heard(banks[l], lines[0])));
                Check($"{l}: keeps the second line", Same(Heard(b, lines[1]), Heard(banks[l], lines[1])));
                Check($"{l}: the muted line is still not the game's", !Same(Heard(b, lines[2]), Heard(game[l], lines[2])),
                      $"{Heard(b, lines[2])?.Length} B, was {Heard(banks[l], lines[2])?.Length}, the game's {Heard(game[l], lines[2])?.Length}");
                Check($"{l}: has the new line", !Same(Heard(b, lines[3]), Heard(game[l], lines[3])) && Same(Heard(b, lines[3]), Heard(second[open], lines[3])));
            }

            using (var shot = File.Create(Path.Combine(dir, "toolbar.png"))) main.CaptureRenderedFrame().Save(shot);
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
