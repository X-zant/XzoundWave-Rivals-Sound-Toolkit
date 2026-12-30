using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CUE4Parse.UE4.Wwise.Enums;
using CUE4Parse.UE4.Wwise.Enums.Flags;
using CUE4Parse.UE4.Wwise.Objects.HIRC;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit;

/// <summary>Which of an event's sounds comes next.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlayOrder>))]
public enum PlayOrder
{
    /// <summary>A draw each time, by chance.</summary>
    Random,
    /// <summary>Every sound once, in a random order, before any is heard again.</summary>
    Shuffle,
    /// <summary>The list, top to bottom.</summary>
    InOrder,
}

/// <summary>What lies between two sounds when one play of the event runs through all of them.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlayBetween>))]
public enum PlayBetween { Nothing, Pause, Crossfade, StartEvery }

/// <summary>One sound of an event and how often it is picked, against the others' numbers. 0 leaves it out.</summary>
public sealed record PlayItem(uint Sound, double Chance);

/// <summary>How an event plays the sounds it has: the settings of a Wwise random/sequence container.</summary>
public sealed record PlayRule
{
    /// <summary>The chance Wwise gives a sound nobody set one for.</summary>
    public const double Even = 50;

    public PlayOrder Order { get; init; } = PlayOrder.Random;
    /// <summary>One play of the event runs through every sound; otherwise it plays one.</summary>
    public bool All { get; init; }
    public PlayBetween Between { get; init; } = PlayBetween.Nothing;
    public double Seconds { get; init; }
    /// <summary>How many of the last sounds picked cannot be picked again. 0 lets a sound repeat at once.</summary>
    public int AvoidRepeat { get; init; } = 1;
    /// <summary>In play order. A sound of the event that is not here is played last, with an even chance.</summary>
    public List<PlayItem> Items { get; init; } = [];

    /// <summary>This rule for exactly these sounds: those it does not name join it, those that are gone leave it.</summary>
    public PlayRule For(IReadOnlyCollection<uint> sounds) => this with
    {
        Items = [.. Items.Where(i => sounds.Contains(i.Sound)).DistinctBy(i => i.Sound),
                 .. sounds.Where(s => Items.All(i => i.Sound != s)).Select(s => new PlayItem(s, Even))],
    };

    /// <summary>
    /// How often each sound is heard, of 1. A chance is not that share once repeats are kept away:
    /// with two sounds and no repeats they alternate, whatever their chances.
    /// </summary>
    public Dictionary<uint, double> Shares()
    {
        var on = Items.Where(i => i.Chance > 0).ToList();
        var share = Items.ToDictionary(i => i.Sound, _ => 0.0);
        if (on.Count == 0) return share;
        var avoid = Math.Clamp(AvoidRepeat, 0, on.Count - 1);
        if (Order != PlayOrder.Random || All || avoid == on.Count - 1)
        {
            foreach (var i in on) share[i.Sound] = 1.0 / on.Count;
            return share;
        }
        var total = on.Sum(i => i.Chance);
        if (avoid <= 1)
        {
            // One back is a Markov chain whose long run is w(W - w).
            var each = on.Select(i => avoid == 0 ? i.Chance : i.Chance * (total - i.Chance)).ToList();
            for (var k = 0; k < on.Count; k++) share[on[k].Sound] = each[k] / each.Sum();
            return share;
        }
        var random = new Random(1);
        var last = new Queue<int>();
        const int plays = 40000;
        for (var n = 0; n < plays; n++)
        {
            var left = Enumerable.Range(0, on.Count).Where(k => !last.Contains(k)).ToList();
            var at = random.NextDouble() * left.Sum(k => on[k].Chance);
            var pick = left[^1];
            foreach (var k in left) { at -= on[k].Chance; if (at < 0) { pick = k; break; } }
            share[on[pick].Sound] += 1.0 / plays;
            last.Enqueue(pick);
            if (last.Count > avoid) last.Dequeue();
        }
        return share;
    }

