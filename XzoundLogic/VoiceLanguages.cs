using System.IO;

namespace MRAudioKit;

/// <summary>
/// One voice change, put into several of the game's languages.
///
/// Each voice bank ships once per language, with the same Sounds under the same ids and only
/// the media behind them different. So the Sound a replaced medium plays through names the
/// same line in every other language, and the clip can go onto that language's own medium.
/// </summary>
public static class VoiceLanguages
{
    /// <summary>What to build for one language beyond the open one.</summary>
    /// <param name="Banks">the banks of that language that hold the changed lines</param>
    /// <param name="Matched">lines carried over from another language</param>
    /// <param name="Notes">for the build log: what could not be carried over, or was asked for twice</param>
    public sealed record Part(string Language, List<PendingWem> Pending, HashSet<uint> Muted, HashSet<string> Banks,
                              int Matched, List<string> Notes);

    /// <param name="Pending">what is left for the open language and for sounds that have none</param>
    public sealed record Plan(List<PendingWem> Pending, HashSet<uint> Muted, List<Part> Parts);

    /// <summary>How a language reads to a person: "English(US)" is "English".</summary>
    public static string Name(string language) => language.Split('(')[0];

    /// <summary>The same bank in another language, or null when the path sits in no language folder.</summary>
    public static string BankIn(string bankPath, string language) =>
        GameSession.LanguageOf(bankPath) is { } from
            ? bankPath.Replace($"/{from}/", $"/{language}/", StringComparison.OrdinalIgnoreCase) : null;

