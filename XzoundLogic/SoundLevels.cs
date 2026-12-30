using System.IO;
using CUE4Parse.UE4.Wwise.Objects.HIRC;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit;

/// <summary>
/// How loud a sound plays, set where the game sets it: the Volume property of its Sound object,
/// in dB, added to whatever the game's own value is. The audio is not touched, so nothing is
/// encoded again and no sample can clip, and it works the same on the game's audio and on a
/// replacement.
///
/// A Sound that ships in several banks is one object to the game, which keeps the copy it loads
/// first, so every bank holding it gets the same level.
/// </summary>
public static class SoundLevels
{
    /// <param name="Banks">bank path to the Sounds in it and the multiplier for each</param>
    /// <param name="Tracks">media only music tracks play: those have no Sound, and are scaled as audio instead</param>
    /// <param name="ByMedia">every level asked for, for Sounds a build added itself</param>
    /// <param name="Scan">banks (a loaded mod's) whose Sounds are matched by the medium they play</param>
    public sealed record Plan(Dictionary<string, Dictionary<uint, double>> Banks, List<uint> Tracks,
                              IReadOnlyDictionary<uint, double> ByMedia, HashSet<string> Scan)
    {
        public bool Any => ByMedia.Count > 0;
        public static Plan None => new(new(StringComparer.OrdinalIgnoreCase), [], new Dictionary<uint, double>(), []);
    }

    /// <param name="Outputs">the banks written, by path in the mod</param>
    /// <param name="Before">what each of them was before its levels, for a step that has to add to it first</param>
    public sealed record Result(int Sounds, List<string> Outputs, Dictionary<string, byte[]> Before, List<string> Log, int Failed);

    public static float Decibels(double gain) => (float)(20 * Math.Log10(Math.Max(gain, VolumeTool.MinGain)));

