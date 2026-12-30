using System.IO;
using CUE4Parse.UE4.Wwise.Enums;
using CUE4Parse.UE4.Wwise.Enums.Flags;
using CUE4Parse.UE4.Wwise.Objects.HIRC;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit;

/// <summary>
/// A sound added to an event as an alternative to what it plays: each time the event fires, Wwise
/// picks one of them, the game's or one of the author's.
///
/// An event whose Play points at a Sound has nothing to pick from, and the game's own data cannot
/// give it anything: a voice list in the announcer's data plays its entries one after another, and
/// the lookup behind a voice id returns one row. So the pick is made where Wwise makes it, in a
/// random container. The game's Sound goes into a new one (its id derived from the Sound's, so
/// every alternative on that Sound shares it), the author's Sound goes beside it, and the Play --
/// with any Stop, Pause or Resume that named the Sound -- points at the container. Every other
/// event that plays the Sound keeps playing it alone.
///
/// The container is a copy of one of the game's that sets nothing of its own: no level, no bus, no
/// effects, no playback limit, no positioning or aux override, random mode, plays once. Placed in
/// the Sound's mixer, it hands the mixer's settings down unchanged, so the Sound sounds as it did;
/// the author's Sound is a copy of the game's, its own level and routing included. The game's
/// containers avoid repeating the last sound picked, so two sounds take turns; three or more are
/// picked at random, never the same twice in a row. That is where an event starts, and
/// <see cref="EventPlayback"/> changes it.
///
/// An event that already plays a container gets the new Sound in that container instead.
/// </summary>
public static class EventAlternative
{
    /// <summary>The container that holds a game Sound and its alternatives.</summary>
    public static uint WrapId(uint soundId) => VoiceLine.Fnv($"xzoundwave/alternatives/{soundId}");

    /// <summary>What was added.</summary>
    /// <param name="Template">the game's object the alternative stands in for: the Sound, or the game's random container</param>
    /// <param name="Container">the container the new Sound is in: <see cref="WrapId"/> of the Sound, or the game's container</param>
    /// <param name="Copied">the game Sound the new one copies</param>
    public sealed record Added(EventLayer.Ids Ids, uint Template, uint Container, uint Copied, uint MixerId, List<string> Log);

    /// <summary>
    /// A random container that changes nothing about what plays inside it, so it can be put
    /// between a mixer and a Sound.
    /// </summary>
    public static bool Transparent(HierarchyRandomSequenceContainer c)
    {
        var b = c.BaseParams;
        return c.Mode.ToString() == "Random" && c.LoopCount == 1 &&
               (c.PlaylistFlags & EPlayListFlags.IsContinuous) == 0 &&
               (b.PropBundle.Props ?? []).Length == 0 && (b.PropBundle.PropRanges ?? []).Length == 0 &&
               (b.RtpcList ?? []).Length == 0 && (b.StateGroups ?? []).Length == 0 &&
               b.OverrideBusId == 0 && !b.OverrideFx && b.FxParams.Effects.Length == 0 && (b.FxChunks ?? []).Length == 0 &&
               !b.OverrideParentMetadataFlag && !b.PriorityOverrideParent &&
               b.AdvSettingsParams.MaxNumInstance == 0 && b.AdvSettingsParams.AdvSettingsFlags == 0 &&
               b.PositioningParams.BitsPositioning == 0 &&
               !(b.AuxParams is { } a && (EventLayer.SendsToAux(a) || a.OverrideGameAuxSends || a.OverrideUserAuxSends));
    }

    /// <summary>The first transparent random container in these banks of this version, as the game wrote it.</summary>
    public static HircObject TransparentTemplate(IEnumerable<HircBank> banks, uint version) =>
        banks.Where(b => b.Version == version)
             .SelectMany(b => b.Objects)
             .FirstOrDefault(o => o.Node is HierarchyRandomSequenceContainer c && Transparent(c) && c.ChildIds is { Length: > 0 });

    private static readonly Dictionary<uint, HircObject> TemplateByVersion = [];

