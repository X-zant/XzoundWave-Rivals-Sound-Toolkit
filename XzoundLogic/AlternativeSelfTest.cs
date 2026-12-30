using System.Buffers.Binary;
using CUE4Parse.UE4.Wwise.Objects.HIRC;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;
using Xzound;

namespace MRAudioKit;

/// <summary>
/// XzoundWave --alttest: alternatives (EventAlternative) against the game's own banks, no window.
///
/// The announcer's multi-kill lines are the case it was made for: each event plays one Sound,
/// in a mixer that lets one announcer line play at a time. An alternative puts that Sound in a
/// container with the new one, points the event at the container, and comes out again leaving
/// the bank byte for byte as the game ships it. An event that already plays a random container
/// takes the new Sound into it.
/// </summary>
public static partial class AlternativeSelfTest
{
    public static int Run()
    {
        void W(string s) => Console.WriteLine(s);
        var fails = 0;
        void Check(string what, bool ok, string detail = null)
        {
            W($"  {(ok ? "ok  " : "FAIL")}  {what}{(detail is null ? "" : "   " + detail)}");
            if (!ok) fails++;
        }

        var settings = Settings.Load();
        settings.AutoDetect();
        var session = new GameSession();
        session.Mount(settings, _ => { });
        if (session.Provider is null) { W("the game did not mount; set it up first"); return 2; }
        session.IndexBanks(_ => { });

        var sysPath = session.BankPaths.Where(p => p.EndsWith("/bnk_vo_system.bnk", StringComparison.OrdinalIgnoreCase))
                                       .OrderBy(p => GameSession.LanguageOf(p) == "English(US)" ? 0 : 1).First();
        var game = session.Bank(sysPath).Read();
        W($"{sysPath}");
        var template = EventAlternative.TransparentTemplate(
            new[] { sysPath }.Concat(session.BankPaths.Where(p => p != sysPath)).Take(400)
                             .Select(p => { try { return HircBank.Parse(System.IO.Path.GetFileName(p), session.Bank(p).Read()); } catch { return null; } })
                             .Where(b => b is not null),
            HircBank.Parse("v", game).Version);
        Check("a game random container that sets nothing of its own, to copy", template is not null, template is null ? null : $"container {template.Id}");
        if (template is null) return 1;

        var wemA = XzoundCore.Encode(Tone(48000, 2, 1.2, 330));
        var wemB = XzoundCore.Encode(Tone(48000, 2, 0.9, 440));

        // ---- the announcer's Double KO: a bare Sound ----
        const string evName = "vo_40170030_system_nm_ko_double_play";
        var ev = VoiceLine.Fnv(evName);
        var bank = HircBank.Parse("sys", game);
        var target = EventAlternative.TargetFor(bank, ev, out var why);
        Check($"{evName} plays a Sound an alternative can go beside", target is not null && bank.Nodes[target.Value] is HierarchySoundSfxVoice, why);
        if (target is null) return 1;
        var gameSound = target.Value;
        var mixer = ((HierarchySoundSfxVoice)bank.Nodes[gameSound]).BaseParams.DirectParentId;
        var mixerMax = ((HierarchyActorMixer)bank.Nodes[mixer]).BaseParams.AdvSettingsParams.MaxNumInstance;

        var idsA = EventLayer.Ids.For("alttest/a");
        var a = EventAlternative.Add(bank, ev, wemA, idsA, template);
        foreach (var l in a.Log) W("    " + l);
        var once = HircBank.Parse("check", bank.Write());
        var wrap = once.Nodes.GetValueOrDefault(EventAlternative.WrapId(gameSound)) as HierarchyRandomSequenceContainer;
        var play = ((HierarchyEvent)once.Nodes[ev]).EventActionIds.Select(x => once.Nodes[x]).OfType<HierarchyEventAction>()
                                                   .Single(x => x.EventActionType == CUE4Parse.UE4.Wwise.Enums.EAkActionType.Play);
        Check("the event's Play names the new container", wrap is not null && play.ReferencedId == wrap.Id);
        Check("the container holds the game's Sound and the new one, equal weights",
              wrap is not null && wrap.ChildIds.OrderBy(x => x).SequenceEqual(new[] { gameSound, idsA.SoundId }.OrderBy(x => x)) &&
              wrap.Playlist.Length == 2 && wrap.Playlist[0].Weight == wrap.Playlist[1].Weight);
        Check("the container sits in the Sound's mixer and sets nothing of its own",
              wrap is not null && wrap.BaseParams.DirectParentId == mixer && EventAlternative.Transparent(wrap));
        Check("the mixer holds the container where it held the Sound",
              ((HierarchyActorMixer)once.Nodes[mixer]).ChildIds.Contains(wrap?.Id ?? 0) && !((HierarchyActorMixer)once.Nodes[mixer]).ChildIds.Contains(gameSound));
        Check("the game's Sound and the new one are in the container",
              ((HierarchySoundSfxVoice)once.Nodes[gameSound]).BaseParams.DirectParentId == wrap?.Id &&
              ((HierarchySoundSfxVoice)once.Nodes[idsA.SoundId]).BaseParams.DirectParentId == wrap?.Id);
        Check("the mixer's one-line-at-a-time limit is left as it was", ((HierarchyActorMixer)once.Nodes[mixer]).BaseParams.AdvSettingsParams.MaxNumInstance == mixerMax,
              $"max {mixerMax}");
        Check("the new Sound's audio is in the bank", once.Media.Any(m => m.Id == idsA.MediaId) && once.MediaBytes(idsA.MediaId).Length == wemA.Length);
        var order = once.Objects.Select(o => o.Id).ToList();
        Check("children come before their container, the container before its mixer",
              order.IndexOf(gameSound) < order.IndexOf(wrap?.Id ?? 0) && order.IndexOf(idsA.SoundId) < order.IndexOf(wrap?.Id ?? 0) &&
              order.IndexOf(wrap?.Id ?? 0) < order.IndexOf(mixer));
        Check("the bank reads back as written", once.Write().AsSpan().SequenceEqual(bank.Write()));

        // ---- a second alternative: into the same container ----
        var idsB = EventLayer.Ids.For("alttest/b");
        var b = EventAlternative.Add(bank, ev, wemB, idsB, template);
        foreach (var l in b.Log) W("    " + l);
        var twice = HircBank.Parse("check", bank.Write());
        var wrap2 = (HierarchyRandomSequenceContainer)twice.Nodes[EventAlternative.WrapId(gameSound)];
        Check("a second alternative joins the same container", wrap2.ChildIds.Length == 3 && wrap2.Playlist.Length == 3 && b.Container == wrap2.Id);

        // ---- out again: the game's bank, exactly ----
        var outB = EventAlternative.TakeOut(bank, idsB.SoundId, idsB.MediaId, b.Container);
        var outA = EventAlternative.TakeOut(bank, idsA.SoundId, idsA.MediaId, a.Container);
        Check("both come out with their audio", outA?.Length == wemA.Length && outB?.Length == wemB.Length);
        Check("taking them out leaves the game's bank byte for byte", bank.Write().AsSpan().SequenceEqual(game));

        // Out in the order they went in, too.
        var bank2 = HircBank.Parse("sys", game);
        EventAlternative.Add(bank2, ev, wemA, idsA, template);
        EventAlternative.Add(bank2, ev, wemB, idsB, template);
        EventAlternative.TakeOut(bank2, idsA.SoundId, idsA.MediaId, EventAlternative.WrapId(gameSound));
        var mid = HircBank.Parse("check", bank2.Write());
        Check("with one taken out, the other still plays beside the game's Sound",
              mid.Nodes.GetValueOrDefault(EventAlternative.WrapId(gameSound)) is HierarchyRandomSequenceContainer m2 && m2.ChildIds.Length == 2);
        EventAlternative.TakeOut(bank2, idsB.SoundId, idsB.MediaId, EventAlternative.WrapId(gameSound));
        Check("and with both out, the game's bank byte for byte", bank2.Write().AsSpan().SequenceEqual(game));

        PlaybackChecks(session, sysPath, game, ev, gameSound, evName, wemA, wemB, template, Check);

        // ---- every announcer KO line takes one ----
        var ko = new[] { "double", "triple", "quadra", "penta", "ace", "hexa", "unstoppable" };
        var bank3 = HircBank.Parse("sys", game);
        var okAll = 0;
        foreach (var k in ko)
        {
            var e = bank3.Objects.FirstOrDefault(o => o.Node is HierarchyEvent && session.EventName(o.Id) is { } n &&
                                                       n.EndsWith($"_system_nm_ko_{k}_play", StringComparison.Ordinal));
            if (e is null) { W($"    no event for ko_{k}"); continue; }
            try { EventAlternative.Add(bank3, e.Id, wemA, EventLayer.Ids.For($"alttest/{k}"), template); okAll++; }
            catch (Exception ex) { W($"    ko_{k}: {ex.Message}"); }
        }
        Check("every multi-kill announcer line takes an alternative", okAll == ko.Length, $"{okAll}/{ko.Length}");
        Check("the bank with all of them reads back", HircBank.Parse("check", bank3.Write()).Write().AsSpan().SequenceEqual(bank3.Write()));

        // ---- an event that plays a game random container ----
        var uiPath = session.BankPaths.First(p => System.IO.Path.GetFileName(p).Equals("bnk_ui_battle.bnk", StringComparison.OrdinalIgnoreCase));
        var uiGame = session.Bank(uiPath).Read();
        var ui = HircBank.Parse("ui", uiGame);
        var cEvent = ui.Objects.Where(o => o.Node is HierarchyEvent).Select(o => o.Id)
                       .FirstOrDefault(e => EventAlternative.TargetFor(ui, e, out _) is { } t && ui.Nodes[t] is HierarchyRandomSequenceContainer);
        Check("bnk_ui_battle has an event that plays a random container", cEvent != 0, session.EventName(cEvent));
        if (cEvent != 0)
        {
            var c0 = (HierarchyRandomSequenceContainer)ui.Nodes[EventAlternative.TargetFor(ui, cEvent, out _)!.Value];
            var idsC = EventLayer.Ids.For("alttest/c");
            var added = EventAlternative.Add(ui, cEvent, wemA, idsC, template);
            var c1 = (HierarchyRandomSequenceContainer)HircBank.Parse("check", ui.Write()).Nodes[c0.Id];
            Check("the new Sound joins the game's container", added.Container == c0.Id && c1.ChildIds.Length == c0.ChildIds.Length + 1 &&
                                                               c1.Playlist.Length == c0.Playlist.Length + 1);
            EventAlternative.TakeOut(ui, idsC.SoundId, idsC.MediaId, added.Container);
            Check("and out again, the game's bank byte for byte", ui.Write().AsSpan().SequenceEqual(uiGame));
        }

        W(fails == 0 ? "ALL CHECKS PASSED" : $"{fails} CHECK(S) FAILED");
        return fails == 0 ? 0 : 1;
    }

    private static WwiseWem.WavData Tone(int rate, int channels, double seconds, double hz)
    {
        var frames = (int)(rate * seconds);
        var pcm = new byte[frames * channels * 2];
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < channels; c++)
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((i * channels + c) * 2),
                                                        (short)(0.3 * Math.Sin(2 * Math.PI * hz * i / rate) * 32767));
        return new WwiseWem.WavData(rate, (short)channels, 16, pcm);
    }
}