    /// <summary>The rule in a sentence.</summary>
    public string Said()
    {
        var on = Items.Count(i => i.Chance > 0);
        if (on == 0) return "Nothing plays.";
        if (on == 1) return "Only one sound plays, every time.";
        var gap = Between switch
        {
            PlayBetween.Pause => $", {Seconds:0.##} s apart",
            PlayBetween.Crossfade => $", fading into each other over {Seconds:0.##} s",
            PlayBetween.StartEvery => $", a new one starting every {Seconds:0.##} s",
            _ => "",
        };
        if (All)
            return Order switch
            {
                PlayOrder.InOrder => $"{(on == 2 ? "Both" : $"All {on}")} play one after another, in this order{gap}.",
                PlayOrder.Shuffle => $"{(on == 2 ? "Both" : $"All {on}")} play one after another, in a new random order{gap}.",
                _ => $"{on} sounds play one after another, each drawn at random{gap}.",
            };
        if (Order == PlayOrder.InOrder) return $"One plays each time: the first, then the next, then back to the start after {on}.";
        if (Order == PlayOrder.Shuffle) return $"One plays each time, at random; all {on} are heard before any comes again.";
        var avoid = Math.Clamp(AvoidRepeat, 0, on - 1);
        return avoid == 0 ? "One plays each time, at random. The same one can come twice in a row."
             : avoid == on - 1 ? on == 2 ? "The two take turns, whatever their chances." : $"The {on} go round in a fixed cycle, whatever their chances."
             : avoid == 1 ? "One plays each time, at random, never the same twice in a row."
             : $"One plays each time, at random, never one of the last {avoid}.";
    }

    public bool SameAs(PlayRule o) => o is not null && Order == o.Order && All == o.All && Between == o.Between &&
        Math.Abs(Seconds - o.Seconds) < 0.0005 && AvoidRepeat == o.AvoidRepeat && Items.SequenceEqual(o.Items);
}

/// <summary>A rule the project sets on an event.</summary>
public sealed class ProjectPlayback
{
    /// <summary>The game path of the .bnk that holds the event.</summary>
    public string Bank { get; set; } = "";
    public uint Event { get; set; }
    public string EventName { get; set; }
    /// <summary>The game's Sound whose alternatives it is for, or the game's container.</summary>
    public uint Template { get; set; }
    public PlayRule Rule { get; set; } = new();
}

/// <summary>
/// How an event plays its sounds, set by the author. Wwise decides it in the container the event
/// plays: the game's own, or the one <see cref="EventAlternative"/> puts around a bare Sound. The
/// container's fields and playlist are rewritten and nothing else about it is; what they were goes
/// into the bank's manifest, so a later build or an update puts them back first and starts clean.
///
/// A sound left out stays the container's child and only leaves its playlist, as the game does it.
/// Chances need no flag of their own: the game weighs a draw as soon as one item's weight is not
/// the default 50000, which is also why equal chances are written as that.
/// </summary>
public static class EventPlayback
{
    /// <summary>The container an event's rule is about: the template itself, or the one around it. Null when there is none.</summary>
    public static uint? ContainerOf(HircBank bank, uint template) =>
        bank.Nodes.GetValueOrDefault(template) is HierarchyRandomSequenceContainer ? template
        : bank.Nodes.GetValueOrDefault(EventAlternative.WrapId(template)) is HierarchyRandomSequenceContainer ? EventAlternative.WrapId(template)
        : null;

    /// <summary>The rule a container has now.</summary>
    public static PlayRule Read(HierarchyRandomSequenceContainer c)
    {
        var weights = (c.Playlist ?? []).DistinctBy(p => p.PlayId).ToList();
        return new PlayRule
        {
            Order = c.Mode == EAkContainerMode.Sequence ? PlayOrder.InOrder : c.RandomMode == EAkRandomMode.Shuffle ? PlayOrder.Shuffle : PlayOrder.Random,
            All = (c.PlaylistFlags & EPlayListFlags.IsContinuous) != 0,
            Between = c.TransitionMode switch
            {
                EAkTransitionMode.Delay => PlayBetween.Pause,
                EAkTransitionMode.CrossFadeAmp or EAkTransitionMode.CrossFadePower => PlayBetween.Crossfade,
                EAkTransitionMode.TriggerRate => PlayBetween.StartEvery,
                _ => PlayBetween.Nothing,
            },
            Seconds = (c.TransitionTime ?? 0) / 1000.0,
            AvoidRepeat = c.AvoidRepeatCount,
            Items = [.. weights.Select(p => new PlayItem(p.PlayId, p.Weight / 1000.0)),
                     .. (c.ChildIds ?? []).Where(k => weights.All(p => p.PlayId != k)).Select(k => new PlayItem(k, 0))],
        };
    }

