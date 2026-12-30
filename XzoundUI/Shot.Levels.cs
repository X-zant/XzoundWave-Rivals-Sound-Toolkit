using System.IO;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit.UI;

public static partial class Shot
{
    /// <summary>
    /// XzoundWave --shot-levels &lt;dir&gt; &lt;audio&gt;: volumes through Build mod. Replacements at 4x, a level
    /// with nothing staged, the built mod opened and built on, levels in every language, one mod per
    /// level, a music track, a new voice line, an update and a merge; every bank read back.
    ///
    /// Builds into &lt;dir&gt;; run it under a settings folder of its own.
    /// </summary>
    public static int TakeLevels(string dir, string audio)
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
            var session = main.CurrentSession;
            if (!session.BankIndexReady) session.IndexBanks(_ => { });
            Pump();
            main.ToldForShot = [];
            main.AnswerForShot = title => title == "Building on a loaded mod";
            var asked = 0;
            main.ScopeForShot = _ => { asked++; return 0; };
            var failures = 0;
            void Check(string what, bool ok, string detail = "")
            {
                Console.WriteLine($"  {(ok ? "ok  " : "FAIL")}  {what}{(detail.Length > 0 ? "   " + detail : "")}");
                if (!ok) failures++;
            }
            string Fresh(string name) { var d = Path.Combine(dir, name); if (Directory.Exists(d)) Directory.Delete(d, true); return d; }
            List<ModBank.Bank> Open(string pak) => ModBank.Open(pak, Settings.Load(), withMedia: true).Banks;
            HircBank In(string pak, string stem, string language = null) =>
                Open(pak).FirstOrDefault(b => Path.GetFileNameWithoutExtension(b.Name) == stem && (language is null || GameSession.LanguageOf(b.MountedAt) == language)) is { } b
                    ? HircBank.Parse(stem, b.Bytes) : null;
            string Pak(string folder) => Directory.GetFiles(folder, "*.pak").First();
            HierarchySoundSfxVoice[] Playing(HircBank b, uint media) => b.Nodes.Values.OfType<HierarchySoundSfxVoice>().Where(s => s.Source.SourceId == media).ToArray();
            bool At(HircBank b, HircBank game, uint media, double db) => b is not null && Playing(game, media) is { Length: > 0 } mine &&
                mine.All(s => Math.Abs(SoundLevels.VolumeOf((HierarchySoundSfxVoice)b.Nodes[s.Id]) - SoundLevels.VolumeOf(s) - db) < 0.02);
            int Strays(HircBank b, HircBank game, params uint[] media) => game.Objects.Count(o =>
                !(o.Node is HierarchySoundSfxVoice s && media.Contains(s.Source.SourceId)) && !b.Objects.First(x => x.Id == o.Id && x.RawType == o.RawType).Body.AsSpan().SequenceEqual(o.Body));
            void Level(double? gain, params uint[] media)
            {
                var rows = main.SoundsForShot.Rows.Where(r => media.Contains(r.MediaId)).ToList();
                foreach (var r in rows) { r.Volume = gain; r.VolumeByHand = gain is not null; }
                main.RowStateChangedForShot(rows);
            }

            // 1. The reported case: three replacements at 4x and Build mod.
            const string sfx = "bnk_sfx_1026001";
            uint[] shift = [19127727, 260694429, 872552118];
            const uint untouched = 574873519;
            var game = HircBank.Parse(sfx, session.Bank(session.BanksForMedia(shift[0]).First()).Read());
            var files = Directory.CreateDirectory(Path.Combine(dir, "staged")).FullName;
            string Named(uint id) { var to = Path.Combine(files, $"{id}-coin{Path.GetExtension(audio)}"); File.Copy(audio, to, true); return to; }
            main.ShowSkinSync("1026001", sfx);
            Pump();
            main.StageSync(shift.Select(Named));
            var plain = Fresh("plain");
            Pump(main.BuildForShot(plain));
            var before = In(Pak(plain), sfx);
            Check("no level set: the Sounds are the game's", Strays(before, game, shift) == 0 && At(before, game, shift[0], 0));
            Level(4.0, shift);
            Level(0.5, untouched);
            var loud = Fresh("loud");
            Pump(main.BuildForShot(loud));
            Console.WriteLine("        " + main.Status.Text);
            var after = In(Pak(loud), sfx);
            Check("the three replacements play 12 dB louder", shift.All(m => At(after, game, m, 12.04)));
            Check("their audio is the staged clip, not encoded again", shift.All(m => after.MediaBytes(m).AsSpan().SequenceEqual(before.MediaBytes(m))));
            Check("a sound with nothing staged plays 6 dB quieter, its audio the game's",
                  At(after, game, untouched, -6.02) && after.MediaBytes(untouched).AsSpan().SequenceEqual(game.MediaBytes(untouched)));
            Check("nothing else in the bank changed", Strays(after, game, [.. shift, untouched]) == 0);

