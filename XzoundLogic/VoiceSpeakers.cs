using System.IO;
using System.Text.RegularExpressions;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Objects.Core.i18N;
using CUE4Parse.UE4.Objects.UObject;

namespace MRAudioKit;

/// <summary>
/// A voice that belongs to no hero's voice set: the announcers, the voices on maps, bosses, NPCs.
/// The game asks for each of its lines by id, and an id is one event, so a line is replaced or
/// given alternatives (<see cref="EventAlternative"/>) where its event plays, never through a list.
/// </summary>
public sealed record VoiceSpeaker(string Id, string Label, IReadOnlyList<VoiceSpeaker.Line> Lines)
{
    /// <param name="Moment">when it plays, from the event's name</param>
    /// <param name="Category">the game's own grouping, translated</param>
    /// <param name="VoiceId">0 for a sound the game's tables do not name</param>
    public sealed record Line(int VoiceId, string Event, uint EventId, string Moment, string Category, string Subtitle);

    /// <summary>The announcer of a normal match.</summary>
    public const string Galacta = "4017";

    /// <summary>Every such voice, the match announcer first.</summary>
    /// <param name="clips">the audio of their banks (<see cref="VoiceMedia.OfOthers"/>)</param>
    public static List<VoiceSpeaker> Discover(GameSession session, IReadOnlyCollection<VoiceSet> sets, IReadOnlyDictionary<uint, VoiceMedia.Clip> clips)
    {
        var heroes = sets.Select(s => VoiceSet.VfsPath(s.TablePackage)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = sets.Select(s => s.HeroId).ToHashSet();
        var lines = new Dictionary<string, Dictionary<string, Line>>();
        foreach (var path in session.Provider.Files.Keys.Where(k => k.EndsWith("_HeroVoice.uasset", StringComparison.OrdinalIgnoreCase) ||
                                                                    k.EndsWith("/MarvelHeroVoiceTable.uasset", StringComparison.OrdinalIgnoreCase))
                                                 .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (heroes.Contains(path)) continue;
            UDataTable table;
            try { table = session.LoadObject<UDataTable>(path[..^".uasset".Length] + "." + Path.GetFileNameWithoutExtension(path)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { continue; }
            foreach (var (_, row) in table.RowMap)
            {
                var ev = row.GetOrDefault<FPackageIndex>("Event")?.Name;
                var id = row.GetOrDefault<int>("VoiceID");
                var who = (id / 10000).ToString();
                if (string.IsNullOrEmpty(ev) || ids.Contains(who)) continue;
                if (!lines.TryGetValue(who, out var mine)) lines[who] = mine = [];
                var category = row.GetOrDefault<FName>("Category").Text ?? "";
                mine.TryAdd(ev, new Line(id, ev, VoiceLine.Fnv(ev), MomentOf(ev), category is "" or "None" ? "Other" : CategoryTranslator.Translate(session, category),
                                         session.Localize(row.GetOrDefault<FText>("Lines"))));
            }
        }
        string BankOf(uint ev) => clips.GetValueOrDefault(ev) is { } c ? Path.GetFileNameWithoutExtension(c.Bank) : null;

        // Sounds of these banks that no table names -- breaths, grunts, cut lines -- go with the voice
        // the bank belongs to, or stand under the bank when several voices share it.
        var known = lines.Values.SelectMany(m => m.Values).Select(l => l.EventId).ToHashSet();
        foreach (var s in sets.Where(s => !s.HeroId.StartsWith('1')))
            try { known.UnionWith(VoiceTriggers.Rows(session, s).Values.Where(r => r.Event is not null).Select(r => VoiceLine.Fnv(r.Event))); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        var rest = clips.Keys.Where(e => !known.Contains(e)).ToLookup(BankOf, e =>
        {
            var name = session.EventName(e);
            return new Line(0, name ?? $"event {e}", e, name is null ? $"Unnamed sound {e}" : MomentOf(name), "Without subtitles", "");
        });
        var voices = lines.Select(v => (Id: v.Key, Lines: v.Value.Values.OrderBy(l => l.VoiceId).ToList()))
                          .Where(v => v.Lines.Any(l => clips.ContainsKey(l.EventId))).ToList();
        var others = new List<VoiceSpeaker>();
        foreach (var bank in rest)
        {
            var sorted = bank.OrderBy(l => l.Event.StartsWith("event ")).ThenBy(l => l.Event, StringComparer.Ordinal).ToList();
            var owners = voices.Where(v => v.Lines.Any(l => l.VoiceId > 0 && BankOf(l.EventId) == bank.Key)).ToList();
            if (owners.Count == 1) owners[0].Lines.AddRange(sorted);
            else others.Add(new VoiceSpeaker(bank.Key, "Other sounds: " + Words(bank.Key["bnk_vo_".Length..]), sorted));
        }
        return voices.Select(v => new VoiceSpeaker(v.Id, LabelOf(session, v.Id, v.Lines, BankOf), v.Lines))
                     .OrderBy(s => s.Id != Galacta).ThenBy(s => s.Label, StringComparer.OrdinalIgnoreCase)
                     .Concat(others.OrderBy(s => s.Label, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>"vo_40170030_system_nm_ko_double_play" reads as "KO double".</summary>
    public static string MomentOf(string eventName)
    {
        var s = Regex.Replace(eventName, @"^vo_\d+_", "");
        s = Regex.Replace(s, "_play$", "");
        s = Regex.Replace(s, "^(sp_)?(system_|interact_)", "");
        s = Regex.Replace(s, "^nm_", "").Replace('_', ' ').Trim();
        s = Regex.Replace(s, @"\bko\b", "KO");
        return s.Length == 0 ? eventName : char.ToUpperInvariant(s[0]) + s[1..];
    }

    /// <summary>What a voice speaks for, read off its events; a boss is named by its bank.</summary>
    private static string LabelOf(GameSession session, string id, List<Line> lines, Func<uint, string> bankOf)
    {
        if (id == Galacta) return "Announcer: Galacta";
        string Most(IEnumerable<string> of, string pattern) =>
            of.Where(x => x is not null).Select(x => Regex.Match(x, pattern)).Where(m => m.Success).Select(m => m.Groups[1].Value)
              .GroupBy(x => x).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
        var events = lines.Where(l => l.VoiceId > 0).Select(l => l.Event.ToLowerInvariant()).ToList();
        if (Most(events, "_system_([a-z]+)") is { } mode) return $"Announcer: {Words(mode)}";
        // Several voices share a map, so the id tells them apart.
        if (Most(events, "_(?:easter_egg|sp_interact)_([a-z]+)") is { } map) return $"Map voice: {Words(map)} ({id})";
        if (Most(lines.Select(l => bankOf(l.EventId)), "_boss_(?:vampirepve_|zombie_|mcu_)?(.+)$") is { Length: > 0 } boss) return $"Boss: {Words(boss)}";
        var name = session.HeroName(id);
        return "Voice: " + (name != id ? name : id);
    }

    /// <summary>The words run together in the game's event and bank names.</summary>
    private static readonly (string From, string To)[] Known =
    [
        ("infinitywarpve", "Infinity War PvE"), ("sentinalspve", "Sentinels PvE"), ("vampirepve", "Vampire PvE"), ("thanospve", "Thanos PvE"),
        ("doompve", "Doom PvE"), ("timesquare", "Times Square"), ("nuevayork", "Nueva York"), ("newyork", "New York"), ("klyntar", "Klyntar"),
        ("kunlun", "K'un-Lun"), ("asgard", "Asgard"), ("wakanda", "Wakanda"), ("tokyo", "Tokyo"), ("hydra", "Hydra"), ("zombie", "Zombies"),
    ];

    private static string Words(string s)
    {
        foreach (var (from, to) in Known)
            if (s.StartsWith(from, StringComparison.OrdinalIgnoreCase))
                return (to + " " + s[from.Length..].Trim('_').Replace('_', ' ').ToUpperInvariant()).Trim();
        return string.Join(' ', s.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }
}
