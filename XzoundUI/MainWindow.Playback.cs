using System.IO;
using CUE4Parse.UE4.Wwise.Objects.HIRC;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit.UI;

/// <summary>What an event plays and how, as the bank a build starts from has it.</summary>
/// <param name="Template">what the project anchors on: the game's Sound, or its container. Null, with <paramref name="Why"/>, when nothing can join it</param>
/// <param name="Now">how it plays now; null for a Sound on its own</param>
/// <param name="Sounds">the sounds it has, with their media; 0 for a group the game nests in it</param>
/// <param name="Others">other events that play the same container and change with it</param>
public sealed record EventLook(string Bank, uint Event, string EventName, uint? Template, string Why, PlayRule Now,
                               IReadOnlyList<(uint Sound, uint Media)> Sounds, IReadOnlyList<string> Others);

public partial class MainWindow
{
    private (byte[] Bytes, HircBank Bank) _looked;

    /// <summary>
    /// The object an alternative to a row's sound goes beside: in the event the row names, or in
    /// another that plays its sound when that one only stops it.
    /// </summary>
    private static uint? TargetOf(GameSession session, HircBank bank, uint named, uint media, out uint ev, out string why)
    {
        ev = named;
        if (EventAlternative.TargetFor(bank, named, out why) is { } target) return target;
        foreach (var p in EventLayer.PlayersOf(bank, media).Where(p => p != named)
                                    .OrderBy(p => session.EventName(p) is null).ThenBy(p => session.EventName(p), StringComparer.Ordinal).ThenBy(p => p))
            if (EventAlternative.TargetFor(bank, p, out _) is { } t)
            {
                ev = p;
                return t;
            }
        return null;
    }

    /// <summary>The game's Sound this app has put in a container, or the object itself.</summary>
    private static uint AnchorOf(HircBank bank, uint target) =>
        bank.Nodes[target] is HierarchyRandomSequenceContainer c &&
        c.ChildIds.FirstOrDefault(k => EventAlternative.WrapId(k) == c.Id) is var s and not 0 ? s : target;

    internal async Task<EventLook> LookAt(string bankName, uint named, uint media)
    {
        var bp = GameBankPathFor(bankName);
        if (Session?.Provider is null || bp is null) return null;
        var session = Session;
        var baseBanks = BuildModBase();
        return await Task.Run(() =>
        {
            var bytes = baseBanks.Read(session, bp);
            if (bytes is null) return null;
            var had = _looked;
            var bank = had.Bytes is not null && had.Bytes.AsSpan().SequenceEqual(bytes) ? had.Bank : HircBank.Parse(Path.GetFileName(bp), bytes);
            _looked = (bytes, bank);
            var target = TargetOf(session, bank, named, media, out var ev, out var why);
            var name = session.EventName(ev);
            if (target is null) return new EventLook(bp, ev, name, null, why, null, [], []);
            uint MediaOf(uint id) => bank.Nodes.GetValueOrDefault(id) is HierarchySoundSfxVoice s ? s.Source.SourceId : 0;
            if (bank.Nodes[target.Value] is not HierarchyRandomSequenceContainer c)
                return new EventLook(bp, ev, name, target, null, null, [(target.Value, MediaOf(target.Value))], []);
            var plays = bank.Objects.Where(o => o.Node is HierarchyEventAction { EventActionType: CUE4Parse.UE4.Wwise.Enums.EAkActionType.Play } a &&
                                                a.ReferencedId == c.Id).Select(o => o.Id).ToHashSet();
            var others = bank.Objects.Where(o => o.Id != ev && o.Node is HierarchyEvent e && e.EventActionIds.Any(plays.Contains))
                                     .Select(o => session.EventName(o.Id) ?? o.Id.ToString()).ToList();
            return new EventLook(bp, ev, name, AnchorOf(bank, c.Id), null, EventPlayback.Read(c), [.. c.ChildIds.Select(k => (k, MediaOf(k)))], others);
        });
    }

    /// <summary>The project's files on what an event plays: those that join the pick, and those that play with it.</summary>
    internal List<ProjectLayer> FilesOn(EventLook look) =>
        _project.Layers.Where(l => string.Equals(l.Bank, look.Bank, StringComparison.OrdinalIgnoreCase) &&
                                   (l.Alternative ? l.Template == look.Template : l.Event == look.Event)).ToList();

    private ProjectPlayback PlaybackOf(EventLook look) =>
        _project.Playbacks.FirstOrDefault(p => p.Template == look.Template && string.Equals(p.Bank, look.Bank, StringComparison.OrdinalIgnoreCase));

    /// <summary>How the event will play once built: the project's rule, or the one it has.</summary>
    internal PlayRule RuleOf(EventLook look, bool asItWas = false)
    {
        var sounds = look.Sounds.Select(s => s.Sound).Concat(FilesOn(look).Where(l => l.Alternative).Select(l => l.Ids.SoundId)).Distinct().ToList();
        return ((asItWas ? null : PlaybackOf(look)?.Rule) ?? look.Now ?? new PlayRule { Seconds = 1 }).For(sounds);
    }

    internal bool RuleIsSet(EventLook look) => PlaybackOf(look) is not null;

    internal void SetRule(EventLook look, PlayRule rule)
    {
        if (look.Template is not { } template) return;
        var had = PlaybackOf(look);
        if (rule is null || rule.SameAs(RuleOf(look, asItWas: true)))
        {
            if (had is null) return;
            _project.Playbacks.Remove(had);
        }
        else if (had is not null) had.Rule = rule;
        else _project.Playbacks.Add(new ProjectPlayback { Bank = look.Bank, Event = look.Event, EventName = look.EventName, Template = template, Rule = rule });
        _project.Touch();
        RefreshProjectLabel();
    }

    /// <summary>A file of the project's moved between joining the pick and playing along every time.</summary>
    internal void SetAlongside(EventLook look, ProjectLayer l, bool alongside)
    {
        if (l.Alternative == !alongside || look.Template is not { } template) return;
        l.Alternative = !alongside;
        l.Template = template;
        // It ends where the game ends the sound it plays with.
        l.Stops = alongside;
        DropFromRules([l.Ids.SoundId]);
        LayersChanged();
    }

    /// <summary>Sounds that are gone leave the rules; a rule left with the game's own Sound alone has nothing to say.</summary>
    private void DropFromRules(IReadOnlyCollection<uint> sounds)
    {
        foreach (var p in _project.Playbacks.Where(p => p.Rule.Items.Any(i => sounds.Contains(i.Sound))).ToList())
        {
            p.Rule = p.Rule with { Items = [.. p.Rule.Items.Where(i => !sounds.Contains(i.Sound))] };
            if (p.Rule.Items.All(i => i.Sound == p.Template) || p.Rule.Items.All(i => i.Chance <= 0)) _project.Playbacks.Remove(p);
        }
    }

    /// <summary>Right-click › How this event plays….</summary>
    private void OpenPlayback()
    {
        if (Session?.Provider is null) { Say("load the game first."); return; }
        if (SelectedRows.Count != 1 || CurrentRow is not { } row) { Say("select one sound of the event first."); return; }
        PlaybackWindowFor(row).Show(this);
    }

    /// <summary>The render harness: the same window, for a row.</summary>
    internal PlaybackWindow PlaybackWindowFor(SoundRow row) => new(this, new SoundRow
    {
        // An added sound's row stands for the event it is on, not for a sound of the game's.
        Bank = row.Bank, EventHash = row.EventHash, EventName = row.EventName, MediaId = IsAddedRow(row) ? 0 : row.MediaId,
        Codec = row.Codec, Kind = row.Kind,
    });
}