            // 2. Opened again, with no project: the list shows the levels, and building does not add them up.
            var saved = Path.Combine(dir, "levels.xzw");
            Pump(main.SaveProjectForShot(saved));
            Pump(main.OpenModForShot(Pak(loud)));
            main.ShowSkinSync("1026001", sfx);
            Pump();
            Check("the opened mod's rows show their level", main.SoundsForShot.Rows.First(r => r.MediaId == shift[0]).Volume == 4.0);
            Level(null, untouched);
            var again = Fresh("again");
            Pump(main.BuildForShot(again));
            var twice = In(Pak(again), sfx);
            Check("built on again: 12 dB, not 24", shift.All(m => At(twice, game, m, 12.04)));
            Check("a level given back is the game's own again", At(twice, game, untouched, 0));
            Pump(main.CloseModsForShot());

            // 3. An update onto the current game and a merge keep the levels.
            var updated = Fresh("updated");
            Pump(main.UpdateForShot(Pak(loud), updated));
            Check("Update mod keeps the levels", In(Pak(updated), sfx) is { } u && shift.All(m => At(u, game, m, 12.04)) && At(u, game, untouched, -6.02), main.Status.Text);
            var merged = Fresh("merged");
            Pump(main.MergeForShot(Pak(plain), Pak(loud), merged));
            Check("Merge mods keeps the levels", Directory.Exists(merged) && In(Pak(merged), sfx) is { } mg && shift.All(m => At(mg, game, m, 12.04)), main.Status.Text);

            // 4. One mod per level, with the replacements in each.
            main.ShowSkinSync("1026001", sfx);
            Pump();
            Level(null, [.. shift, untouched]);
            Level(2.0, shift[0]);
            var several = Fresh("several");
            Pump(main.BuildVolumesForShot(several, "1.0; 0.5"));
            Console.WriteLine("        " + main.Status.Text);
            var paks = Directory.GetFiles(several, "*.pak");
            var (one, half) = (paks.FirstOrDefault(p => p.Contains("Vol-1.0")), paks.FirstOrDefault(p => p.Contains("Vol-0.5")));
            Check("one mod per level", paks.Length == 2 && one is not null && half is not null, string.Join(", ", paks.Select(Path.GetFileName)));
            Check("the shared-media question is asked once, not per level", asked == 1, $"{asked}");
            Check("each holds the replacements", new[] { one, half }.All(p => In(p, sfx).MediaBytes(shift[1]).AsSpan().SequenceEqual(before.MediaBytes(shift[1]))));
            Check("the hand-set level stays in both; the rest follow", At(In(one, sfx), game, shift[0], 6.02) && At(In(half, sfx), game, shift[0], 6.02) &&
                                                                       At(In(one, sfx), game, shift[1], 0) && At(In(half, sfx), game, shift[1], -6.02));
            main.LevelsForShot = null;
            main.ClearStagedForShot();
            Level(null, shift);

