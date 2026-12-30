using Avalonia.Controls;

namespace MRAudioKit.UI;

/// <summary>
/// The voices that are no hero's: announcers, map voices, bosses, NPCs. Each of their lines is one
/// event the game asks for by id, so there is no draw to join: a file replaces the line, or joins
/// what its event plays, in the way set on the right (<see cref="PlaybackPanel"/>).
/// </summary>
public partial class VoiceLinesWindow
{
    /// <summary>One line of such a voice, where the list shows it.</summary>
    internal sealed record SpokenLine(VoiceSpeaker.Line Line);

    private async Task ReadSpeakers()
    {
        var session = Session;
        if (session?.Provider is null) return;
        try
        {
            var found = await Task.Run(() => VoiceSpeaker.Discover(session, _sets, new VoiceMedia(session, session.Language).OfOthers()));
            if (!ReferenceEquals(session, Session)) return;
            _speakers = found;
            RefreshSetFilter();
        }
        catch (Exception ex) { Status.Text = $"could not read the announcers' lines: {ex.Message}"; }
    }

    private VoiceMedia.Clip ClipOf(SpokenLine s) =>
        _clips.TryGetValue(VoiceMedia.Others, out var map) ? map.GetValueOrDefault(s.Line.EventId) : null;

    /// <summary>The project's files on a line's event.</summary>
    private List<ProjectLayer> AlternativesOf(VoiceSpeaker.Line l) =>
        Project.Layers.Where(x => x.Event == l.EventId).ToList();

    /// <summary>What the project's rule makes of one of a line's sounds, in a word or two.</summary>
    private string PlaysTag(uint eventId, uint sound, bool isTemplate)
    {
        var rule = Project.Playbacks.FirstOrDefault(p => p.Event == eventId);
        var item = rule?.Rule.Items.FirstOrDefault(i => i.Sound == (isTemplate ? rule.Template : sound));
        return item is { Chance: <= 0 } ? "left out" : null;
    }

    private bool Hit(VoiceSpeaker.Line l) => Sought.Length == 0 || Hit(l.Subtitle) || Hit(l.Moment) || Hit(l.Event);

    private void RefreshCategories()
    {
        _quiet = true;
        Triggers.Items.Clear();
        var lines = _speaker.Lines.Where(Hit).ToList();
        int Yours(IEnumerable<VoiceSpeaker.Line> of) => of.Sum(l => AlternativesOf(l).Count);
        Triggers.Items.Add(TriggerItem("All lines", lines.Count, Yours(lines), null, "Everything this voice says."));
        foreach (var g in lines.GroupBy(l => l.Category))
            Triggers.Items.Add(TriggerItem(g.Key, g.Count(), Yours(g), g.Key, g.Key));
        var at = Triggers.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag as string == _category);
        if (at is null) _category = null;
        Triggers.SelectedItem = at ?? Triggers.Items[0];
        _quiet = false;
    }

    private void ListSpoken(Action<ListBoxItem> add)
    {
        MomentName.Text = _category ?? _speaker.Label;
        MomentNote.Text = "The game plays each of these on its own. Replace one, or add files and choose how they play together.";
        foreach (var l in _speaker.Lines.Where(l => (_category is null || l.Category == _category) && Hit(l)))
        {
            var spoken = new SpokenLine(l);
            var clip = ClipOf(spoken);
            var says = l.Subtitle.Length > 0;
            var yours = AlternativesOf(l);
            add(LineRow(spoken, says ? l.Subtitle : l.Moment, false, says ? l.Moment : null,
                        clip is not null && PlaysTag(l.EventId, 0, true) is { } off ? off
                        : clip is not null && StagedOn(clip.MediaId) is not null ? "replaced" : yours.Count > 0 ? $"one of {yours.Count + 1}" : "",
                        Palette.TagGreen, clip is not null));
            foreach (var y in yours)
            {
                var file = StagedOn(y.MediaId);
                var row = LineRow(y, file?.FileName ?? "(no audio yet)", file is null, null,
                                  PlaysTag(l.EventId, y.Ids.SoundId, false) ?? (y.Alternative ? "yours" : "plays along"), Palette.TagPurple, file is not null);
                row.Padding = new Avalonia.Thickness(36, 3, 8, 3);
                add(row);
            }
        }
    }

    /// <summary>A file that joins what a line's event plays; asks for one when none is given.</summary>
    /// <returns>whether it was added; the status line says why not</returns>
    internal async Task<bool> TakeTurns(SpokenLine s, string path)
    {
        if (ClipOf(s) is not { } clip) { Status.Text = "the game has no audio for this line, so nothing can be added to it."; return false; }
        var before = AlternativesOf(s.Line).Count;
        var row = new SoundRow
        {
            Bank = System.IO.Path.GetFileNameWithoutExtension(clip.Bank), EventHash = s.Line.EventId, EventName = _owner.CurrentSession.EventName(s.Line.EventId),
            MediaId = clip.MediaId, Codec = "VORBIS", Kind = "VO",
        };
        await _owner.AddAlternativeTo(row, path);
        var added = AlternativesOf(s.Line).Count > before;
        AlternativesChanged();
        Status.Text = added ? "Added. Build mod in the main window puts it in the game." : _owner.SaidLast;
        return added;
    }

    private void RemoveAlternative(ProjectLayer l)
    {
        _owner.RemoveLayers([l.MediaId]);
        AlternativesChanged();
        Status.Text = "Removed.";
    }

    private void AlternativesChanged()
    {
        RefreshSetFilter();
        RefreshTriggers();
        RefreshLines();
        Compose();
    }

    private void ComposeSpoken(SpokenLine s)
    {
        var clip = ClipOf(s);
        var yours = AlternativesOf(s.Line);
        ComposerBody.Children.Add(Title(s.Line.Subtitle.Length > 0 ? s.Line.Subtitle : s.Line.Moment));
        ComposerBody.Children.Add(Muted($"{_speaker.Label}  ·  {s.Line.Moment}"));
        ComposerBody.Children.Add(AudioField(s, clip is not null ? "the game's own" : _clips.ContainsKey(VoiceMedia.Others) ? "the game has no audio for this line" : "reading…"));
        if (clip is not null)
            ComposerBody.Children.Add(Field("How it plays", HowItPlays(clip, s.Line.EventId, path => TakeTurns(s, path))));
        ComposerBody.Children.Add(Ids((s.Line.VoiceId > 0 ? $"Voice id {s.Line.VoiceId}\n" : "") + s.Line.Event + (clip is null ? "" : $"\nMedia {clip.MediaId}")));
    }

    private PlaybackPanel HowItPlays(VoiceMedia.Clip clip, uint ev, Func<string, Task> add) =>
        new(_owner, clip.Bank, ev, clip.MediaId, "The game's line", add, () =>
        {
            RefreshSetFilter();
            RefreshTriggers();
            RefreshLines();
        }, said => Status.Text = said);

    private void ComposeAlternative(ProjectLayer l)
    {
        ComposerBody.Children.Add(Title("Your file"));
        ComposerBody.Children.Add(Muted($"{(l.Alternative ? "One of the sounds of" : "Plays along with")} {l.EventName}. Pick the game's line above it to set how they play together."));
        ComposerBody.Children.Add(AudioField(l, "none yet"));
        var remove = new Button { Content = "Remove from this line", Classes = { "tool" } };
        remove.Click += (_, _) => RemoveAlternative(l);
        ComposerBody.Children.Add(remove);
        ComposerBody.Children.Add(Ids($"Media {l.MediaId}"));
    }
}