    /// <summary>
    /// Sort what is staged and muted by language, and carry each voice line to the languages asked for.
    /// A file staged on a language's own line is used there, before one carried over; between two
    /// carried over, the open language's goes first.
    /// </summary>
    /// <param name="languages">the languages the mod is for; the open one is always built</param>
    /// <param name="skipBanks">banks the author left out of this build, whose lines are not carried over through them</param>
    public static Plan For(GameSession session, IReadOnlyList<PendingWem> pending, IReadOnlySet<uint> muted,
                           IEnumerable<string> languages, IReadOnlyCollection<string> skipBanks = null)
    {
        var wanted = GameSession.Languages.Where(l => !Same(l, session.Language) && languages.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
        if (wanted.Count == 0) return new Plan([.. pending], [.. muted], []);

        var game = session.Snapshot();
        var skip = new HashSet<string>(skipBanks ?? [], StringComparer.OrdinalIgnoreCase);
        // What each language's Sound plays, by the bank's name and the Sound, which the languages share.
        var plays = new Dictionary<(string Language, string Bank, uint Sound), uint>();
        foreach (var (media, players) in game.Media)
            foreach (var p in players)
                if (p.Kind == GameSnapshot.Sound && GameSession.LanguageOf(game.Banks[p.Bank]) is { } l)
                    plays.TryAdd((l, Stem(game.Banks[p.Bank]), p.Id), media);

        // The language a medium is changed in: the open one when it plays there, else its own. Null for no language.
        string HomeOf(uint media)
        {
            var own = (game.Media.GetValueOrDefault(media) ?? []).Select(p => GameSession.LanguageOf(game.Banks[p.Bank])).ToList();
            return own.Count == 0 || own.Contains(null) || own.Contains(session.Language) ? (own.Contains(session.Language) ? session.Language : null) : own[0];
        }

        var staged = pending.Select(p => (Wem: p, Home: HomeOf(p.MediaId))).ToList();
        var quiet = muted.Select(m => (Media: m, Home: HomeOf(m))).ToList();
        var parts = new List<Part>();
        foreach (var to in wanted)
        {
            var part = new Part(to, [.. staged.Where(s => Same(s.Home, to)).Select(s => s.Wem)],
                                [.. quiet.Where(q => Same(q.Home, to)).Select(q => q.Media)],
                                new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, []);
            // Which staged file each medium here gets, and whether it was staged on it directly.
            var from = part.Pending.ToDictionary(p => p.MediaId, p => (Source: p.MediaId, Own: true));
            foreach (var id in part.Pending.Select(p => p.MediaId).Concat(part.Muted))
                foreach (var p in game.Media[id])
                    if (Same(GameSession.LanguageOf(game.Banks[p.Bank]), to)) part.Banks.Add(game.Banks[p.Bank]);

            var matched = 0;
            IEnumerable<(uint Target, string Bank)> Counterparts(uint media, string home)
            {
                var found = false;
                foreach (var p in game.Media[media])
                {
                    var bank = game.Banks[p.Bank];
                    if (p.Kind != GameSnapshot.Sound || !Same(GameSession.LanguageOf(bank), home) || skip.Contains(bank)) continue;
                    if (!plays.TryGetValue((to, Stem(bank), p.Id), out var target)) continue;
                    found = true;
                    yield return (target, BankIn(bank, to));
                }
                if (!found) part.Notes.Add($"media {media}: this line has no counterpart in {Name(to)}, so {Name(to)} keeps the game's.");
            }

            foreach (var (wem, home) in staged.Where(s => s.Home is not null && !Same(s.Home, to)).OrderBy(s => Same(s.Home, session.Language) ? 0 : 1))
            {
                var any = false;
                foreach (var (target, bank) in Counterparts(wem.MediaId, home))
                {
                    if (from.TryGetValue(target, out var had) && had.Source != wem.MediaId)
                    {
                        // A third language's own file gives way to the open one's here, which is what was asked for.
                        if (!had.Own && !Same(home, session.Language)) continue;
                        part.Notes.Add(had.Own ? $"media {target}: has a file of its own in {Name(to)}, used instead of the one staged on {wem.MediaId}."
                                               : $"media {target}: plays for two changed lines; the file staged on {had.Source} is used, not the one on {wem.MediaId}.");
                        continue;
                    }
                    any = true;
                    part.Banks.Add(bank);
                    if (!from.TryAdd(target, (wem.MediaId, false))) continue;
                    part.Pending.Add(new PendingWem
                    {
                        MediaId = target, FileName = wem.FileName, FullPath = wem.FullPath, Bytes = wem.Bytes, Codec = wem.Codec,
                        FormatTag = wem.FormatTag, Seconds = wem.Seconds, Payload = wem.Payload, Converted = wem.Converted,
                        Note = $"same line as {wem.MediaId} in {Name(home)}",
                    });
                }
                if (any) matched++;
            }
            foreach (var (media, home) in quiet.Where(q => q.Home is not null && !Same(q.Home, to)))
            {
                var any = false;
                foreach (var (target, bank) in Counterparts(media, home))
                {
                    // A file staged on the line wins over a mute, as it does within one language.
                    if (from.ContainsKey(target)) continue;
                    any = true;
                    part.Muted.Add(target);
                    part.Banks.Add(bank);
                }
                if (any) matched++;
            }
            if (part.Pending.Count + part.Muted.Count > 0 || part.Notes.Count > 0) parts.Add(part with { Matched = matched });
        }

        bool Elsewhere(string home) => home is not null && wanted.Contains(home, StringComparer.OrdinalIgnoreCase);
        return new Plan([.. staged.Where(s => !Elsewhere(s.Home)).Select(s => s.Wem)],
                        [.. quiet.Where(q => !Elsewhere(q.Home)).Select(q => q.Media)], parts);
    }

    /// <summary>Added sounds, and the same ones on the same events in the other languages' copies of their banks.</summary>
    public static List<ProjectLayer> Spread(GameSession session, IReadOnlyList<ProjectLayer> layers, IEnumerable<string> languages)
    {
        var all = layers.ToList();
        var wanted = GameSession.Languages.Where(l => Same(l, session.Language) || languages.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
        if (wanted.Count < 2) return all;
        foreach (var l in layers)
            foreach (var to in wanted)
                if (BankIn(l.Bank, to) is { } bank && session.Bank(bank) is not null &&
                    !all.Any(x => x.MediaId == l.MediaId && Same(x.Bank, bank)))
                    all.Add(new ProjectLayer
                    {
                        Bank = bank, Event = l.Event, EventName = l.EventName, Template = l.Template, Stops = l.Stops,
                        MediaId = l.MediaId, Name = l.Name, Alternative = l.Alternative,
                    });
        return all;
    }

    /// <summary>The same for how events play: a rule names Sounds, which have one id in every language.</summary>
    public static List<ProjectPlayback> Spread(GameSession session, IReadOnlyList<ProjectPlayback> rules, IEnumerable<string> languages)
    {
        var all = rules.ToList();
        foreach (var r in rules)
            foreach (var to in GameSession.Languages.Where(l => Same(l, session.Language) || languages.Contains(l, StringComparer.OrdinalIgnoreCase)))
                if (BankIn(r.Bank, to) is { } bank && session.Bank(bank) is not null && !all.Any(x => x.Template == r.Template && Same(x.Bank, bank)))
                    all.Add(new ProjectPlayback { Bank = bank, Event = r.Event, EventName = r.EventName, Template = r.Template, Rule = r.Rule });
        return all;
    }

    private static string Stem(string bank) => Path.GetFileNameWithoutExtension(bank).ToLowerInvariant();
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
