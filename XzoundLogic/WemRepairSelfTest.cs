using System.Buffers.Binary;
using System.IO;

using Xzound;

namespace MRAudioKit;

/// <summary>
/// XzoundWave --wemrepair [mod.pak]: the Vorbis header fields that used to be written as
/// zero, now derived the way the game derives them, and the repair of files older builds
/// wrote.
///
/// Older builds stamped every file with codebook hash 0, the field the game's own files
/// fill with the FNV-1 of their setup packet. A user's mod mixing mono and stereo files
/// under that one hash distorted in game and then crashed it, while each file decoded
/// cleanly offline. So the derivation is checked first on the game's own files, which is
/// what makes it the game's rather than ours; then on fresh encodes; then the repair turns
/// an older file into exactly what the encoder writes now. Given a mod, it also repairs
/// that mod as opened and checks every one of our files in it, with the audio untouched.
/// </summary>
public static class WemRepairSelfTest
{
    public static int Run(string modPath = null)
    {
        void W(string s) => Console.WriteLine(s);
        var fails = 0;
        void Check(string what, bool ok, string detail = null)
        {
            W($"  {(ok ? "ok  " : "FAIL")}  {what}" + (detail is null ? "" : $"   {detail}"));
            if (!ok) fails++;
        }

        var settings = Settings.Load();
        settings.AutoDetect();
        var session = new GameSession();
        session.Mount(settings, _ => { });

        // ---- the game's own files ------------------------------------------------------
        W("the game's files: their hash and granule fields are what their data derives to");
        const string root = "Marvel/Content/WwiseAudio/Media/";
        var keys = session.Provider.Files.Keys
            .Where(k => k.EndsWith(".wem", StringComparison.OrdinalIgnoreCase) && k.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        int read = 0, derived = 0, untouched = 0;
        var hashes = new HashSet<uint>();
        string firstProblem = null;
        // A stride across the sorted list reaches every folder, both rates and both languages.
        for (var i = 0; i < keys.Count && read < 600; i += Math.Max(1, keys.Count / 600))
        {
            byte[] w;
            try { w = session.Provider.Files[keys[i]].Read(); } catch { continue; }
            if (w.Length < 22 || BinaryPrimitives.ReadUInt16LittleEndian(w.AsSpan(20)) != 0xFFFF) continue;
            var problem = XzoundCore.HeaderProblem(w);
            if (problem?.StartsWith("not a Wwise", StringComparison.Ordinal) == true) continue;
            read++;
            if (problem is null) derived++; else firstProblem ??= $"{Path.GetFileName(keys[i])}: {problem}";
            if (ReferenceEquals(XzoundCore.Repair(w), w)) untouched++;
            hashes.Add(Hash(w));
        }
        Check("FNV-1 of the setup and decoded-minus-frames match every sampled game file", read >= 300 && derived == read,
              $"{derived}/{read}{(firstProblem is null ? "" : "; " + firstProblem)}");
        Check("the game ships more than one setup, each with its own hash", hashes.Count >= 2 && !hashes.Contains(0),
              string.Join(", ", hashes.Select(h => h.ToString("X8"))));
        Check("repair leaves every game file alone", untouched == read, $"{untouched}/{read}");

        // ---- fresh encodes ---------------------------------------------------------------
        W("");
        W("fresh encodes");
        var made = new List<(string Name, byte[] Wem)>();
        foreach (var (rate, channels) in new[] { (48000, 1), (48000, 2), (44100, 2), (22050, 1) })
        {
            var wem = XzoundCore.Encode(Tone(rate, channels, 1.6));
            made.Add(($"{channels}ch {rate}", wem));
            var ext = wem.AsSpan(38, 48);
            var data = wem.Length - 118;
            var frames = BinaryPrimitives.ReadUInt32LittleEndian(ext[0x06..]);
            var avg = BinaryPrimitives.ReadUInt32LittleEndian(wem.AsSpan(28));
            Check($"{channels}ch {rate}: header fields are the derived ones", XzoundCore.HeaderProblem(wem) is null, XzoundCore.HeaderProblem(wem));
            Check($"{channels}ch {rate}: decoder memory is reserved", BinaryPrimitives.ReadUInt32LittleEndian(ext[0x22..]) > 16080 &&
                  BinaryPrimitives.ReadUInt32LittleEndian(ext[0x26..]) > 16560);
            Check($"{channels}ch {rate}: the data rate is bytes per second", avg == (uint)((long)data * rate / frames), $"{avg} B/s");
            Check($"{channels}ch {rate}: repair leaves it alone", ReferenceEquals(XzoundCore.Repair(wem), wem));
        }
        var ours = made.Select(m => Hash(m.Wem)).ToList();
        Check("each setup gets its own hash, none shared with the game's", ours.Distinct().Count() == ours.Count && !ours.Any(hashes.Contains),
              string.Join(", ", made.Select(m => $"{m.Name} {Hash(m.Wem):X8}")));

        // ---- older files --------------------------------------------------------------------
        W("");
        W("a file an older build wrote");
        // What the encoder wrote before v1.1.3, from the same audio: the five fields zero, the
        // input's frame count (more than the packets hold) and the data rate computed in 32 bits.
        var (name, now) = made[1];
        const int inputFrames = 48000 * 16 / 10;
        Check("a fresh encode declares no more frames than its packets hold",
              BinaryPrimitives.ReadUInt32LittleEndian(now.AsSpan(38 + 0x06)) <= inputFrames && XzoundCore.HeaderProblem(now) is null,
              $"{BinaryPrimitives.ReadUInt32LittleEndian(now.AsSpan(38 + 0x06))} of {inputFrames} input frames");
        var old = (byte[])now.Clone();
        foreach (var (at, size) in new[] { (0x14, 2), (0x20, 2), (0x22, 4), (0x26, 4), (0x2a, 4) })
            old.AsSpan(38 + at, size).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(old.AsSpan(38 + 0x06), inputFrames);
        BinaryPrimitives.WriteUInt32LittleEndian(old.AsSpan(28), unchecked((uint)((old.Length - 118) * 48000 / inputFrames)));
        Check("it is recognised as one", XzoundCore.HeaderProblem(old) is not null, XzoundCore.HeaderProblem(old));
        var repaired = XzoundCore.Repair(old);
        Check($"repair makes it exactly what the encoder writes now ({name})", repaired.AsSpan().SequenceEqual(now),
              $"{repaired.Length:N0} B");

        // What v1.1.3 wrote: the derived hash and decoder memory, but still the input's frame count.
        var v113 = (byte[])now.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(v113.AsSpan(38 + 0x06), inputFrames);
        v113.AsSpan(38 + 0x14, 2).Clear();
        v113.AsSpan(38 + 0x20, 2).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(v113.AsSpan(28), (uint)((long)(v113.Length - 118) * 48000 / inputFrames));
        Check("a v1.1.3 file, claiming frames its packets do not hold, is recognised", XzoundCore.HeaderProblem(v113) is not null,
              XzoundCore.HeaderProblem(v113));
        Check("and repaired to exactly what the encoder writes now", XzoundCore.Repair(v113).AsSpan().SequenceEqual(now));
        var bankPath = session.Bank("Marvel/Content/WwiseAudio/bnk_sfx_1053001.bnk") is { } bankFile ? bankFile.Read() : null;
        if (bankPath is not null)
        {
            var bank = HircBank.Parse("bnk_sfx_1053001", bankPath);
            var id = bank.Media[0].Id;
            var built = HircBank.Parse("b", BnkBuilder.Build(bankPath, new Dictionary<uint, byte[]> { [id] = old }).Bytes);
            Check("a bank built with it carries it repaired", built.MediaBytes(id).AsSpan().SequenceEqual(now));
            Check("a game bank needs no repair", ReferenceEquals(BnkBuilder.RepairMedia(bankPath), bankPath));
        }
        else Check("Emma Frost's SFX bank to build with", false, "not found");

        // ---- a real mod ------------------------------------------------------------------
        if (!string.IsNullOrEmpty(modPath))
        {
            W("");
            W($"a mod: {Path.GetFileName(modPath)}");
            var shipped = typeof(ModBank).GetMethod("OpenAsShipped", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [modPath, settings, true]) as ModBank.Opened;
            var opened = ModBank.Open(modPath, settings, withMedia: true);
            int oursBefore = 0, fixedNow = 0, sameAudio = 0, stillWrong = 0;
            foreach (var b in shipped!.Banks)
            {
                var before = HircBank.Parse("s", b.Bytes);
                var after = HircBank.Parse("o", opened.Banks.Single(x => x.MountedAt == b.MountedAt && x.Name == b.Name).Bytes);
                foreach (var m in before.Media)
                {
                    var was = before.MediaBytes(m.Id);
                    // An older build's file: one whose header its data does not bear out. The game's never are.
                    if (was.Length < 118 || XzoundCore.HeaderProblem(was) is not { } p || p.StartsWith("not a", StringComparison.Ordinal)) continue;
                    oursBefore++;
                    var now2 = after.MediaBytes(m.Id);
                    if (XzoundCore.HeaderProblem(now2) is null) fixedNow++; else stillWrong++;
                    if (now2.Length == was.Length && now2.AsSpan(86).SequenceEqual(was.AsSpan(86))) sameAudio++;
                }
                Check($"{b.Name}: the rest of the bank is as shipped",
                      before.Objects.Count == after.Objects.Count && before.Media.Select(x => x.Id).SequenceEqual(after.Media.Select(x => x.Id)));
            }
            Check("every file an older build wrote is repaired as the mod opens", oursBefore > 0 && fixedNow == oursBefore,
                  $"{fixedNow}/{oursBefore}, {stillWrong} still wrong");
            Check("the audio in each is untouched (hash and data chunks identical)", sameAudio == oursBefore, $"{sameAudio}/{oursBefore}");
            var setups = opened.Banks.SelectMany(b => { var h = HircBank.Parse("x", b.Bytes); return h.Media.Select(m => h.MediaBytes(m.Id)); })
                .Where(w => w.Length >= 118).Select(Hash).Distinct().ToList();
            Check("no file in the opened mod carries hash 0", !setups.Contains(0), $"{setups.Count} distinct hashes");
        }

        W("");
        W(fails == 0 ? "ALL CHECKS PASSED" : $"{fails} CHECK(S) FAILED");
        return fails == 0 ? 0 : 1;
    }

    private static uint Hash(byte[] wem) => BinaryPrimitives.ReadUInt32LittleEndian(wem.AsSpan(38 + 0x2a));

    /// <summary>A tone with a little noise under it, the same every run.</summary>
    private static WwiseWem.WavData Tone(int rate, int channels, double seconds)
    {
        var frames = (int)(rate * seconds);
        var pcm = new byte[frames * channels * 2];
        var rnd = new Random(rate + channels);
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < channels; c++)
            {
                var v = 0.3 * Math.Sin(2 * Math.PI * (220 + 110 * c) * i / rate) + 0.02 * (rnd.NextDouble() - 0.5);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((i * channels + c) * 2), (short)(v * 32767));
            }
        return new WwiseWem.WavData(rate, (short)channels, 16, pcm);
    }
}
