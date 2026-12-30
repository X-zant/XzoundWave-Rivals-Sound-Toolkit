using System.IO;

namespace MRAudioKit;

/// <summary>
/// Where a builder gets the .bnk it is about to modify.
///
/// Normally that is the game's own file. When a mod for that .bnk is loaded it is the
/// mod's bytes instead, so a build layers onto what the mod already changed rather than
/// silently throwing it away. Everything downstream is unchanged: a .bnk is a .bnk, and
/// the builders never cared where the bytes came from.
///
/// Keyed by stem (<c>bnk_vo_1029001</c>) and language folder: a voice bank ships once per
/// language under one name, and an English mod's copy is not a base for the Japanese one.
/// A bank that never said its language (a bare .bnk) stands for the open language's.
/// </summary>
public sealed class BankBase
{
    private readonly Dictionary<string, byte[]> _byStem;
    private readonly Dictionary<string, byte[]> _byLanguage = new(StringComparer.OrdinalIgnoreCase);

    public BankBase(IEnumerable<KeyValuePair<string, byte[]>> overrides = null)
    {
        _byStem = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in overrides ?? []) _byStem[kv.Key] = kv.Value;
    }

    /// <summary>Every bank the open mods hold, in every language they ship it in.</summary>
    public static BankBase Of(ModSet mods)
    {
        var made = new BankBase();
        foreach (var e in mods.AllLanguages)
            if (GameSession.LanguageOf(e.Bank.MountedAt) is { } l) made._byLanguage[$"{l}|{e.Stem}"] = e.Bank.Bytes;
            else made._byStem[e.Stem] = e.Bank.Bytes;
        return made;
    }

    private bool TryGet(GameSession session, string bankPath, out byte[] bytes)
    {
        var stem = Path.GetFileNameWithoutExtension(bankPath);
        var language = GameSession.LanguageOf(bankPath);
        if (language is not null && _byLanguage.TryGetValue($"{language}|{stem}", out bytes)) return true;
        bytes = null;
        return (language is null || session?.Provider is null || language.Equals(session.Language, StringComparison.OrdinalIgnoreCase)) &&
               _byStem.TryGetValue(stem, out bytes);
    }

    /// <summary>The game's own files, with nothing layered over them.</summary>
    public static readonly BankBase None = new();

    public int Count => _byStem.Count + _byLanguage.Count;

    /// <summary>
    /// The bytes to build from, or null when the path cannot be read at all -- callers
    /// skip that bank rather than failing the whole build over one unreadable file.
    /// </summary>
    public byte[] Read(GameSession session, string bankPath)
    {
        if (TryGet(session, bankPath, out var modded)) return modded;
        if (session?.Provider is null) return null;
        // Through the session, which resolves a path several containers ship to the copy
        // the engine loads. Asking the provider directly returns whichever container
        // registered the path first, so a build could rewrite a different copy of a bank
        // than the one whose rows the author was reading.
        var file = session.Bank(bankPath);
        file ??= session.EngineFile(bankPath);
        if (file is null) return null;
        try { return file.Read(); } catch { return null; }
    }

    /// <summary>Which of these paths this overlay supplies, for a line in a log.</summary>
    public IEnumerable<string> Covering(IEnumerable<string> bankPaths) =>
        bankPaths.Where(p => TryGet(null, p, out _));
}
