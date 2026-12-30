using System.IO;

namespace MRAudioKit;

/// <summary>
/// The audio behind the game's own voice lines: from an event a voice table names to the media
/// it plays, in one language. A hero's lines sit in his voice banks (bnk_vo_&lt;hero&gt;...), one
/// per voice set at most, each read once.
/// </summary>
public sealed class VoiceMedia(GameSession session, string language)
{
    /// <param name="MediaId">what a replacement is staged on</param>
    /// <param name="Bank">the bank whose event plays it, as a game path</param>
    /// <param name="Variants">how many media the event picks from; <paramref name="MediaId"/> is the first</param>
    public sealed record Clip(uint MediaId, string Bank, int Variants);

    public GameSession Session => session;
    public string Language => language;

    private readonly Dictionary<string, Dictionary<uint, Clip>> _heroes = [];

    /// <summary>Every line of a hero's voice banks, by event id. Slow the first time; safe to call off the drawing thread.</summary>
    public IReadOnlyDictionary<uint, Clip> Of(string heroId) =>
        Read(heroId, n => n.StartsWith($"bnk_vo_{heroId}", StringComparison.OrdinalIgnoreCase));

    /// <summary>The same for every voice bank that is not a playable hero's: announcers, maps, bosses, NPCs.</summary>
    public IReadOnlyDictionary<uint, Clip> OfOthers() =>
        Read(Others, n => System.Text.RegularExpressions.Regex.IsMatch(n, @"^bnk_vo_(?!1\d{3})", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    /// <summary>What <see cref="OfOthers"/> is kept under.</summary>
    public const string Others = "others";

    private IReadOnlyDictionary<uint, Clip> Read(string heroId, Func<string, bool> wanted)
    {
        lock (_heroes)
        {
            if (_heroes.TryGetValue(heroId, out var known)) return known;
            var map = new Dictionary<uint, Clip>();
            foreach (var path in session.BankPaths
                         .Where(p => wanted(Path.GetFileName(p)) &&
                                     string.Equals(GameSession.LanguageOf(p), language, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var lines = ModUpdate.Lines.Of(session.Bank(path).Read(), Path.GetFileName(path));
                foreach (var (ev, sounds) in lines.PlaySounds)
                {
                    var media = sounds.OrderBy(s => s).Select(s => lines.SoundMedia.GetValueOrDefault(s)).Where(m => m != 0).Distinct().ToList();
                    if (media.Count > 0) map.TryAdd(ev, new Clip(media[0], path, media.Count));
                }
            }
            return _heroes[heroId] = map;
        }
    }

    public Clip Find(string heroId, string eventName) =>
        string.IsNullOrEmpty(eventName) ? null : Of(heroId).GetValueOrDefault(VoiceLine.Fnv(eventName));
}

/// <summary>XzoundWave --voicemediatest: every line every trigger of every voice set lists, down to audio that can be read.</summary>
public static class VoiceMediaSelfTest
{
    public static int Run()
    {
        var session = new GameSession();
        var settings = Settings.Load();
        settings.AutoDetect();
        session.Mount(settings, _ => { });
        var clips = new VoiceMedia(session, session.Language);
        int lines = 0, found = 0, noRow = 0, several = 0, unread = 0, sets = 0;
        var worst = new List<string>();
        foreach (var hero in VoiceSets.Discover(session).GroupBy(s => s.HeroId))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            clips.Of(hero.Key);
            var walk = clock.ElapsedMilliseconds;
            foreach (var set in hero)
            {
                sets++;
                var rows = VoiceTriggers.Rows(session, set);
                var ids = set.ItemPackages.SelectMany(i => VoiceTriggers.AllEntries(session, set, i).Values).SelectMany(e => e)
                             .SelectMany(e => e.Voices).Distinct().ToList();
                var missing = new List<string>();
                foreach (var id in ids)
                {
                    lines++;
                    if (rows.GetValueOrDefault(id) is not { } row) { noRow++; continue; }
                    if (clips.Find(set.HeroId, row.Event) is not { } clip) { missing.Add($"{id} {row.Event}"); continue; }
                    found++;
                    if (clip.Variants > 1) several++;
                    if (found % 40 == 0 && AudioPreview.GameBytes(session, new SoundRow { MediaId = clip.MediaId }, clip.Bank) is not { Length: > 0 }) unread++;
                }
                if (missing.Count > 0) worst.Add($"  {set.Label}: {missing.Count} of {ids.Count} without audio, such as {missing[0]}  (banks read in {walk} ms)");
            }
        }
        foreach (var w in worst.Take(20)) Console.WriteLine(w);

        var timer = System.Diagnostics.Stopwatch.StartNew();
        var others = clips.OfOthers();
        var read = timer.ElapsedMilliseconds;
        var speakers = VoiceSpeaker.Discover(session, VoiceSets.Discover(session), others);
        int said = 0, heard = 0, turns = 0;
        var banks = new Dictionary<string, HircBank>();
        var why = new Dictionary<string, int>();
        foreach (var s in speakers)
        {
            int has = 0, can = 0;
            foreach (var l in s.Lines)
            {
                if (others.GetValueOrDefault(l.EventId) is not { } clip) continue;
                has++;
                if (!banks.TryGetValue(clip.Bank, out var bank)) banks[clip.Bank] = bank = HircBank.Parse(Path.GetFileName(clip.Bank), session.Bank(clip.Bank).Read());
                if (EventAlternative.TargetFor(bank, l.EventId, out var no) is not null) can++;
                else why[no] = why.GetValueOrDefault(no) + 1;
            }
            (said, heard, turns) = (said + s.Lines.Count, heard + has, turns + can);
            Console.WriteLine($"  {s.Label}: {s.Lines.Count} lines, {has} with audio, {can} can take turns; such as {s.Lines[0].Moment} \"{s.Lines[0].Subtitle}\"");
        }
        Console.WriteLine($"  {speakers.Count} other voices, {said} lines: {heard} with audio, {turns} can take turns  (banks read in {read} ms)");
        foreach (var (no, n) in why.OrderByDescending(x => x.Value).Take(6)) Console.WriteLine($"    cannot, {n}: {no}");
        Console.WriteLine($"  {sets} voice sets, {lines} lines: {found} with audio ({several} picking from several clips), {noRow} not in their table, {unread} unreadable of {found / 40} read");
        var ok = heard >= said * 0.95 && turns >= heard * 0.95 && found > 0 && unread == 0 && found >= (lines - noRow) * 0.98;
        Console.WriteLine(ok ? "ALL CHECKS PASSED" : "CHECK(S) FAILED");
        return ok ? 0 : 1;
    }
}
