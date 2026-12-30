using System.IO;
using CUE4Parse.UE4.Wwise.Objects.HIRC;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit;

/// <summary>
/// XzoundWave --addalt &lt;bank&gt; &lt;event&gt; &lt;outDir&gt; &lt;audio&gt; [&lt;audio&gt;...] [--name &lt;pak&gt;]:
/// alternatives to what an event plays (EventAlternative), the bank rebuilt and packed.
/// </summary>
public static class AlternativeVerb
{
    public static int Run(string bankName, string eventName, string outDir, IReadOnlyList<string> audio, string pakName)
    {
        void W(string s) => Console.WriteLine(s);
        var settings = Settings.Load();
        settings.AutoDetect();
        var session = new GameSession();
        session.Mount(settings, _ => { });
        if (session.Provider is null) { W("the game did not mount; set it up first"); return 2; }

        var stem = Path.GetFileNameWithoutExtension(bankName);
        var candidates = session.BankPaths.Where(p => Path.GetFileNameWithoutExtension(p).Equals(stem, StringComparison.OrdinalIgnoreCase)).ToList();
        var bp = candidates.FirstOrDefault(p => GameSession.LanguageOf(p) is null)
                 ?? candidates.FirstOrDefault(p => string.Equals(GameSession.LanguageOf(p), session.Language, StringComparison.OrdinalIgnoreCase));
        if (bp is null) { W($"no bank {stem} in this game"); return 2; }
        var stock = session.Bank(bp).Read();
        var bank = HircBank.Parse(Path.GetFileName(bp), stock);
        if (!bank.Write().AsSpan().SequenceEqual(stock)) { W($"{bp} does not round-trip; refusing to edit it"); return 1; }
        W(bp);

        var ev = VoiceLine.Fnv(eventName);
        var template = EventAlternative.TemplateIn(session, bank);
        var entries = new List<LayerManifest.Entry>();
        foreach (var a in audio)
        {
            var wem = PendingWem.ToWemBytes(a, out var reason);
            if (wem is null) { W($"could not use {a}: {reason}"); return 2; }
            var name = LayerBuild.NameFor(bank, $"{eventName}/alt/{Path.GetFileNameWithoutExtension(a)}",
                                          id => session.MediaBank.ContainsKey(id) || session.LooseMedia(id) is not null);
            EventAlternative.Added added;
            try { added = EventAlternative.Add(bank, ev, wem, EventLayer.Ids.For(name), template); }
            catch (InvalidDataException ex) { W("could not add the alternative: " + ex.Message); return 1; }
            W($"{Path.GetFileName(a)} -> {wem.Length:N0} B wem");
            foreach (var line in added.Log) W("  " + line);
            entries.Add(LayerManifest.Of(name, eventName, ev, added));
        }
        LayerManifest.Write(bank, LayerManifest.Read(bank), entries, bp, stock);

        var bytes = bank.Write();
        var check = HircBank.Parse("check", bytes);
        var ok = entries.All(e => check.Nodes.GetValueOrDefault(e.Container) is HierarchyRandomSequenceContainer c && c.ChildIds.Contains(e.SoundId) &&
                                  check.Media.Any(m => m.Id == e.MediaId));
        W($"  read back: {(ok ? "ok" : "FAIL")}");
        if (!ok) return 1;

        Directory.CreateDirectory(outDir);
        var dest = Path.Combine(outDir, bp.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllBytes(dest, bytes);
        W($"  {bp}: {stock.Length:N0} B -> {bytes.Length:N0} B");
        return VerbPak.Pack(outDir, pakName ?? $"XzoundAlt_{stem}{VerbPak.PatchSuffix}", [bp], W) ? 0 : 1;
    }
}
