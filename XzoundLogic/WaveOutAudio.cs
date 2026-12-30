#if WINDOWS
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MRAudioKit;

/// <summary>
/// The Windows output: WaveOut, and WASAPI when WaveOut has no device to give.
///
/// NAudio rather than WPF's MediaPlayer: MediaPlayer is a front end for Windows Media
/// Player, so on an edition without Media Features -- an N build, or one where they
/// have been turned off -- it opens the file, reports nothing, and plays silence. That
/// is indistinguishable from a broken decoder, and it is what a tester hit on a machine
/// where every other check came back clean.
///
/// WaveOut stays first because it is what has always worked. It fails with BadDeviceId
/// when Windows has no default device to map to, so each device is then tried by number,
/// and after those WASAPI, which finds its devices without going through WinMM.
/// </summary>
public sealed class WaveOutAudio : IAudioOutput
{
    private IWavePlayer _out;
    private bool _stoppedOnPurpose;

    public event Action Finished;
    public event Action<string> Failed;

    /// <summary>Set by a check that wants the fallback on a machine where WaveOut works.</summary>
    internal static bool SkipWaveOut { get; set; }

    /// <summary>What the last clip was opened on, for the play test.</summary>
    internal static string OpenedOn { get; private set; }

    public void Play(ISampleProvider source)
    {
        Release();
        try
        {
            _out = Open(source.ToWaveProvider(), out var on, out var tried);
            if (_out is null) throw new InvalidOperationException(NoDevice(tried));
            OpenedOn = on;
            _out.PlaybackStopped += (_, e) =>
            {
                if (e.Exception is not null) Failed?.Invoke(e.Exception.Message);
                // Stopping on purpose is not the end of a clip, and must not advance
                // an autoplay run to the next one.
                if (!_stoppedOnPurpose) Finished?.Invoke();
            };
            _stoppedOnPurpose = false;
            _out.Play();
        }
        catch (Exception ex)
        {
            Release();
            Failed?.Invoke(ex.Message);
            // A clip that cannot play must still advance, or one bad file stalls a run.
            Finished?.Invoke();
        }
    }

    /// <summary>
    /// The first output that opens, or null with what each attempt said. Opening reads
    /// nothing from the source, so a failed attempt costs the next one no audio.
    /// </summary>
    private static IWavePlayer Open(IWaveProvider source, out string on, out List<string> tried)
    {
        var said = new List<string>();
        IWavePlayer Try(string name, Func<IWavePlayer> make)
        {
            IWavePlayer player = null;
            try
            {
                player = make();
                player.Init(source);
                return player;
            }
            catch (Exception ex)
            {
                try { player?.Dispose(); } catch { }
                said.Add($"{name}: {ex.Message}");
                return null;
            }
        }

        tried = said;
        if (!SkipWaveOut)
        {
            on = "WaveOut, default device";
            if (Try(on, () => new WaveOut { DeviceNumber = -1 }) is { } mapped) return mapped;
            for (var i = 0; i < WaveOut.DeviceCount; i++)
            {
                var n = i;
                on = $"WaveOut, device {n}";
                if (Try(on, () => new WaveOut { DeviceNumber = n }) is { } numbered) return numbered;
            }
        }

        on = "WASAPI, default device";
        if (Try(on, () => new WasapiOut(AudioClientShareMode.Shared, 200)) is { } wasapi) return wasapi;
        foreach (var device in Endpoints(DeviceState.Active))
        {
            on = "WASAPI, " + device.FriendlyName;
            if (Try(on, () => new WasapiOut(device, AudioClientShareMode.Shared, true, 200)) is { } endpoint) return endpoint;
        }
        on = null;
        return null;
    }

    private static List<MMDevice> Endpoints(DeviceState state)
    {
        try
        {
            using var all = new MMDeviceEnumerator();
            return [.. all.EnumerateAudioEndPoints(DataFlow.Render, state)];
        }
        catch { return []; }
    }

    private static string NoDevice(List<string> tried) =>
        (Endpoints(DeviceState.Active).Count == 0
            ? "Windows has no active sound output. Connect or switch on headphones or speakers, then pick them in " +
              "Windows Settings > System > Sound > Output."
            : "Windows lists a sound output but would not open it. Pick it again in Windows Settings > System > " +
              "Sound > Output, or restart the \"Windows Audio\" service.") +
        (tried.Count > 0 ? $" ({tried[0]})" : "");

    /// <summary>
    /// Whether sound is coming out right now. Polling this is how a headless check can
    /// watch a clip through: PlaybackStopped is posted to the synchronization context
    /// that created the player, so a caller blocking that thread never sees the event.
    /// </summary>
    public bool IsPlaying => _out?.PlaybackState == PlaybackState.Playing;

    public void Stop()
    {
        _stoppedOnPurpose = true;
        try { _out?.Stop(); } catch { }
    }

    /// <summary>Opened and closed again without playing: a device being listed does not mean it opens.</summary>
    public string Problem()
    {
        try
        {
            using var player = Open(Silence(), out _, out var tried);
            return player is null ? NoDevice(tried) : null;
        }
        catch (Exception ex) { return "could not query audio output: " + ex.Message; }
    }

    public string Summary()
    {
        var lines = new List<string>();
        try
        {
            using var player = Open(Silence(), out var on, out var tried);
            lines.Add(player is null ? "NOTHING OPENS" : "opens on " + on);
            lines.AddRange(tried.Select(t => "failed: " + t));
        }
        catch (Exception ex) { lines.Add("unknown: " + ex.Message); }
        try
        {
            lines.Add($"WaveOut lists {WaveOut.DeviceCount} device(s)");
            for (var i = 0; i < WaveOut.DeviceCount; i++)
                lines.Add($"  {i}: {WaveOut.GetCapabilities(i).ProductName}");
        }
        catch (Exception ex) { lines.Add("WaveOut devices unknown: " + ex.Message); }
        var states = DeviceState.Active | DeviceState.Disabled | DeviceState.Unplugged;
        var endpoints = Endpoints(states);
        lines.Add($"Windows lists {endpoints.Count} output(s)");
        foreach (var e in endpoints)
            try { lines.Add($"  {e.State}: {e.FriendlyName}"); }
            catch { lines.Add("  (one that cannot be read)"); }
        return string.Join(Environment.NewLine + new string(' ', 16), lines);
    }

    private static IWaveProvider Silence() => new SilenceProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));

    private void Release()
    {
        _stoppedOnPurpose = true;
        try { _out?.Stop(); } catch { }
        try { _out?.Dispose(); } catch { }
        _out = null;
    }

    public void Dispose() => Release();
}
#endif