    /// <summary>The container's fields under a rule: one the rule does not change keeps the container's value.</summary>
    private static HircWriter.ContainerFields Fields(HircWriter.ContainerFields was, PlayRule now, PlayRule rule)
    {
        var f = was;
        if (rule.Order != now.Order)
            f = f with
            {
                Mode = rule.Order == PlayOrder.InOrder ? EAkContainerMode.Sequence : EAkContainerMode.Random,
                Random = rule.Order == PlayOrder.Shuffle ? EAkRandomMode.Shuffle : EAkRandomMode.Normal,
            };
        if (rule.All != now.All)
            f = f with
            {
                Flags = rule.All ? f.Flags | EPlayListFlags.IsContinuous : f.Flags & ~EPlayListFlags.IsContinuous,
                // Once through. A count of 0 would never end.
                Loops = 1, LoopMin = 0, LoopMax = 0,
            };
        if (rule.Between != now.Between)
            f = f with
            {
                Transition = rule.Between switch
                {
                    PlayBetween.Pause => EAkTransitionMode.Delay,
                    PlayBetween.Crossfade => EAkTransitionMode.CrossFadePower,
                    PlayBetween.StartEvery => EAkTransitionMode.TriggerRate,
                    _ => EAkTransitionMode.Disabled,
                },
            };
        if (rule.Between != PlayBetween.Nothing && (rule.Between != now.Between || Math.Abs(rule.Seconds - now.Seconds) > 0.0005))
            f = f with { Time = (float)(rule.Seconds * 1000), TimeMin = 0, TimeMax = 0 };
        if (rule.AvoidRepeat != now.AvoidRepeat)
            f = f with { Avoid = (ushort)Math.Clamp(rule.AvoidRepeat, 0, Math.Max(0, rule.Items.Count(i => i.Chance > 0) - 1)) };
        return f;
    }

    /// <summary>What is wrong with a rule; null when it can be built.</summary>
    public static string WhyNot(PlayRule rule) =>
        rule.Items.All(i => i.Chance <= 0) ? "every sound is left out, so nothing would play"
        : rule.All && rule.Between is PlayBetween.Pause or PlayBetween.Crossfade or PlayBetween.StartEvery && rule.Seconds <= 0 ? "the time between two sounds is not set"
        : null;

    private static List<(uint, int)> Playlist(PlayRule rule)
    {
        var on = rule.Items.Where(i => i.Chance > 0).ToList();
        var even = on.All(i => Math.Abs(i.Chance - on[0].Chance) < 0.0005);
        return [.. on.Select(i => (i.Sound, even ? 50000 : Math.Max(1, (int)Math.Round(i.Chance * 1000))))];
    }

    /// <summary>What the container was, as its manifest entry keeps it.</summary>
    public sealed record Was(HircWriter.ContainerFields Fields, IReadOnlyList<(uint Id, int Weight)> Playlist);

    /// <summary>A rule in a bank, by the manifest.</summary>
    public sealed record Entry(uint Container, uint Template, uint Event, string EventName, PlayRule Rule, Was Before);

    /// <summary>Set a rule on the container a template's event plays.</summary>
    public static Entry Apply(HircBank bank, uint ev, string eventName, uint template, PlayRule rule)
    {
        var id = ContainerOf(bank, template)
                 ?? throw new InvalidDataException($"{bank.Name}: {eventName ?? ev.ToString()} plays one sound and nothing beside it, so there is no order or chance to set");
        var obj = bank.Objects.Single(o => o.Id == id);
        var c = (HierarchyRandomSequenceContainer)obj.Node;
        rule = rule.For(c.ChildIds);
        if (WhyNot(rule) is { } why) throw new InvalidDataException($"{eventName ?? ev.ToString()}: {why}");
        var was = new Was(HircWriter.ContainerFields.Of(c), [.. c.Playlist.Select(p => (p.PlayId, p.Weight))]);
        Set(bank, obj, Fields(was.Fields, Read(c), rule), Playlist(rule));
        return new Entry(id, template, ev, eventName, rule, was);
    }

    private static void Set(HircBank bank, HircObject obj, HircWriter.ContainerFields fields, IReadOnlyList<(uint, int)> playlist)
    {
        var c = (HierarchyRandomSequenceContainer)obj.Node;
        var span = HircLayout.RandomContainer(obj.Body, bank.Version);
        if (!HircWriter.RandomContainer(obj.Body, span, bank.Version, c.Id, c.ChildIds, [.. c.Playlist.Select(p => (p.PlayId, p.Weight))])
                       .AsSpan().SequenceEqual(obj.Body))
            throw new InvalidDataException($"the writer does not reproduce container {c.Id}; refusing to change it");
        obj.Body = HircWriter.RandomContainer(obj.Body, span, bank.Version, c.Id, c.ChildIds, playlist, fields: fields);
        obj.Node = HircBank.ReadExact(obj.Type, obj.Body, bank.Version, "container");
        bank.Nodes[c.Id] = obj.Node;
    }