            // 5. A voice line's level in every language, and a new line whose level is its own.
            const string hero = "bnk_vo_1016001";
            string PathIn(string l) => $"Marvel/Content/WwiseAudio/{l}/{hero}.bnk";
            var voices = GameSession.Languages.ToDictionary(l => l, l => HircBank.Parse(l, session.Bank(PathIn(l)).Read()));
            main.ShowSkinSync("1016001", hero);
            Pump();
            var spoken = main.SoundsForShot.Rows.First(r => Playing(voices[session.Language], r.MediaId).Length == 1 && session.BanksForMedia(r.MediaId).Count == 1).MediaId;
            var sound = Playing(voices[session.Language], spoken)[0].Id;
            main.SetVoiceLanguagesForShot(GameSession.Languages);
            Level(0.5, spoken);
            var tongues = Fresh("languages");
            Pump(main.BuildForShot(tongues));
            foreach (var l in GameSession.Languages)
                Check($"{l}: the line is 6 dB quieter", In(Pak(tongues), hero, l) is { } b &&
                      Math.Abs(SoundLevels.VolumeOf((HierarchySoundSfxVoice)b.Nodes[sound]) - SoundLevels.VolumeOf((HierarchySoundSfxVoice)voices[l].Nodes[sound]) + 6.02) < 0.02);

            var set = main.VoiceSetsOrNull().First(x => x.HeroId == "1016" && x.IsDefault);
            var line = new VoiceLine { Set = set.Key, Target = "HealthPackVoices.Voices", Subtitle = "level test", VoiceId = VoiceLineBuilder.AllocateVoiceId(session, set, [], null) };
            main.CurrentProject.VoiceLines.Add(line);
            main.VoiceLinesChanged();
            main.StageSync([Named(line.MediaId)]);
            float LineAt(string folder)
            {
                var utoc = Directory.GetFiles(folder, "*.utoc").First();
                return SoundLevels.VolumeOf(Playing(In(utoc, hero, session.Language), line.MediaId).Single());
            }
            var bare = Fresh("line");
            Pump(main.BuildForShot(bare));
            // Every game line of the hero at half: the new one copies one of them and must not follow it.
            Level(0.5, [.. main.SoundsForShot.Rows.Select(r => r.MediaId).Where(m => m != line.MediaId)]);
            main.CurrentProject.SetNote(new SoundRow { MediaId = line.MediaId, Bank = hero, Volume = 2.0, VolumeByHand = true });
            var lined = Fresh("line-level");
            Pump(main.BuildForShot(lined));
            Console.WriteLine("        " + main.Status.Text);
            Check("a new line plays at its own level, not its template's", Math.Abs(LineAt(lined) - LineAt(bare) - 6.02) < 0.02, $"{LineAt(bare):0.00} -> {LineAt(lined):0.00} dB");
            var layered = In(Directory.GetFiles(lined, "*.utoc").First(), hero, session.Language);
            Check("and the game's lines beside it at theirs", At(layered, voices[session.Language], spoken, -6.02));
            main.CurrentProject.VoiceLines.Clear();
            main.CurrentProject.Notes.Clear();
            main.ClearStagedForShot();
            foreach (var r in main.SoundsForShot.Rows) { r.Volume = null; r.VolumeByHand = false; }

            // 6. Music, which has no Sound: its audio is scaled.
            var snap = session.Snapshot();
            var track = snap.Media.First(m => m.Value.All(p => p.Kind == GameSnapshot.Track) && session.LooseMedia(m.Key) is { Size: < 400_000 and > 40_000 }).Key;
            main.CurrentProject.SetNote(new SoundRow { MediaId = track, Bank = "music", Volume = 0.5, VolumeByHand = true });
            var music = Fresh("music");
            Pump(main.BuildForShot(music));
            Console.WriteLine("        " + main.Status.Text);
            var tune = Directory.Exists(music) && Directory.GetFiles(music, "*.pak").FirstOrDefault() is { } mp
                ? ModBank.Open(mp, Settings.Load(), withMedia: true).Media.FirstOrDefault(m => ModUpdate.MediaIdOf(m.MountedAt) == track)?.Bytes : null;
            double Peak(byte[] wem) { var pcm = VolumeTool.Decode(wem, Settings.Load().VgmstreamPath).Pcm; double p = 1; for (var i = 0; i + 1 < pcm.Length; i += 2) p = Math.Max(p, Math.Abs((double)BitConverter.ToInt16(pcm, i))); return p; }
            var ratio = tune is null ? 0 : Peak(tune) / Peak(session.LooseMedia(track).Read());
            Check("a music track is scaled to half", ratio is > 0.42 and < 0.58, $"media {track}, peak x{ratio:0.00}");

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