    /// <summary>Which Sounds, in which banks, play the media a level is set on.</summary>
    /// <param name="languages">the languages a voice change goes into, beside the open one</param>
    public static Plan For(GameSession session, IReadOnlyDictionary<uint, double> levels, IReadOnlyCollection<string> languages,
                           IEnumerable<string> scan = null)
    {
        if (levels.Count == 0) return Plan.None;
        var game = session.Snapshot();
        var banks = new Dictionary<string, Dictionary<uint, double>>(StringComparer.OrdinalIgnoreCase);
        var tracks = new List<uint>();
        var shipped = game.Banks.ToHashSet(StringComparer.OrdinalIgnoreCase);
        void Put(string bank, uint sound, double gain)
        {
            if (!banks.TryGetValue(bank, out var sounds)) banks[bank] = sounds = [];
            sounds[sound] = gain;
        }
        // A level on a language's own medium goes on after the ones carried over, and so wins there.
        foreach (var carried in new[] { true, false })
            foreach (var (media, gain) in levels)
            {
                if (!game.Media.TryGetValue(media, out var players)) continue;
                var sounds = players.Where(p => p.Kind == GameSnapshot.Sound)
                                    .Select(p => (Bank: game.Banks[p.Bank], p.Id, Language: GameSession.LanguageOf(game.Banks[p.Bank]))).ToList();
                if (sounds.Count == 0) { if (!carried) tracks.Add(media); continue; }
                // Where it plays in the open language or in none, that is the sound that was picked;
                // another language's use of the same medium follows only when that language is asked for.
                var here = sounds.Where(s => s.Language is null || Same(s.Language, session.Language)).ToList();
                if (!carried)
                {
                    foreach (var s in here.Count > 0 ? here : sounds) Put(s.Bank, s.Id, gain);
                    continue;
                }
                foreach (var s in here.Where(s => s.Language is not null))
                    foreach (var l in languages.Where(l => !Same(l, session.Language)))
                        if (VoiceLanguages.BankIn(s.Bank, l) is { } there && shipped.Contains(there)) Put(there, s.Id, gain);
            }
        return new Plan(banks, tracks, levels, new HashSet<string>(scan ?? [], StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Set the levels in the banks a build has written under <paramref name="root"/>, and in the ones it
    /// has not, which start from the loaded mod's copy or the game's.
    /// </summary>
    /// <param name="written">the build's outputs so far, by path under <paramref name="root"/></param>
    /// <param name="onlyWritten">touch no bank the build has not written</param>
    public static Result Apply(GameSession session, Plan plan, string root, IReadOnlyCollection<string> written,
                               BankBase baseBanks = null, IReadOnlyCollection<string> skipBanks = null, bool onlyWritten = false)
    {
        var result = new Result(0, [], new(StringComparer.OrdinalIgnoreCase), [], 0);
        if (!plan.Any) return result;
        var have = written.Select(Slashed).Where(p => p.EndsWith(".bnk", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skip = (skipBanks ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int set = 0, failed = 0;
        const string none = "  LEVEL NOT";
        foreach (var path in (onlyWritten ? have : have.Union(plan.Banks.Keys).Union(plan.Scan)).Where(p => !skip.Contains(p))
                             .Order(StringComparer.OrdinalIgnoreCase))
        {
            var file = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            var bytes = have.Contains(path) ? File.ReadAllBytes(file) : (baseBanks ?? BankBase.None).Read(session, path);
            if (bytes is null) continue;
            var name = Path.GetFileName(path);
            var bank = HircBank.Parse(name, bytes);
            // The game's own copy says what a Sound's level was before any mod: a level is always
            // from there, so building on a mod that already carries one does not add up.
            byte[] shipped = null;
            try { shipped = session.Bank(path)?.Read(); } catch (IOException) { }
            var stock = shipped is null ? null : HircBank.Parse(name, shipped);
            var wanted = plan.Banks.GetValueOrDefault(path) ?? [];
            var lines = new List<string>();
            var kept = LayerManifest.Levels(LayerManifest.Read(bank));
            foreach (var o in bank.Objects.Where(o => o.Node is HierarchySoundSfxVoice))
            {
                var sound = (HierarchySoundSfxVoice)o.Node;
                var own = stock?.Nodes.GetValueOrDefault(o.Id) as HierarchySoundSfxVoice;
                if (!wanted.TryGetValue(o.Id, out var gain) &&
                    !((own is null || plan.Scan.Contains(path)) && plan.ByMedia.TryGetValue(sound.Source.SourceId, out gain))) continue;
                var level = VolumeOf(own ?? sound) + Decibels(gain);
                if (Math.Abs(level - VolumeOf(sound)) < 0.005f) continue;
                try
                {
                    var span = HircLayout.Sound(o.Body, bank.Version);
                    if (!HircWriter.SoundAsIs(o.Body, span, bank.Version).AsSpan().SequenceEqual(o.Body))
                        throw new InvalidDataException("it does not write back as it was read");
                    var body = HircWriter.SoundAsIs(o.Body, span, bank.Version, level);
                    var check = (HierarchySoundSfxVoice)HircBank.ReadExact(CUE4Parse.UE4.Wwise.Enums.EAKBKHircType.SoundSfxVoice, body, bank.Version, "levelled sound");
                    if (Math.Abs(VolumeOf(check) - level) > 0.005f) throw new InvalidDataException("the level does not read back");
                    o.Body = body;
                    set++;
                    if (Math.Abs(gain - 1.0) <= 0.001) kept.Remove(o.Id); else kept[o.Id] = gain;
                    lines.Add($"  LEVEL {gain:0.0##}x  {name}: media {sound.Source.SourceId}, Sound {o.Id}, {VolumeOf(own ?? sound):0.0#} dB -> {level:0.0#} dB");
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                    failed++;
                    lines.Add($"  LEVEL NOT SET  {name}: media {sound.Source.SourceId}, Sound {o.Id}: {ex.Message}");
                }
            }
            result.Log.AddRange(lines);
            if (!lines.Any(l => l.StartsWith("  LEVEL ") && !l.StartsWith(none))) continue;
            result.Before[path] = bytes;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            LayerManifest.WriteLevels(bank, kept, path, shipped);
            File.WriteAllBytes(file, bank.Write());
            result.Outputs.Add(path);
        }
        return result with { Sounds = set, Failed = failed };
    }

    /// <summary>
    /// A mod's levels (its manifest names them by Sound, the id a game patch keeps) on another copy of
    /// its bank: the game's current one, or what an update or a merge has made of it.
    /// </summary>
    /// <param name="game">the game's current copy, whose own Volumes the levels are on top of</param>
    /// <returns>the bank with them, or null when none of them applies</returns>
    public static byte[] Restore(byte[] onto, byte[] game, string bankPath, IReadOnlyDictionary<uint, double> levels, out int gone)
    {
        gone = 0;
        if (levels.Count == 0) return null;
        var bank = HircBank.Parse(Path.GetFileName(bankPath), onto);
        var stock = HircBank.Parse(Path.GetFileName(bankPath), game);
        var kept = new Dictionary<uint, double>();
        foreach (var (id, gain) in levels)
        {
            if (bank.Objects.FirstOrDefault(o => o.Id == id && o.Node is HierarchySoundSfxVoice) is not { } o) { gone++; continue; }
            var from = stock.Nodes.GetValueOrDefault(id) as HierarchySoundSfxVoice ?? (HierarchySoundSfxVoice)o.Node;
            var span = HircLayout.Sound(o.Body, bank.Version);
            if (!HircWriter.SoundAsIs(o.Body, span, bank.Version).AsSpan().SequenceEqual(o.Body)) { gone++; continue; }
            o.Body = HircWriter.SoundAsIs(o.Body, span, bank.Version, VolumeOf(from) + Decibels(gain));
            kept[id] = gain;
        }
        if (kept.Count == 0) return null;
        LayerManifest.WriteLevels(bank, kept, bankPath, game);
        return bank.Write();
    }

    /// <summary>A Sound's own Volume, in dB; 0 when it has none.</summary>
    public static float VolumeOf(HierarchySoundSfxVoice sound) =>
        (sound.BaseParams.PropBundle.Props ?? []).Where(p => p.Id == HircWriter.VolumeProp).Select(p => p.Value.f32).FirstOrDefault();

    private static string Slashed(string path) => path.Replace('\\', '/');
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