    /// <summary>
    /// A transparent random container to copy for a bank: the bank's own first, then
    /// <paramref name="extra"/> (a bank's bytes, the game's), then the game's other banks of the
    /// same version, in the order the session lists them. Null when none has one.
    /// </summary>
    public static HircObject TemplateIn(GameSession session, HircBank bank, byte[] extra = null)
    {
        if (TransparentTemplate([bank], bank.Version) is { } own) return own;
        if (extra is not null && TransparentTemplate([HircBank.Parse("game", extra)], bank.Version) is { } fromExtra) return fromExtra;
        lock (TemplateByVersion)
        {
            if (TemplateByVersion.TryGetValue(bank.Version, out var cached)) return cached;
            if (session is null) return null;
            foreach (var bp in session.BankPaths)
            {
                HircBank b;
                try { b = HircBank.Parse(System.IO.Path.GetFileName(bp), session.Bank(bp).Read()); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { continue; }
                if (TransparentTemplate([b], bank.Version) is { } t) return TemplateByVersion[bank.Version] = t;
            }
            return null;
        }
    }

    /// <summary>
    /// What an alternative on this event stands in for: the Sound it plays (the game's, heard,
    /// in a mixer), the container this already put around such a Sound, or a random container of
    /// the game's it plays. Null, with the reason, when it plays none of them.
    /// </summary>
    public static uint? TargetFor(HircBank bank, uint startEvent, out string reason)
    {
        reason = null;
        if (bank.Nodes.GetValueOrDefault(startEvent) is not HierarchyEvent ev)
        {
            reason = $"{bank.Name} has no event {startEvent}";
            return null;
        }
        var played = ev.EventActionIds.Select(a => bank.Nodes.GetValueOrDefault(a))
                                      .OfType<HierarchyEventAction>().Where(a => a.EventActionType == EAkActionType.Play)
                                      .Select(a => a.ReferencedId).ToList();
        foreach (var id in played)
            switch (bank.Nodes.GetValueOrDefault(id))
            {
                case HierarchyRandomSequenceContainer c when IsWrap(bank, c):
                    return id;
                case HierarchySoundSfxVoice s when EventLayer.Heard(bank, s) &&
                                                   bank.Nodes.GetValueOrDefault(s.BaseParams.DirectParentId) is HierarchyActorMixer:
                    return id;
            }
        foreach (var id in played)
            if (bank.Nodes.GetValueOrDefault(id) is HierarchyRandomSequenceContainer c && GameContainerWhyNot(bank, c) is null)
                return id;
        var bits = played.Select(id => bank.Nodes.GetValueOrDefault(id) switch
        {
            HierarchySoundSfxVoice s when !EventLayer.IsAudio(s) => "a generated sound (a Wwise plugin, no audio)",
            HierarchySoundSfxVoice s when EventLayer.IsMuted(bank, s.Id) => "a sound the game has muted",
            HierarchySoundSfxVoice => "a sound that sits in no mixer",
            HierarchyRandomSequenceContainer c => GameContainerWhyNot(bank, c),
            HierarchyLayerContainer => "a layer container",
            HierarchySwitchContainer => "a switch container",
            _ => "music or another kind of object",
        }).Distinct().ToList();
        reason = bits.Count == 0 ? "this event plays nothing" : "it plays " + string.Join("; ", bits) + ", which an alternative cannot go beside";
        return null;
    }

    /// <summary>The container this put around a game Sound: it holds that Sound, and has the Sound's own <see cref="WrapId"/>.</summary>
    private static bool IsWrap(HircBank bank, HierarchyRandomSequenceContainer c) =>
        (c.ChildIds ?? []).Any(k => WrapId(k) == c.Id && bank.Nodes.GetValueOrDefault(k) is HierarchySoundSfxVoice);

    /// <summary>Why a game container cannot take an alternative; null when it can.</summary>
    private static string GameContainerWhyNot(HircBank bank, HierarchyRandomSequenceContainer c)
    {
        if (!(c.ChildIds ?? []).Select(k => bank.Nodes.GetValueOrDefault(k)).OfType<HierarchySoundSfxVoice>().Any(s => EventLayer.Heard(bank, s)))
            return "a random container whose sounds are muted or generated";
        return null;
    }

    /// <summary>
    /// Add an alternative to what <paramref name="startEvent"/> plays in this bank.
    /// </summary>
    /// <param name="template">a transparent random container of the game's (<see cref="TransparentTemplate"/>), copied when the event plays a bare Sound</param>
    public static Added Add(HircBank bank, uint startEvent, byte[] wem, EventLayer.Ids ids, HircObject template)
    {
        var log = new List<string>();
        var target = TargetFor(bank, startEvent, out var none)
                     ?? throw new InvalidDataException($"{bank.Name}: event {startEvent}: {none}");
        if (bank.Nodes.ContainsKey(ids.SoundId)) throw new InvalidDataException($"{bank.Name}: id {ids.SoundId} is taken");
        if (bank.Media.Any(m => m.Id == ids.MediaId)) throw new InvalidDataException($"{bank.Name}: media {ids.MediaId} is taken");

        HircObject containerObj;
        uint copied, mixerId, templateId;
        if (bank.Nodes[target] is HierarchySoundSfxVoice game)
        {
            // ---- a bare Sound: put it in a container of its own, the Play pointing at that ----
            var wrapId = WrapId(game.Id);
            if (bank.Nodes.ContainsKey(wrapId)) throw new InvalidDataException($"{bank.Name}: id {wrapId} is taken");
            if (template?.Node is not HierarchyRandomSequenceContainer tc || !Transparent(tc))
                throw new InvalidDataException("no random container of the game's that leaves its sounds as they are was found to copy");
            var tSpan = HircLayout.RandomContainer(template.Body, bank.Version);
            Reproduces(HircWriter.RandomContainer(template.Body, tSpan, bank.Version, tc.Id, tc.ChildIds,
                                                  [.. tc.Playlist.Select(p => (p.PlayId, p.Weight))]), template.Body, $"container {tc.Id}");
            var soundObj = bank.Objects.Single(o => o.Id == game.Id);
            var sSpan = HircLayout.Sound(soundObj.Body, bank.Version);
            Reproduces(HircWriter.SoundAsIs(soundObj.Body, sSpan, bank.Version), soundObj.Body, $"sound {game.Id}");
            mixerId = game.BaseParams.DirectParentId;
            var mixerObj = bank.Objects.Single(o => o.Id == mixerId);
            var mSpan = HircLayout.Mixer(mixerObj.Body, bank.Version);
            Reproduces(HircWriter.Mixer(mixerObj.Body, mSpan, bank.Version, mSpan.Parsed.ChildIds), mixerObj.Body, $"mixer {mixerId}");

            // Every action that names the Sound from an event that plays it here: Play, and Stop,
            // Pause, Resume, so what stopped the game's line stops whichever one is playing.
            var moved = ActionsOn(bank, game.Id, startEvent);
            foreach (var a in moved)
            {
                var aSpan = HircLayout.Action(a.Body, bank.Version);
                Reproduces(HircWriter.Action(a.Body, aSpan, bank.Version, a.Id, aSpan.Parsed.ReferencedId), a.Body, $"action {a.Id}");
            }

            // The game's Sound, in the container now.
            soundObj.Body = HircWriter.Sound(soundObj.Body, sSpan, bank.Version, game.Id, game.Source.SourceType, game.Source.SourceId,
                                             game.Source.InMemoryMediaSize, (byte)game.Source.BankSourceFlags, directParentId: wrapId);
            soundObj.Node = HircBank.ReadExact(soundObj.Type, soundObj.Body, bank.Version, "sound");
            bank.Nodes[game.Id] = soundObj.Node;

            // The container, where the Sound was in its mixer; one child for now.
            containerObj = new HircObject { RawType = template.RawType, Type = template.Type,
                Body = HircWriter.RandomContainer(template.Body, tSpan, bank.Version, wrapId, [game.Id], [(game.Id, 50000)],
                                                  directParentId: mixerId,
                                                  fields: HircWriter.ContainerFields.Of(tc) with { Avoid = 1, Random = EAkRandomMode.Normal, Transition = EAkTransitionMode.Disabled }) };
            containerObj.Node = HircBank.ReadExact(containerObj.Type, containerObj.Body, bank.Version, "container");
            var kids = mSpan.Parsed.ChildIds.Select(k => k == game.Id ? wrapId : k).OrderBy(x => x).ToArray();
            mixerObj.Body = HircWriter.Mixer(mixerObj.Body, mSpan, bank.Version, kids);
            mixerObj.Node = HircBank.ReadExact(mixerObj.Type, mixerObj.Body, bank.Version, "mixer");
            bank.Nodes[mixerId] = mixerObj.Node;
            // The Sound, then its container, where the container sorts among the mixer's children.
            bank.Objects.Remove(soundObj);
            bank.Nodes[wrapId] = containerObj.Node;
            bank.Objects.Add(containerObj);
            var at0 = SiblingSlot(bank, kids, wrapId, mixerObj);
            bank.Objects.Remove(containerObj);
            bank.Objects.InsertRange(at0, [soundObj, containerObj]);
            foreach (var a in moved) Point(bank, a, wrapId);

            log.Add($"put Sound {game.Id} (media {game.Source.SourceId}) in a random container of its own, {wrapId}, in mixer {mixerId}" +
                    $" (a copy of the game's container {tc.Id}, which sets nothing of its own)");
            log.Add($"{moved.Count} action(s) on Sound {game.Id} now name the container: {string.Join(", ", moved.Select(a => $"{((HierarchyEventAction)a.Node).EventActionType} {a.Id}"))}");
            copied = game.Id;
            templateId = game.Id;
        }
        else
        {
            // ---- a container: this one's, or the game's ----
            containerObj = bank.Objects.Single(o => o.Id == target);
            var c = (HierarchyRandomSequenceContainer)containerObj.Node;
            var cSpan = HircLayout.RandomContainer(containerObj.Body, bank.Version);
            Reproduces(HircWriter.RandomContainer(containerObj.Body, cSpan, bank.Version, c.Id, c.ChildIds,
                                                  [.. c.Playlist.Select(p => (p.PlayId, p.Weight))]), containerObj.Body, $"container {c.Id}");
            var wrapped = IsWrap(bank, c) ? c.ChildIds.First(k => WrapId(k) == c.Id) : (uint?)null;
            copied = wrapped ?? c.ChildIds.Select(k => bank.Nodes.GetValueOrDefault(k)).OfType<HierarchySoundSfxVoice>().First(s => EventLayer.Heard(bank, s)).Id;
            templateId = wrapped ?? c.Id;
            mixerId = c.BaseParams.DirectParentId;
            log.Add(wrapped is not null
                ? $"goes in container {c.Id} beside Sound {wrapped} and its other alternative(s)"
                : $"goes in the game's random container {c.Id}, copying its Sound {copied}");
        }

        // ---- the new Sound: a copy of the game's, its own audio, in the container ----
        var tSndObj = bank.Objects.Single(o => o.Id == copied);
        var tSnd = HircLayout.Sound(tSndObj.Body, bank.Version);
        var inMemory = bank.Nodes.Values.OfType<HierarchySoundSfxVoice>().FirstOrDefault(s => s.Source.SourceType == EAKBKSourceType.Data && EventLayer.IsAudio(s));
        var flags = inMemory is not null ? (byte)inMemory.Source.BankSourceFlags
                                         : (byte)(tSnd.Parsed.Source.BankSourceFlags & ~EBankSourceFlags.Prefetch);
        var sound = new HircObject { RawType = tSndObj.RawType, Type = tSndObj.Type,
            Body = HircWriter.Sound(tSndObj.Body, tSnd, bank.Version, ids.SoundId, EAKBKSourceType.Data, ids.MediaId, (uint)wem.Length, flags,
                                    directParentId: containerObj.Id) };
        sound.Node = HircBank.ReadExact(sound.Type, sound.Body, bank.Version, "alternative sound");
        bank.AddMedia(ids.MediaId, wem);

        var cs = HircLayout.RandomContainer(containerObj.Body, bank.Version);
        var cNode = (HierarchyRandomSequenceContainer)containerObj.Node;
        var w = cNode.Playlist.Where(p => p.PlayId == copied).Select(p => p.Weight).FirstOrDefault(50000);
        var children = cNode.ChildIds.Append(ids.SoundId).OrderBy(x => x).ToArray();
        var list = cNode.Playlist.Select(p => (p.PlayId, p.Weight)).Append((ids.SoundId, w)).ToList();
        containerObj.Body = HircWriter.RandomContainer(containerObj.Body, cs, bank.Version, cNode.Id, children, list);
        containerObj.Node = HircBank.ReadExact(containerObj.Type, containerObj.Body, bank.Version, "container");
        bank.Nodes[containerObj.Id] = containerObj.Node;
        // Children first, in id order, then their container.
        var next = children.Where(k => k > ids.SoundId).Cast<uint?>().FirstOrDefault();
        var at = next is { } n ? bank.SubtreeStart(n) : bank.Objects.IndexOf(containerObj);
        bank.Objects.Insert(at, sound);
        bank.Nodes[ids.SoundId] = sound.Node;

        log.Add($"added Sound {ids.SoundId} with media {ids.MediaId} ({wem.Length:N0} B), a copy of Sound {copied}; " +
                EventPlayback.Read((HierarchyRandomSequenceContainer)containerObj.Node).Said());
        return new Added(ids, templateId, containerObj.Id, copied, mixerId, log);
    }

    /// <summary>
    /// An alternative taken out again: its Sound and medium, its place in its container, and --
    /// when that leaves the game's Sound alone in the container this made -- the container,
    /// with the Sound back in its mixer and every action that named the container naming the
    /// Sound again. Returns its audio, or null when the bank does not hold that alternative.
    /// </summary>
    public static byte[] TakeOut(HircBank bank, uint soundId, uint mediaId, uint containerId)
    {
        var sound = bank.Objects.FirstOrDefault(o => o.Id == soundId && o.Node is HierarchySoundSfxVoice s && s.Source.SourceId == mediaId);
        var containerObj = bank.Objects.FirstOrDefault(o => o.Id == containerId && o.Node is HierarchyRandomSequenceContainer c &&
                                                            (c.ChildIds ?? []).Contains(soundId));
        if (sound is null || containerObj is null) return null;
        var wem = bank.Media.Any(m => m.Id == mediaId) ? bank.MediaBytes(mediaId) : null;
        var c = (HierarchyRandomSequenceContainer)containerObj.Node;
        var span = HircLayout.RandomContainer(containerObj.Body, bank.Version);
        var kids = c.ChildIds.Where(k => k != soundId).ToArray();
        var game = kids.Length == 1 && WrapId(kids[0]) == c.Id && bank.Nodes.GetValueOrDefault(kids[0]) is HierarchySoundSfxVoice g ? g : null;
        if (game is null)
        {
            containerObj.Body = HircWriter.RandomContainer(containerObj.Body, span, bank.Version, c.Id, kids,
                                                           [.. c.Playlist.Where(p => p.PlayId != soundId).Select(p => (p.PlayId, p.Weight))]);
            containerObj.Node = HircBank.ReadExact(containerObj.Type, containerObj.Body, bank.Version, "container");
            bank.Nodes[c.Id] = containerObj.Node;
        }
        else
        {
            // The game's Sound alone again: back where it was, as it was.
            var mixerId = c.BaseParams.DirectParentId;
            var soundObj = bank.Objects.Single(o => o.Id == game.Id);
            var sSpan = HircLayout.Sound(soundObj.Body, bank.Version);
            soundObj.Body = HircWriter.Sound(soundObj.Body, sSpan, bank.Version, game.Id, game.Source.SourceType, game.Source.SourceId,
                                             game.Source.InMemoryMediaSize, (byte)game.Source.BankSourceFlags, directParentId: mixerId);
            soundObj.Node = HircBank.ReadExact(soundObj.Type, soundObj.Body, bank.Version, "sound");
            bank.Nodes[game.Id] = soundObj.Node;
            if (bank.Objects.FirstOrDefault(o => o.Id == mixerId && o.Node is HierarchyActorMixer) is { } mixerObj)
            {
                var mSpan = HircLayout.Mixer(mixerObj.Body, bank.Version);
                mixerObj.Body = HircWriter.Mixer(mixerObj.Body, mSpan, bank.Version,
                                                 [.. mSpan.Parsed.ChildIds.Select(k => k == c.Id ? game.Id : k).OrderBy(x => x)]);
                mixerObj.Node = HircBank.ReadExact(mixerObj.Type, mixerObj.Body, bank.Version, "mixer");
                bank.Nodes[mixerId] = mixerObj.Node;
            }
            foreach (var a in bank.Objects.Where(o => o.Node is HierarchyEventAction ea && ea.ReferencedId == c.Id).ToList())
                Point(bank, a, game.Id);
            bank.Objects.Remove(containerObj);
            bank.Nodes.Remove(c.Id);
            if (bank.Nodes.GetValueOrDefault(mixerId) is HierarchyActorMixer m)
            {
                bank.Objects.Remove(soundObj);
                bank.Objects.Insert(SiblingSlot(bank, m.ChildIds, game.Id, bank.Objects.Single(o => o.Id == mixerId)), soundObj);
            }
        }
        bank.Objects.Remove(sound);
        bank.Nodes.Remove(soundId);
        if (wem is not null) bank.RemoveMedia(mediaId);
        return wem;
    }

    /// <summary>The Play, Stop, Pause and Resume actions on this object made by events in the bank; at least the start event's Play.</summary>
    private static List<HircObject> ActionsOn(HircBank bank, uint id, uint startEvent)
    {
        var start = (HierarchyEvent)bank.Nodes[startEvent];
        var actions = bank.Objects.Where(o => o.Node is HierarchyEventAction a && a.ReferencedId == id && !a.IsBus &&
                                              a.EventActionType is EAkActionType.Play or EAkActionType.Stop or EAkActionType.Pause or EAkActionType.Resume)
                                  .ToList();
        // A Play from another event keeps playing the game's Sound alone; that event is not the one asked for.
        actions.RemoveAll(a => ((HierarchyEventAction)a.Node).EventActionType == EAkActionType.Play && !start.EventActionIds.Contains(a.Id));
        return actions;
    }

    /// <summary>
    /// Where a child's subtree goes among its mixer's: before the next sibling's by id, or
    /// directly before the mixer when it sorts last (banks lay a hierarchy out post-order).
    /// </summary>
    private static int SiblingSlot(HircBank bank, uint[] siblings, uint child, HircObject mixerObj)
    {
        var next = siblings.Where(k => k > child && bank.Nodes.ContainsKey(k)).OrderBy(k => k).Cast<uint?>().FirstOrDefault();
        return next is { } n ? bank.SubtreeStart(n) : bank.Objects.IndexOf(mixerObj);
    }

    private static void Point(HircBank bank, HircObject a, uint target)
    {
        var span = HircLayout.Action(a.Body, bank.Version);
        a.Body = HircWriter.Action(a.Body, span, bank.Version, a.Id, target);
        a.Node = HircBank.ReadExact(a.Type, a.Body, bank.Version, "action");
        bank.Nodes[a.Id] = a.Node;
    }

    private static void Reproduces(byte[] written, byte[] game, string what)
    {
        if (!written.AsSpan().SequenceEqual(game))
            throw new InvalidDataException($"the writer does not reproduce the game's {what}; refusing to write a new one from it");
    }
}
