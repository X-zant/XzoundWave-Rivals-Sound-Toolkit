using System.IO;
using CUE4Parse.UE4.Wwise.Objects.HIRC.Containers;

namespace MRAudioKit;

/// <summary>
/// XzoundWave --leveltest: a level set on every Sound of a spread of the game's banks. Each reads
/// back at that level with nothing else in it changed, and going back to its own gives the
/// game's object byte for byte.
/// </summary>
public static class SoundLevelsSelfTest
{
    public static int Run()
    {
        var session = new GameSession();
        var settings = Settings.Load();
        settings.AutoDetect();
        session.Mount(settings, _ => { });
        var banks = session.Snapshot().Banks.Where((_, i) => i % 5 == 0).ToList();
        int sounds = 0, had = 0, fails = 0;
        var said = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.ForEach(banks, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, path =>
        {
            var bank = HircBank.Parse(Path.GetFileName(path), session.Bank(path).Read());
            foreach (var o in bank.Objects.Where(o => o.Node is HierarchySoundSfxVoice))
            {
                Interlocked.Increment(ref sounds);
                try
                {
                    var own = SoundLevels.VolumeOf((HierarchySoundSfxVoice)o.Node);
                    if (own != 0) Interlocked.Increment(ref had);
                    var loud = HircWriter.SoundAsIs(o.Body, HircLayout.Sound(o.Body, bank.Version), bank.Version, own + 12.04f);
                    var span = HircLayout.Sound(loud, bank.Version);
                    if (Math.Abs(SoundLevels.VolumeOf(span.Parsed) - own - 12.04f) > 0.005f) throw new InvalidDataException("reads back at another level");
                    if (!HircWriter.SoundAsIs(loud, span, bank.Version, own).AsSpan().SequenceEqual(o.Body))
                        throw new InvalidDataException("does not come back as the game has it");
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref fails);
                    if (said.Count < 8) said.Add($"  FAIL  {Path.GetFileName(path)} Sound {o.Id}: {ex.Message}");
                }
            }
        });
        foreach (var s in said) Console.WriteLine(s);
        Console.WriteLine($"  {sounds:N0} Sounds in {banks.Count} banks, {had} with a Volume of their own, {fails} failed");
        Console.WriteLine(fails == 0 && sounds > 0 ? "ALL CHECKS PASSED" : "CHECK(S) FAILED");
        return fails == 0 && sounds > 0 ? 0 : 1;
    }
}
