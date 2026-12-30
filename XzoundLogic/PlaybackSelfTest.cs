using System.IO;
using CUE4Parse.UE4.Wwise.Enums;
using CUE4Parse.UE4.Wwise.Enums.Flags;
using CUE4Parse.UE4.Wwise.Objects.HIRC;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit;

public static partial class AlternativeSelfTest
{
    /// <summary>How an event plays its sounds (<see cref="EventPlayback"/>): every setting written, read back, built twice, updated, and taken off again.</summary>
    private static void PlaybackChecks(GameSession session, string path, byte[] game, uint ev, uint gameSound, string evName,
                                       byte[] wemA, byte[] wemB, HircObject template, Action<string, bool, string> check)
    {
        // ---- the shares a rule says ----
        PlayRule Of(int avoid, params double[] chances) =>
            new() { AvoidRepeat = avoid, Items = [.. chances.Select((c, i) => new PlayItem((uint)i + 1, c))] };
        bool Near(Dictionary<uint, double> s, params double[] want) => want.Select((w, i) => Math.Abs(s[(uint)i + 1] - w) < 0.012).All(x => x);
        check("80 against 20 is heard 80% of the time when repeats are allowed", Near(Of(0, 80, 20).Shares(), .8, .2), null);
        check("and half the time when they are not", Near(Of(1, 80, 20).Shares(), .5, .5), null);
        check("three with no repeats: w(W - w)", Near(Of(1, 50, 25, 25).Shares(), .4, .3, .3), null);
        check("left out is never heard", Near(Of(1, 0, 50, 50).Shares(), 0, .5, .5), null);

        // ---- the writer against the game's own containers, and every setting on one ----
        int containers = 0, wrong = 0, rules = 0, lost = 0;
        foreach (var bp in new[] { path }.Concat(session.BankPaths.Where((_, i) => i % 40 == 0)))
        {
            HircBank b;
            byte[] bytes;
            try { bytes = session.Bank(bp).Read(); b = HircBank.Parse(System.IO.Path.GetFileName(bp), bytes); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { continue; }
            var tried = 0;
            foreach (var o in b.Objects.Where(o => o.Node is HierarchyRandomSequenceContainer { ChildIds.Length: > 0 }).ToList())
            {
                var c = (HierarchyRandomSequenceContainer)o.Node;
                containers++;
                var span = HircLayout.RandomContainer(o.Body, b.Version);
                if (!HircWriter.RandomContainer(o.Body, span, b.Version, c.Id, c.ChildIds, [.. c.Playlist.Select(p => (p.PlayId, p.Weight))]).AsSpan().SequenceEqual(o.Body)) wrong++;
                if (c.ChildIds.Length < 3 || tried++ > 2) continue;
                foreach (var order in Enum.GetValues<PlayOrder>())
                    foreach (var between in Enum.GetValues<PlayBetween>())
                    {
                        var before = o.Body;
                        var rule = new PlayRule { Order = order, All = between != PlayBetween.Nothing, Between = between, Seconds = 1.5, AvoidRepeat = 0,
                                                  Items = [.. c.ChildIds.Reverse().Select((k, i) => new PlayItem(k, i == 0 ? 0 : 10 * i))] };
                        var manifest = LayerManifest.Read(b);
                        EventPlayback.Note(manifest, [EventPlayback.Apply(b, 1, "x", c.Id, rule)]);
                        var now = EventPlayback.Read((HierarchyRandomSequenceContainer)o.Node);
                        rules++;
                        if (now.Order != order || now.All != rule.All || now.Between != between || now.AvoidRepeat != 0 ||
                            between != PlayBetween.Nothing && Math.Abs(now.Seconds - 1.5) > 0.001 ||
                            !now.Items.Where(i => i.Chance > 0).Select(i => i.Sound).SequenceEqual(rule.Items.Skip(1).Select(i => i.Sound))) lost++;
                        EventPlayback.TakeOff(b, manifest);
                        if (!o.Body.AsSpan().SequenceEqual(before)) lost++;
                    }
            }
            if (!b.Write().AsSpan().SequenceEqual(bytes)) lost++;
        }
        check("the writer reproduces the game's containers", wrong == 0 && containers > 500, $"{containers}, {wrong} wrong");
        check("every order and gap reads back, and comes off leaving the bank as it was", lost == 0 && rules > 100, $"{rules} rules, {lost} wrong");

        // ---- a build: two alternatives and one sound played alongside, with a rule; built again on itself ----
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "XzoundWave", "playback-" + Guid.NewGuid().ToString("N"));
        try
        {
            ProjectLayer Layer(string name, bool alt) => new()
                { Bank = path, Event = ev, EventName = evName, Template = gameSound, Alternative = alt, Name = name, MediaId = EventLayer.Ids.For(name).MediaId };
            var layers = new[] { Layer("pb/a", true), Layer("pb/b", true), Layer("pb/along", false) };
            uint a = layers[0].Ids.SoundId, b = layers[1].Ids.SoundId;
            var rule = new ProjectPlayback { Bank = path, Event = ev, EventName = evName, Template = gameSound, Rule = new PlayRule
                { Order = PlayOrder.InOrder, All = true, Between = PlayBetween.Pause, Seconds = 0.4, Items = [new(b, 50), new(gameSound, 0), new(a, 50)] } };
            var outAt = System.IO.Path.Combine(dir, path.Replace('/', System.IO.Path.DirectorySeparatorChar));
            byte[] Build(ProjectPlayback[] r) { LayerBuild.Apply(session, layers, m => m == layers[1].MediaId ? wemB : wemA, dir, BankBase.None, r); return File.ReadAllBytes(outAt); }
            string Wrong(byte[] bytes, uint first, uint second)
            {
                var hb = HircBank.Parse("check", bytes);
                if (hb.Nodes.GetValueOrDefault(EventAlternative.WrapId(gameSound)) is not HierarchyRandomSequenceContainer c) return "no container";
                if (c.Mode != EAkContainerMode.Sequence || (c.PlaylistFlags & EPlayListFlags.IsContinuous) == 0 || c.LoopCount != 1 ||
                    c.TransitionMode != EAkTransitionMode.Delay || Math.Abs(c.TransitionTime.Value - 400) > 0.01) return "settings";
                if (!c.Playlist.Select(p => p.PlayId).SequenceEqual([first, second]) || !c.ChildIds.Contains(gameSound)) return "playlist";
                var plays = ((HierarchyEvent)hb.Nodes[ev]).EventActionIds.Select(x => hb.Nodes[x]).OfType<HierarchyEventAction>().Count(x => x.EventActionType == EAkActionType.Play);
                return plays == 2 ? null : $"{plays} plays";
            }
            var one = Build([rule]);
            check("built: both files in order, the game's left out, one alongside", Wrong(one, b, a) is null, Wrong(one, b, a));
            var two = Build([rule]);
            string[] Parts(byte[] x) => [.. BnkBuilder.ReadSections(x).Where(s => s.Tag != VoiceLineBuilder.ManifestTag)
                .Select(s => s.Tag + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s.Body)))];
            var differ = Parts(one).Except(Parts(two)).Select(x => x[..4]).ToList();
            check("built again on that: the same bank", differ.Count == 0 && two.Length == one.Length, string.Join(",", differ));
            check("without the project's rule, the one in the bank stays", Wrong(Build([]), b, a) is null, null);