    /// <summary>
    /// The rules a manifest names, taken off their containers again, which leaves each as it was
    /// before its rule, and removed from the manifest. Returned so they can be set again.
    /// </summary>
    public static List<Entry> TakeOff(HircBank bank, JsonObject manifest)
    {
        var entries = Entries(manifest);
        foreach (var e in entries)
            if (bank.Objects.FirstOrDefault(o => o.Id == e.Container && o.Node is HierarchyRandomSequenceContainer) is { } obj)
            {
                var kids = ((HierarchyRandomSequenceContainer)obj.Node).ChildIds;
                Set(bank, obj, e.Before.Fields, [.. e.Before.Playlist.Where(p => kids.Contains(p.Id))]);
            }
        manifest.Remove(Key);
        return entries;
    }

    private const string Key = "playback";

    /// <summary>The manifest with these rules; none removes them.</summary>
    public static void Note(JsonObject manifest, IReadOnlyList<Entry> entries)
    {
        manifest.Remove(Key);
        if (entries.Count == 0) return;
        manifest[Key] = new JsonArray([.. entries.Select(e =>
        {
            var f = e.Before.Fields;
            return (JsonNode)new JsonObject
            {
                ["container"] = e.Container, ["template"] = e.Template, ["eventId"] = e.Event, ["event"] = e.EventName,
                ["rule"] = JsonSerializer.SerializeToNode(e.Rule),
                ["was"] = new JsonObject
                {
                    ["loops"] = new JsonArray(f.Loops, f.LoopMin, f.LoopMax), ["time"] = new JsonArray(f.Time, f.TimeMin, f.TimeMax),
                    ["avoid"] = f.Avoid, ["modes"] = new JsonArray((byte)f.Transition, (byte)f.Random, (byte)f.Mode, (byte)f.Flags),
                    ["playlist"] = new JsonArray([.. e.Before.Playlist.Select(p => (JsonNode)new JsonArray(p.Id, p.Weight))]),
                },
            };
        })]);
    }

    /// <summary>The rules a manifest names; an entry that does not read is skipped.</summary>
    public static List<Entry> Entries(JsonObject manifest)
    {
        var list = new List<Entry>();
        if (manifest?[Key] is not JsonArray all) return list;
        foreach (var n in all)
            try
            {
                var w = n["was"];
                T At<T>(string k, int i) => w[k][i].Deserialize<T>();
                list.Add(new Entry(n["container"].Deserialize<uint>(), n["template"].Deserialize<uint>(), n["eventId"].Deserialize<uint>(),
                    (string)n["event"], n["rule"].Deserialize<PlayRule>(),
                    new Was(new HircWriter.ContainerFields(At<ushort>("loops", 0), At<ushort>("loops", 1), At<ushort>("loops", 2),
                                At<float>("time", 0), At<float>("time", 1), At<float>("time", 2), w["avoid"].Deserialize<ushort>(),
                                (EAkTransitionMode)At<byte>("modes", 0), (EAkRandomMode)At<byte>("modes", 1),
                                (EAkContainerMode)At<byte>("modes", 2), (EPlayListFlags)At<byte>("modes", 3)),
                            [.. ((JsonArray)w["playlist"]).Select(p => (p[0].Deserialize<uint>(), p[1].Deserialize<int>()))])));
            }
            catch (Exception ex) when (ex is NullReferenceException or JsonException or InvalidOperationException or ArgumentOutOfRangeException) { }
        return list;
    }

    /// <summary>
    /// An old mod's rules on the bank an update wrote. <paramref name="renamed"/> maps a Sound the
    /// mod added to the id it was put back under. Null when none could be set.
    /// </summary>
    public static byte[] Restore(byte[] onto, byte[] game, string bankPath, IReadOnlyList<Entry> rules,
                                 IReadOnlyDictionary<uint, uint> renamed, List<string> log)
    {
        var bank = HircBank.Parse(Path.GetFileName(bankPath), onto);
        var manifest = LayerManifest.Read(bank);
        var set = new List<Entry>();
        foreach (var e in rules)
        {
            var what = e.EventName ?? e.Event.ToString();
            try
            {
                var rule = e.Rule with { Items = [.. e.Rule.Items.Select(i => i with { Sound = renamed.GetValueOrDefault(i.Sound, i.Sound) })] };
                set.Add(Apply(bank, e.Event, e.EventName, e.Template, rule));
                log.Add($"  HOW {what} PLAYS: set as the mod had it");
            }
            catch (InvalidDataException ex) { log.Add($"  HOW {what} PLAYS: NOT set, {ex.Message}"); }
        }
        if (set.Count == 0) return null;
        Note(manifest, set);
        LayerManifest.Write(bank, manifest, LayerManifest.Entries(manifest), bankPath, game);
        return bank.Write();
    }
}