            // ---- an update: everything out, back onto the game's bank ----
            var hb2 = HircBank.Parse("old", one);
            var manifest = LayerManifest.Read(hb2);
            var rulesOut = EventPlayback.TakeOff(hb2, manifest);
            var taken = LayerManifest.TakeOut(hb2, manifest);
            LayerManifest.Write(hb2, manifest, [], path, null);
            hb2.Sections.RemoveAll(s => s.Tag == VoiceLineBuilder.ManifestTag);
            check("all of it out: the game's bank byte for byte", taken.Count == 3 && rulesOut.Count == 1 && hb2.Write().AsSpan().SequenceEqual(game), $"{taken.Count}, {rulesOut.Count}");
            var again = LayerBuild.Readd(game, game, path, taken, _ => false, session.EventName);
            var log = new List<string>();
            var restored = EventPlayback.Restore(again.Bytes, game, path, rulesOut, again.Renamed, log);
            check("put back after an update, with the rule", again.Added == 3 && restored is not null && Wrong(restored, b, a) is null,
                  string.Join(" | ", log) + " " + (restored is null ? "" : Wrong(restored, b, a)));
            // The same where the ids are taken, so the files come back under others.
            var other = LayerBuild.Readd(game, game, path, taken, m => layers.Any(l => l.MediaId == m), session.EventName);
            var renamed = EventPlayback.Restore(other.Bytes, game, path, rulesOut, other.Renamed, log);
            check("and under new ids when the old ones are taken", other.Renamed.Count == 3 && renamed is not null &&
                  Wrong(renamed, other.Renamed[b], other.Renamed[a]) is null, renamed is null ? string.Join(" | ", log) : Wrong(renamed, other.Renamed[b], other.Renamed[a]));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
