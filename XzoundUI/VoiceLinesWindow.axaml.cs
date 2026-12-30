using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

namespace MRAudioKit.UI;

/// <summary>
/// A hero's voice lines by the moment they are said at: the game's own, to hear and replace,
/// and the project's new ones beside them, with when each plays, what its subtitle says and who
/// hears it. Audio given to a line here is a staged file like any other, the same as staging it
/// in the main window, which is also where the mod is built.
///
/// Every edit goes straight into the project (<see cref="Project.VoiceLines"/>) and is
/// reported to the main window, which keeps its "New lines" node and its dirty flag current.
/// </summary>
public partial class VoiceLinesWindow : Window
{
    private readonly MainWindow _owner;
    private readonly List<VoiceSet> _sets;
    private readonly Dictionary<string, VoiceSet> _setByKey;
    // Every hero a line can be keyed by (a victim, a teammate): the heroes with a default set.
    private readonly List<VoiceSet> _heroes;

    // Every VoiceID the game ships: a new line's id must be none of them. Read once, in the
    // background, because it opens every voice table in the game.
    private readonly Task<HashSet<int>> _gameIds;

    // Per VoiceItem: each trigger's entries, and whether it hands heals to the "Healed" triggers.
    // Per set: what each line of its table says, and whether "relevant" players hear it.
    private readonly Dictionary<string, Dictionary<string, List<VoiceTriggers.Entry>>> _entries = [];
    private readonly Dictionary<string, bool> _healsByHealth = [];
    private readonly Dictionary<string, Dictionary<int, VoiceTriggers.Row>> _rows = [];

    private VoiceSet _set;                        // the top bar's set; null: all of them, or _speaker
    private List<VoiceSpeaker> _speakers = [];    // announcers, map voices, bosses: read in the background
    private VoiceSpeaker _speaker;                // the top bar's pick when it is one of those
    private string _category;                     // the side list's pick for a speaker; null: every line
    private string _item;                         // the top bar's form of that set (its VoiceItem)
    private bool _adding;                         // a line is being added: its id is being read
    private CheckBox _relevantBox;                // the composer's fourth audience
    private VoiceTriggers.Trigger _trigger;       // the side list's trigger; null: all your lines
    private object _picked;                       // what the right panel shows: a VoiceLine, GameLine or Group
    private VoiceLine _line => _picked as VoiceLine;
    private bool _quiet;                          // set while lists are refilled from code
    private readonly Dictionary<VoiceLine, TextBlock> _subtitleCells = [];
    private readonly DispatcherTimer _typing;
    private VoiceMedia _media;                    // the game's clips, for the voice language in use
    private readonly Dictionary<string, IReadOnlyDictionary<uint, VoiceMedia.Clip>> _clips = [];   // by hero, once read

    private Project Project => _owner.CurrentProject;
    private GameSession Session => _owner.CurrentSession;

    public VoiceLinesWindow(MainWindow owner)
    {
        InitializeComponent();
        _owner = owner;
        _sets = owner.VoiceSetsOrNull() ?? [];
        _setByKey = _sets.ToDictionary(s => s.Key);
        _heroes = _sets.Where(s => s.IsDefault).GroupBy(s => s.HeroId).Select(g => g.First())
                       .OrderBy(s => s.HeroName, StringComparer.OrdinalIgnoreCase).ToList();
        var session = Session;
        _gameIds = Task.Run(() => VoiceLineBuilder.AllVoiceIds(session));

        // A subtitle is applied as it is typed; the main window hears about it once typing pauses.
        _typing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _typing.Tick += (_, _) => { _typing.Stop(); _owner.VoiceLinesChanged(); };
        Closing += (_, _) => { if (_typing.IsEnabled) { _typing.Stop(); _owner.VoiceLinesChanged(); } };

        SetFilter.SelectionChanged += (_, _) =>
        {
            if (_quiet) return;
            var at = SetFilter.SelectedIndex - 1;
            _set = _sets.ElementAtOrDefault(at);
            _speaker = _speakers.ElementAtOrDefault(at - _sets.Count);
            _category = null;
            _item = _set?.ItemPackages[0];
            _picked = null;
            RefreshItemFilter();
            RefreshTriggers();
            RefreshLines();
            RefreshNewButton();
            Compose();
            _ = ReadClips();
        };
        ItemFilter.SelectionChanged += (_, _) =>
        {
            if (_quiet || _set is null || ItemFilter.SelectedIndex < 0) return;
            _item = _set.ItemPackages[ItemFilter.SelectedIndex];
            RefreshTriggers();
            RefreshLines();
            RefreshNewButton();
        };
        Triggers.SelectionChanged += (_, _) =>
        {
            if (_quiet) return;
            var tag = (Triggers.SelectedItem as ListBoxItem)?.Tag;
            if (_speaker is not null) _category = tag as string;
            else _trigger = tag as VoiceTriggers.Trigger;
            RefreshLines();
            RefreshNewButton();
        };
        Lines.SelectionChanged += (_, _) =>
        {
            if (_quiet) return;
            _picked = (Lines.SelectedItem as ListBoxItem)?.Tag;
            Compose();
        };
        Lines.DoubleTapped += (_, _) => { if (_picked is GameLine or SpokenLine or ProjectLayer || _line is { } l && HasAudio(l)) Play(_picked, original: false); };
        Search.TextChanged += (_, _) => { if (_quiet) return; RefreshTriggers(); RefreshLines(); RefreshNewButton(); };
        HookDrop();
        BtnNewLine.Click += async (_, _) => await NewLine();

        // Opened on a hero, so there are lines to see: the one of the project's first new line,
        // or the one picked in the main window.
        _set = _setByKey.GetValueOrDefault(Project.VoiceLines.FirstOrDefault()?.Set ?? "")
               ?? _heroes.FirstOrDefault(h => h.HeroId == owner.PickedHero) ?? _heroes.FirstOrDefault(h => h.HeroName != h.HeroId) ?? _heroes.FirstOrDefault();
        _item = _set?.ItemPackages[0];
        if (Project.VoiceLines.Count == 0) _trigger = VoiceTriggers.All[0];

        RefreshSetFilter();
        RefreshItemFilter();
        RefreshTriggers();
        RefreshLines();
        RefreshNewButton();
        Compose();
        _ = ReadClips();
        _ = ReadSpeakers();
    }

    // ---- called by the main window ----------------------------------------------------------

    /// <summary>The project was replaced (New, Open): everything shown came from the old one.</summary>
    internal void ProjectReplaced()
    {
        _typing.Stop();
        _picked = null;
        RefreshSetFilter();
        RefreshTriggers();
        RefreshLines();
        Compose();
    }

    /// <summary>Audio was staged or unstaged in the main window.</summary>
    internal void AudioChanged()
    {
        RefreshLines();
        if (_picked is not null) Compose();
    }

    // ---- reading a set ----------------------------------------------------------------------

    /// <summary>One VoiceItem's entries, every trigger: a hero with several forms keeps one per form, and they differ.</summary>
    private Dictionary<string, List<VoiceTriggers.Entry>> EntriesOf(VoiceSet set, string item)
    {
        if (!_entries.TryGetValue(item, out var e))
        {
            try { e = VoiceTriggers.AllEntries(Session, set, item); }
            catch (Exception ex) { Status.Text = $"could not read {item}: {ex.Message}"; e = []; }
            _entries[item] = e;
        }
        return e;
    }

    private List<VoiceTriggers.Entry> EntriesOf(VoiceSet set, string item, VoiceTriggers.Trigger t) =>
        EntriesOf(set, item).GetValueOrDefault(t.Field) ?? [];

    /// <summary>The entries a line's own VoiceItem (its form) has for its trigger.</summary>
    private List<VoiceTriggers.Entry> EntriesOf(VoiceLine l, VoiceSet set, VoiceTriggers.Trigger t) =>
        EntriesOf(set, l.ItemIn(set), t);

    private VoiceTriggers.Row RowOf(VoiceSet set, int voiceId)
    {
        if (!_rows.TryGetValue(set.Key, out var map))
        {
            try { map = VoiceTriggers.Rows(Session, set); }
            catch { map = []; }
            _rows[set.Key] = map;
        }
        return map.GetValueOrDefault(voiceId);
    }

    private string SubtitleOf(VoiceSet set, int voiceId) => RowOf(set, voiceId)?.Subtitle ?? "";

    /// <summary>Whether a VoiceItem hands every heal to the two "Healed" triggers instead of its buff entries.</summary>
    private bool HealsByHealth(string item)
    {
        if (!_healsByHealth.TryGetValue(item, out var b))
        {
            try { b = VoiceTriggers.ItemFlag(Session, item, VoiceTriggers.HealsByHealthFlag); }
            catch { b = false; }
            _healsByHealth[item] = b;
        }
        return b;
    }

    /// <summary>An entry keyed by the heal tag in a VoiceItem that never picks one: the heal goes to "Healed".</summary>
    private bool HealDeferred(VoiceSet set, string item, VoiceTriggers.Trigger t, IReadOnlyDictionary<string, string> keys) =>
        t.HealTagDefers && VoiceItemPath.SameKey(keys.GetValueOrDefault("Tag.TagName"), VoiceTriggers.HealTag) && HealsByHealth(item);

    /// <summary>Entries a line can join and be heard from: they have lines to copy, and the game picks them.</summary>
    private List<VoiceTriggers.Entry> Usable(VoiceSet set, string item, VoiceTriggers.Trigger t) =>
        EntriesOf(set, item, t).Where(e => e.Voices.Count > 0 && !HealDeferred(set, item, t, e.Keys)).ToList();

    /// <summary>A form of a set with several, as "form 2 of 3".</summary>
    private static string FormName(VoiceSet set, string item) =>
        $"form {set.ItemPackages.ToList().IndexOf(item) + 1} of {set.ItemPackages.Count}";

    /// <summary>
    /// Why one of a set's VoiceItems cannot take a line for a trigger, or null when it can. A
    /// new line copies its routing (row, event, mixer) from a line already there, so a trigger
    /// with none has nothing to copy from.
    /// </summary>
    private string Unavailable(VoiceSet set, string item, VoiceTriggers.Trigger t)
    {
        var entries = EntriesOf(set, item, t);
        var where = set.ItemPackages.Count > 1 ? $"{set.Label} ({FormName(set, item)})" : set.Label;
        if (entries.Count == 0) return $"{where}'s voice item has no {t.Field}";
        if (!entries.Any(e => e.Voices.Count > 0)) return $"{where} has no line here yet to copy routing from";
        if (Usable(set, item, t).Count == 0) return $"{where} voices these through \"Healed\" instead";
        return null;
    }

    /// <summary>The entry a line's target names now, among its VoiceItem's entries; null for a new one.</summary>
    private static VoiceTriggers.Entry CurrentEntry(VoiceLine l, VoiceTriggers.Trigger t, List<VoiceTriggers.Entry> entries)
    {
        var (keys, index) = VoiceTriggers.Condition(l);
        return t.Shape == VoiceTriggers.Shape.Single ? entries.FirstOrDefault()
             : keys.Count > 0 ? VoiceTriggers.Find(entries, keys)
             : entries.ElementAtOrDefault(index);
    }

    /// <summary>
    /// The fourth audience as the build will copy it when the line leaves it alone: from the
    /// first of the game's own lines where it goes (for a new entry, the list's first line),
    /// the same template the build takes its routing from.
    /// </summary>
    private bool TemplateRelevant(VoiceLine l, VoiceSet set, VoiceTriggers.Trigger t)
    {
        var entries = EntriesOf(l, set, t);
        var ours = Project.VoiceLines.Select(x => x.VoiceId).ToHashSet();
        var voice = CurrentEntry(l, t, entries)?.Voices.FirstOrDefault(v => !ours.Contains(v)) ?? 0;
        if (voice == 0) voice = entries.FirstOrDefault()?.Voices.FirstOrDefault(v => !ours.Contains(v)) ?? 0;
        return RowOf(set, voice)?.Relevant ?? false;
    }

    // ---- top bar and side list --------------------------------------------------------------

    private void RefreshSetFilter()
    {
        _quiet = true;
        var items = new List<string> { "Every hero (your lines only)" };
        foreach (var s in _sets)
        {
            var n = Project.VoiceLines.Count(l => l.Set == s.Key);
            items.Add(n > 0 ? $"{s.Label}   ({n} new)" : s.Label);
        }
        foreach (var s in _speakers)
        {
            var n = s.Lines.Sum(l => AlternativesOf(l).Count);
            items.Add(n > 0 ? $"{s.Label}   ({n} new)" : s.Label);
        }
        SetFilter.ItemsSource = items;
        SetFilter.SelectedIndex = _speaker is not null ? _sets.Count + _speakers.IndexOf(_speaker) + 1 : _set is null ? 0 : _sets.IndexOf(_set) + 1;
        _quiet = false;
    }

    /// <summary>The form picker: shown only for a set with one VoiceItem per form.</summary>
    private void RefreshItemFilter()
    {
        _quiet = true;
        var many = _set is { ItemPackages.Count: > 1 };
        ItemFilter.IsVisible = many;
        if (many)
        {
            ItemFilter.ItemsSource = _set.ItemPackages.Select(p => Capital(FormName(_set, p))).ToList();
            ItemFilter.SelectedIndex = Math.Max(0, _set.ItemPackages.ToList().IndexOf(_item));
        }
        _quiet = false;
    }

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private string Sought => (Search.Text ?? "").Trim();

    private bool Hit(string text) => text is not null && text.Contains(Sought, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a line (what it says, or the group it is in) is one the search asks for.</summary>
    private bool Hit(VoiceSet set, VoiceTriggers.Trigger t, VoiceTriggers.Entry e) =>
        Hit(When(set, t, e)) || e.Voices.Any(v => Hit(SubtitleOf(set, v)));

    private void RefreshTriggers()
    {
        if (_speaker is not null) { RefreshCategories(); return; }
        _quiet = true;
        var items = new List<ListBoxItem>();
        var mine = Project.VoiceLines.Where(l => _set is null || l.Set == _set.Key).ToList();
        items.Add(TriggerItem("Your new lines", 0, mine.Count, null, "The lines this project adds."));
        foreach (var group in VoiceTriggers.All.GroupBy(t => t.Group))
        {
            var shown = new List<ListBoxItem>();
            foreach (var t in group)
            {
                var yours = mine.Where(l => VoiceTriggers.Of(l) == t).ToList();
                var entries = _set is null ? [] : EntriesOf(_set, _item, t);
                if (Sought.Length > 0 && t != _trigger && !Hit(t.Name) && !yours.Any(l => Hit(l.Subtitle)) && !entries.Any(e => Hit(_set, t, e))) continue;
                if (_set is null && yours.Count == 0) continue;
                var has = entries.SelectMany(e => e.Voices).Distinct().Count();
                var unavailable = _set is null ? null : Unavailable(_set, _item, t);
                shown.Add(TriggerItem(t.Name, has, yours.Count, t,
                                      unavailable is null ? t.Description : $"{t.Description}\n\nNo new lines here: {unavailable}.",
                                      faint: unavailable is not null && has == 0));
            }
            if (shown.Count == 0) continue;
            items.Add(new ListBoxItem
            {
                IsEnabled = false,
                Focusable = false,
                Padding = new Avalonia.Thickness(12, 12, 8, 2),
                Content = new TextBlock { Text = group.Key, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Palette.Muted },
            });
            items.AddRange(shown);
        }
        Triggers.Items.Clear();
        foreach (var i in items) Triggers.Items.Add(i);
        var at = _trigger is null ? items[0] : items.FirstOrDefault(i => i.Tag == _trigger);
        if (at is null) _trigger = null;
        Triggers.SelectedItem = at ?? items[0];
        _quiet = false;
    }

    /// <param name="has">how many lines the game has there</param>
    /// <param name="yours">how many the project adds</param>
    /// <param name="tag">the moment or category; null for the entry above them all</param>
    private static ListBoxItem TriggerItem(string name, int has, int yours, object tag, string tip, bool faint = false)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        grid.Children.Add(new TextBlock
        {
            Text = name,
            Foreground = faint ? Palette.Muted : Palette.Fg,
            FontWeight = tag is null ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        void Count(int col, string text, IBrush ink)
        {
            var c = new TextBlock { Text = text, Foreground = ink, Margin = new Avalonia.Thickness(8, 0, 0, 0) };
            Grid.SetColumn(c, col);
            grid.Children.Add(c);
        }
        if (yours > 0) Count(1, tag is null && has == 0 ? yours.ToString() : $"+{yours}", Palette.TagPurple);
        if (has > 0) Count(2, has.ToString(), Palette.Muted);
        var item = new ListBoxItem { Tag = tag, Content = grid };
        ToolTip.SetTip(item, tip);
        return item;
    }

    /// <param name="status">
    /// Whether to put the hint in the status line: not after an add, whose own message (the
    /// line added, or why not) is what the status line has to show.
    /// </param>
    private void RefreshNewButton(bool status = true)
    {
        if (_speaker is not null)
        {
            BtnNewLine.IsVisible = false;
            if (status) Status.Text = "Drop one audio file on a line to replace it, or several to have them take turns with it.";
            return;
        }
        string why = null;
        if (_adding) why = "Adding a line…";
        else if (_set is null) why = "Pick a hero at the top to add lines.";
        else if (_trigger is null) why = "Pick a moment on the left to see its lines and add your own.";
        else if (Unavailable(_set, _item, _trigger) is { } u) why = $"No new lines here: {u}.";
        BtnNewLine.IsEnabled = why is null;
        BtnNewLine.IsVisible = _trigger is not null;
        ToolTip.SetTip(BtnNewLine, why ?? $"Add a line of your own for {_set!.Label}: {_trigger!.Name}.");
        if (status) Status.Text = why ?? "Drop an audio file on a line to replace it, or on a group's heading to add a new line there.";
    }

    // ---- the lines of the picked moment -----------------------------------------------------

    /// <summary>One of the game's own lines, where the list shows it.</summary>
    internal sealed record GameLine(int VoiceId, VoiceTriggers.Entry Entry, VoiceTriggers.Trigger Trigger);

    /// <summary>The lines the game picks from together: an entry of the moment, or one of the project's own.</summary>
    internal sealed record Group(string Title, string Target, VoiceTriggers.Entry Entry, int Yours);

    /// <summary>When a group plays, in words: "Against Iron Man", or its keys.</summary>
    private string When(VoiceSet set, VoiceTriggers.Trigger t, VoiceTriggers.Entry e) => When(set, t, e.Keys, e.Index);

    private string When(VoiceSet set, VoiceTriggers.Trigger t, IReadOnlyDictionary<string, string> keys, int index)
    {
        if (t.Shape == VoiceTriggers.Shape.Single) return "Every time";
        if (t.HeroKey && keys.TryGetValue("HeroID", out var hero))
        {
            var who = HeroText(hero, keys.GetValueOrDefault("SculptID") ?? "0", EntriesOf(set, _item ?? set.ItemPackages[0], t));
            return hero == "0" ? "Anyone else" : who;
        }
        var said = keys.Where(Says).Select(k => KeyText(k.Key, k.Value)).ToList();
        return said.Count > 0 ? Capital(string.Join(", ", said)) : keys.Count > 0 ? "Always" : EntriesOf(set, _item ?? set.ItemPackages[0], t).Count > 1 ? $"Group {index + 1}" : "Every time";
    }

    /// <summary>A key left at "None" or 0 states no condition.</summary>
    private static bool Says(KeyValuePair<string, string> key) => key.Value is { Length: > 0 } and not "None" and not "0";

    private string KeyText(string key, string value) => key switch
    {
        "AbilityID" or "BelongingAbilityID" or "OwnedAbilityID" => Session.AbilityName(value) ?? $"Ability {value}",
        "BondID" => $"Team-up {value}",
        "Stage" => Short(value).ToLowerInvariant() is "activate" ? "when used" : $"stage {Short(value)}",
        "ConditionTag.TagName" => $"only with {Short(value)}",
        _ => Short(value),
    };

    private void RefreshLines()
    {
        _quiet = true;
        _subtitleCells.Clear();
        Lines.Items.Clear();
        ListBoxItem selected = null;
        void Add(ListBoxItem item)
        {
            Lines.Items.Add(item);
            if (Same(item.Tag, _picked)) selected ??= item;
        }
        if (_speaker is not null) { ListSpoken(Add); Finish(); return; }

        var mine = Project.VoiceLines
            .Where(l => (_set is null || l.Set == _set.Key) && (_trigger is null || VoiceTriggers.Of(l) == _trigger)).ToList();
        if (_set is not null && _trigger is { } t)
        {
            MomentName.Text = t.Name;
            MomentNote.Text = t.Description;
            // A line of another form of the hero is not said at this one.
            mine = mine.Where(l => l.ItemIn(_set) == _item).ToList();
            var all = Sought.Length == 0 || Hit(t.Name);
            var entries = EntriesOf(_set, _item, t);
            // Yours first: the groups the game has none of, then those your lines join.
            foreach (var g in mine.Where(l => CurrentEntry(l, t, entries) is null).GroupBy(l => l.Target))
            {
                var (keys, index) = VoiceTriggers.Condition(g.First());
                var title = When(_set, t, keys, index);
                var adds = g.Where(l => all || Hit(title) || Hit(l.Subtitle)).ToList();
                if (adds.Count == 0) continue;
                Add(GroupRow(new Group(title, g.Key, null, g.Count())));
                foreach (var l in adds) Add(YourRow(l, null));
            }
            foreach (var e in entries.OrderByDescending(e => mine.Any(l => CurrentEntry(l, t, entries) == e)))
            {
                var yours = mine.Where(l => CurrentEntry(l, t, entries) == e).ToList();
                if (e.Voices.Count == 0 && yours.Count == 0) continue;
                var title = When(_set, t, e);
                var whole = all || Hit(title);
                var says = e.Voices.Where(v => whole || Hit(SubtitleOf(_set, v))).ToList();
                var adds = yours.Where(l => whole || Hit(l.Subtitle)).ToList();
                if (says.Count + adds.Count == 0) continue;
                Add(GroupRow(new Group(title, VoiceTriggers.Target(t, e.Keys, e.Index), e, yours.Count)));
                foreach (var l in adds) Add(YourRow(l, null));
                foreach (var v in says) Add(GameRow(new GameLine(v, e, t)));
            }
        }
        else
        {
            MomentName.Text = _set is null ? "Your new lines" : $"Your new lines for {_set.Label}";
            MomentNote.Text = "The lines this project adds to the game. Lines you replaced are under their own moment.";
            foreach (var l in mine.Where(l => Sought.Length == 0 || Hit(l.Subtitle) || Hit(VoiceTriggers.Of(l)?.Name)))
            {
                var set = _setByKey.GetValueOrDefault(l.Set);
                var trigger = VoiceTriggers.Of(l);
                var condition = ConditionText(l, set, trigger);
                Add(YourRow(l, (_set is not null ? "" : (set?.Label ?? "(hero not in this game)") + "  ·  ") +
                               (trigger?.Name ?? l.Target) + (condition.Length > 0 ? ": " + condition : "")));
            }
        }
        Finish();

        void Finish()
        {
        if (Lines.Items.Count == 0)
            Lines.Items.Add(new ListBoxItem
            {
                IsEnabled = false,
                Padding = new Avalonia.Thickness(20, 8),
                Content = Muted(Sought.Length > 0 ? $"Nothing here matches \"{Sought}\"."
                                : _speaker is null && _trigger is null ? "None yet. Pick a moment on the left, then + New line."
                                : "This hero has no lines for this moment."),
            });
        Lines.SelectedItem = selected;
        if (selected is null && _picked is not null) { _picked = null; Compose(); }
        _quiet = false;
        }
    }

    /// <summary>The same line or group as before a refill made its row again.</summary>
    private static bool Same(object a, object b) => (a, b) switch
    {
        (GameLine x, GameLine y) => x.VoiceId == y.VoiceId && x.Trigger == y.Trigger && x.Entry.Index == y.Entry.Index,
        (Group x, Group y) => x.Target == y.Target,
        (SpokenLine x, SpokenLine y) => x.Line.Event == y.Line.Event,
        _ => a is not null && ReferenceEquals(a, b),
    };

    private static ListBoxItem GroupRow(Group g)
    {
        var n = (g.Entry?.Voices.Count ?? 0) + g.Yours;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(new TextBlock { Text = g.Title, FontWeight = FontWeight.SemiBold, Foreground = Palette.Fg });
        row.Children.Add(new TextBlock
        {
            Text = n == 1 ? "1 line" : $"plays one of {n}",
            Foreground = Palette.Muted,
        });
        return new ListBoxItem { Tag = g, Content = row, Classes = { "group" } };
    }

    private ListBoxItem LineRow(object tag, string text, bool faint, string under, string state, IBrush stateInk, bool playable, Action<TextBlock> cell = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("34,*,Auto") };
        var play = new Button { Content = "▶", Classes = { "play" }, IsVisible = playable };
        ToolTip.SetTip(play, "Play this line");
        play.Click += (_, _) => Play(tag, original: false);
        grid.Children.Add(play);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var tb = new TextBlock { Text = text, Foreground = faint ? Palette.Muted : Palette.Fg, TextTrimming = TextTrimming.CharacterEllipsis };
        cell?.Invoke(tb);
        words.Children.Add(tb);
        if (under is not null) words.Children.Add(new TextBlock { Text = under, FontSize = 12, Foreground = Palette.Muted, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(words, 1);
        grid.Children.Add(words);
        var s = new TextBlock { Text = state, Foreground = stateInk, Margin = new Avalonia.Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(s, 2);
        grid.Children.Add(s);
        return new ListBoxItem { Tag = tag, Content = grid };
    }

    private ListBoxItem GameRow(GameLine g)
    {
        var text = SubtitleOf(_set, g.VoiceId);
        var clip = ClipOf(_set, g.VoiceId);
        var staged = clip is not null && StagedOn(clip.MediaId) is not null;
        return LineRow(g, text.Length > 0 ? text : "(no subtitle)", text.Length == 0, null,
                       staged ? "replaced" : "", Palette.TagGreen, clip is not null);
    }

    private ListBoxItem YourRow(VoiceLine l, string under)
    {
        var audio = HasAudio(l);
        return LineRow(l, SubtitleCell(l), string.IsNullOrWhiteSpace(l.Subtitle), under,
                       audio ? "new" : "new, no audio yet", audio ? Palette.TagPurple : Palette.TagRed, audio, tb => _subtitleCells[l] = tb);
    }

    private static string SubtitleCell(VoiceLine l) => string.IsNullOrWhiteSpace(l.Subtitle) ? "(no subtitle)" : l.Subtitle;

    private PendingWem StagedOn(uint media) => _owner.StagedFiles.FirstOrDefault(p => p.MediaId == media);

    private bool HasAudio(VoiceLine l) => StagedOn(l.MediaId) is not null;

    // ---- a line's audio ---------------------------------------------------------------------

    /// <summary>The game's clip for a line, or null while the hero's banks are being read or when it has none.</summary>
    private VoiceMedia.Clip ClipOf(VoiceSet set, int voiceId) =>
        RowOf(set, voiceId)?.Event is { Length: > 0 } ev && _clips.TryGetValue(set.HeroId, out var map)
            ? map.GetValueOrDefault(VoiceLine.Fnv(ev)) : null;

    /// <summary>Reads the picked hero's voice banks in the background, once; the play buttons appear when they are in.</summary>
    private async Task ReadClips()
    {
        if (_set is null && _speaker is null) return;
        var hero = _set?.HeroId ?? VoiceMedia.Others;
        if (_media is null || !_media.Language.Equals(Session.Language, StringComparison.OrdinalIgnoreCase) || !ReferenceEquals(_media.Session, Session))
        {
            _media = new VoiceMedia(Session, Session.Language);
            _clips.Clear();
        }
        if (_clips.ContainsKey(hero)) return;
        var media = _media;
        try
        {
            var map = await Task.Run(() => hero == VoiceMedia.Others ? media.OfOthers() : media.Of(hero));
            if (!ReferenceEquals(media, _media)) return;
            _clips[hero] = map;
        }
        catch (Exception ex) { Status.Text = $"could not read this hero's audio: {ex.Message}"; return; }
        if ((_speaker is not null ? VoiceMedia.Others : _set?.HeroId) != hero) return;
        RefreshLines();
        if (_picked is GameLine or SpokenLine) Compose();
    }

    private (uint Media, string Bank, string Name)? AudioOf(object tag) => tag switch
    {
        VoiceLine l => (l.MediaId, null, l.EventName),
        ProjectLayer l => (l.MediaId, null, l.EventName),
        SpokenLine s when ClipOf(s) is { } c => (c.MediaId, c.Bank, s.Line.Event),
        GameLine g when ClipOf(_set, g.VoiceId) is { } c => (c.MediaId, c.Bank, RowOf(_set, g.VoiceId).Event),
        _ => null,
    };

    private void Play(object tag, bool original)
    {
        if (AudioOf(tag) is not { } a) { Status.Text = "this line has no audio to play."; return; }
        Status.Text = _owner.PlayVoice(a.Media, a.Bank, a.Name, original);
    }

    /// <summary>A file onto a line: the game's is replaced by it, one of yours is given it.</summary>
    internal async Task SetAudio(object tag, string path)
    {
        if (AudioOf(tag) is not { } a) { Status.Text = "this line's audio cannot be replaced: the game's banks have none for it."; return; }
        Status.Text = $"reading {System.IO.Path.GetFileName(path)}…";
        await _owner.StageVoice(a.Media, path, a.Name);
        Status.Text = StagedOn(a.Media) is { } p && p.FullPath == path
            ? $"{p.FileName} is on this line now. Build mod in the main window puts it in the game."
            : _owner.SaidLast;
    }

    private async Task Choose(object tag)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "Audio for this line",
            FileTypeFilter = [new("Audio") { Patterns = [.. AudioDecode.Extensions.Select(e => "*" + e)] }],
        });
        if (picked.Count > 0) await SetAudio(tag, picked[0].Path.LocalPath);
    }

    private void HookDrop()
    {
        DragDrop.SetAllowDrop(this, true);
        ListBoxItem lit = null;
        void Light(ListBoxItem item)
        {
            if (ReferenceEquals(lit, item)) return;
            lit?.Classes.Remove("drop");
            lit = item;
            lit?.Classes.Add("drop");
        }
        // A row under the pointer; over the panel on the right, the picked line.
        ListBoxItem Under(DragEventArgs e)
        {
            for (var v = e.Source as Avalonia.Visual; v is not null; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
            {
                if (v is ListBoxItem { Tag: VoiceLine or GameLine or Group or SpokenLine or ProjectLayer } item) return item;
                if (ReferenceEquals(v, Composer)) return Lines.SelectedItem as ListBoxItem;
            }
            return null;
        }
        static List<string> Files(DragEventArgs e) =>
            Avalonia.Input.DataTransferExtensions.TryGetFiles(e.DataTransfer)?
                .Select(f => Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(f))
                .Where(p => p is not null && AudioDecode.CanDecode(p)).ToList() ?? [];

        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var item = Files(e).Count > 0 ? Under(e) : null;
            Light(item);
            e.DragEffects = item is null ? DragDropEffects.None : DragDropEffects.Copy;
            e.Handled = true;
        });
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => Light(null));
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var files = Files(e);
            var tag = Under(e)?.Tag;
            Light(null);
            e.Handled = true;
            e.DragEffects = tag is null || files.Count == 0 ? DragDropEffects.None : DragDropEffects.Copy;
            if (files.Count > 0 && tag is not null) await Dropped(tag, files);
        });
    }

    /// <summary>Files let go on a line replace its audio; on a group's heading, each becomes a new line of that group.</summary>
    internal async Task Dropped(object tag, List<string> files)
    {
        if (tag is Group g)
        {
            var made = 0;
            foreach (var f in files)
            {
                if (await NewLine(g.Target) is not { } line) return;
                await SetAudio(line, f);
                made++;
            }
            if (made > 1) Status.Text = $"{made} new lines added to \"{g.Title}\", one per file.";
        }
        else if (tag is SpokenLine s && files.Count > 1)
        {
            foreach (var f in files) if (!await TakeTurns(s, f)) return;
            Status.Text = $"{files.Count} files added. How it plays, on the right, sets their order and chances.";
        }
        else if (files.Count > 1) Status.Text = "one line takes one file. Drop several on a group's heading to add a new line for each.";
        else
        {
            Pick(tag);
            await SetAudio(tag, files[0]);
        }
    }

    private void Pick(object tag)
    {
        if (Lines.Items.OfType<ListBoxItem>().FirstOrDefault(i => Same(i.Tag, tag)) is { } item) Lines.SelectedItem = item;
    }

    /// <summary>A line's condition in words: the hero it is keyed by, the entry's keys, or which entry.</summary>
    private string ConditionText(VoiceLine l, VoiceSet set, VoiceTriggers.Trigger t)
    {
        if (t is null || t.Shape == VoiceTriggers.Shape.Single) return "";
        var (keys, index) = VoiceTriggers.Condition(l);
        if (t.HeroKey && keys.TryGetValue("HeroID", out var hero))
            return HeroText(hero, keys.GetValueOrDefault("SculptID") ?? "0", set is null ? [] : EntriesOf(l, set, t));
        if (keys.Count > 0) return string.Join(", ", keys.Where(Says).Select(k => KeyText(k.Key, k.Value)));
        if (set is not null && index >= 0 && EntriesOf(l, set, t).ElementAtOrDefault(index) is { } e)
            return EntryText(set, e);
        return index >= 0 ? $"entry {index}" : "";
    }

    private string HeroText(string heroId, string sculpt, List<VoiceTriggers.Entry> entries)
    {
        if (heroId == "0") return "anyone";
        var name = _heroes.FirstOrDefault(h => h.HeroId == heroId)?.HeroName ?? heroId;
        return Forms(heroId, entries).Count > 1 ? $"{name} (form {sculpt})" : name;
    }

    /// <summary>The last part of a dotted tag or enum: "Voice.Gameplay.Building.ParkerNest" reads as "ParkerNest".</summary>
    private static string Short(string value)
    {
        var cut = Math.Max(value.LastIndexOf('.'), value.LastIndexOf(':'));
        return cut >= 0 && cut < value.Length - 1 ? value[(cut + 1)..] : value;
    }

    /// <summary>An existing entry, as what its first line says.</summary>
    private string EntryText(VoiceSet set, VoiceTriggers.Entry e)
    {
        var keys = e.Keys.Count > 0 ? string.Join(", ", e.Keys.Where(Says).Select(k => KeyText(k.Key, k.Value))) + "   " : "";
        var first = e.Voices.Count > 0 ? $"\"{SubtitleOf(set, e.Voices[0])}\"" : "(no lines)";
        var more = e.Voices.Count > 1 ? $"  +{e.Voices.Count - 1}" : "";
        return keys + first + more;
    }

    /// <summary>
    /// A hero's forms: the sculpts the skin table states for it, and any other the set's own
    /// entries already key it by (Loki's second form appears only there).
    /// </summary>
    private List<int> Forms(string heroId, List<VoiceTriggers.Entry> entries)
    {
        var forms = new SortedSet<int>(_heroes.FirstOrDefault(h => h.HeroId == heroId)?.Sculpts ?? [0]);
        foreach (var e in entries)
            if (e.Keys.GetValueOrDefault("HeroID") == heroId && int.TryParse(e.Keys.GetValueOrDefault("SculptID"), out var s))
                forms.Add(s);
        return forms.ToList();
    }

    // ---- making a line ----------------------------------------------------------------------

    /// <param name="target">the group it joins; null: the moment's first the game has lines in</param>
    private async Task<VoiceLine> NewLine(string target = null)
    {
        if (_adding || _set is null || _trigger is null || Unavailable(_set, _item, _trigger) is not null) return null;
        var set = _set;
        var item = _item;
        var t = _trigger;
        var project = Project;
        // One at a time: a second click while the first reads the game's ids would be handed
        // the same id, since neither line is in the project yet.
        _adding = true;
        RefreshNewButton();
        Status.Text = "reading the game's voice ids…";
        try
        {
            var gameIds = await _gameIds;
            var session = Session;
            var taken = project.VoiceLines.Select(l => l.VoiceId).ToList();
            var id = await Task.Run(() => VoiceLineBuilder.AllocateVoiceId(session, set, taken, gameIds));
            // The project was replaced while the id was read (New, Open): the line has no home.
            if (!ReferenceEquals(project, Project))
            {
                Status.Text = "another project was opened while the line was being added; no line was added.";
                return null;
            }
            if (project.VoiceLines.Any(l => l.VoiceId == id))
                id = VoiceLineBuilder.AllocateVoiceId(session, set, project.VoiceLines.Select(l => l.VoiceId), gameIds);
            // Without a group it starts on the first entry that has lines: always a target the
            // build accepts, and "When" is where it is changed.
            var start = Usable(set, item, t).First();
            var line = new VoiceLine
            {
                Set = set.Key,
                Item = set.ItemPackages.Count > 1 ? item : null,
                VoiceId = id,
                Target = target ?? VoiceTriggers.Target(t, start.Keys, start.Index),
            };
            project.VoiceLines.Add(line);
            _owner.VoiceLinesChanged();
            RefreshSetFilter();
            RefreshTriggers();
            // Shown even when the search would hide a line that says nothing yet.
            if (_set == set && _trigger == t)
            {
                if (Sought.Length > 0) { _quiet = true; Search.Text = ""; _quiet = false; RefreshTriggers(); }
                _picked = line;
                RefreshLines();
                Compose();
                if (Lines.SelectedItem is { } at) Lines.ScrollIntoView(at);
            }
            Status.Text = "Line added. Write its subtitle and give it an audio file on the right.";
            return line;
        }
        catch (Exception ex) { Status.Text = "could not add a line: " + ex.Message; return null; }
        finally { _adding = false; RefreshNewButton(status: false); }
    }

    private void Delete(VoiceLine l)
    {
        Project.VoiceLines.Remove(l);
        if (_line == l) _picked = null;
        _owner.VoiceLinesChanged();
        RefreshSetFilter();
        RefreshTriggers();
        RefreshLines();
        Compose();
        Status.Text = "Line deleted.";
    }

    // ---- the panel on the right -------------------------------------------------------------

    private void Compose()
    {
        ComposerBody.Children.Clear();
        _relevantBox = null;
        switch (_picked)
        {
            case GameLine g when _set is not null: ComposeGameLine(g); break;
            case Group g when _set is not null: ComposeGroup(g); break;
            case VoiceLine l: ComposeLine(l); break;
            case SpokenLine s when _speaker is not null: ComposeSpoken(s); break;
            case ProjectLayer l: ComposeAlternative(l); break;
            default:
                if (_speaker is not null)
                {
                    ComposerBody.Children.Add(Title("Pick a line"));
                    ComposerBody.Children.Add(Muted("Hear it, replace it, or add files of yours and choose how they play together."));
                    break;
                }
                ComposerBody.Children.Add(Title("Pick a line"));
                ComposerBody.Children.Add(Muted("Pick one of the game's lines to hear it or replace its audio, or add a line of your own with + New line."));
                ComposerBody.Children.Add(Muted("When a group has several lines, the game plays one of them at random. A new line joins that draw."));
                break;
        }
    }

    private static TextBlock Title(string text) =>
        new() { Text = text, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Palette.Fg, TextWrapping = TextWrapping.Wrap };

    private void ComposeGroup(Group g)
    {
        ComposerBody.Children.Add(Title(g.Title));
        var has = g.Entry?.Voices.Count ?? 0;
        ComposerBody.Children.Add(Muted(
            has + g.Yours == 1 ? "One line, so the game always plays it here."
            : has == 0 ? $"Only your {g.Yours} lines: the game plays one of them at random."
            : $"The game plays one of these {has + g.Yours} lines at random" + (g.Yours > 0 ? $", {g.Yours} of them yours." : ".")));
        var heals = g.Entry is not null && HealDeferred(_set, _item, _trigger, g.Entry.Keys);
        var add = new Button
        {
            Content = "+ New line in this group", Classes = { "tool", "key" },
            IsEnabled = !heals && BtnNewLine.IsEnabled && (g.Entry is null || g.Entry.Voices.Count > 0),
        };
        add.Click += async (_, _) => await NewLine(g.Target);
        ComposerBody.Children.Add(add);
        ComposerBody.Children.Add(Muted(heals ? HealNote : "Or drop audio files on the heading: each becomes a new line here."));
    }

    private void ComposeGameLine(GameLine g)
    {
        var row = RowOf(_set, g.VoiceId);
        var clip = ClipOf(_set, g.VoiceId);
        ComposerBody.Children.Add(Title(string.IsNullOrWhiteSpace(row?.Subtitle) ? "(no subtitle)" : row.Subtitle));
        ComposerBody.Children.Add(Muted($"The game's line  ·  {g.Trigger.Name}: {When(_set, g.Trigger, g.Entry)}"));
        ComposerBody.Children.Add(AudioField(g, clip is null
            ? _clips.ContainsKey(_set.HeroId) ? "the game has no audio for this line" : "reading…"
            : "the game's own"));
        if (clip is { Variants: > 1 })
            ComposerBody.Children.Add(Muted($"The game has {clip.Variants} recordings of this line and picks one. This replaces the first; the others are in the main window."));

        // One recording can be said at several moments, and a replacement is heard at all of them.
        var also = EntriesOf(_set, _item).SelectMany(kv => kv.Value.Where(e => e.Voices.Contains(g.VoiceId) &&
                                                                           !(kv.Key == g.Trigger.Field && e.Index == g.Entry.Index))
                                                              .Select(e => $"{VoiceTriggers.ByField(kv.Key).Name}: {When(_set, VoiceTriggers.ByField(kv.Key), e)}")).Distinct().ToList();
        if (also.Count > 0)
            ComposerBody.Children.Add(Muted("Also said at " + string.Join("; ", also.Take(4)) + (also.Count > 4 ? $"; and {also.Count - 4} more" : "") +
                                            ". Replacing it changes it there too."));
        ComposerBody.Children.Add(Muted("To keep this line and add yours to the draw, use + New line in this group."));
        var group = Lines.Items.OfType<ListBoxItem>().Select(i => i.Tag as Group).FirstOrDefault(x => x?.Entry?.Index == g.Entry.Index);
        var beside = new Button { Content = "+ New line in this group", Classes = { "tool" }, IsEnabled = BtnNewLine.IsEnabled && !HealDeferred(_set, _item, g.Trigger, g.Entry.Keys) };
        beside.Click += async (_, _) => { if (group is not null) await NewLine(group.Target); };
        ComposerBody.Children.Add(beside);
        // The draw above is between lines, each with a subtitle of its own; this is inside the one line.
        if (clip is not null)
        {
            var ev = VoiceLine.Fnv(row.Event);
            var on = new SoundRow { Bank = System.IO.Path.GetFileNameWithoutExtension(clip.Bank), EventHash = ev, EventName = row.Event,
                                    MediaId = clip.MediaId, Codec = "VORBIS", Kind = "VO" };
            ComposerBody.Children.Add(Field("How this line plays", HowItPlays(clip, ev, path => _owner.AddAlternativeTo(on, path))));
        }
        ComposerBody.Children.Add(Ids($"Voice id {g.VoiceId}\n{row?.Event}" + (clip is null ? "" : $"\nMedia {clip.MediaId}")));
    }

    /// <summary>What a line plays now, and the buttons to hear it, change it and take the change back.</summary>
    private Control AudioField(object tag, string none)
    {
        var a = AudioOf(tag);
        var staged = a is { } x ? StagedOn(x.Media) : null;
        var yours = tag is VoiceLine or ProjectLayer;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = staged is null ? none : staged.FileName + (staged.Seconds is { } s ? $"   {s:0.0} s" : ""),
            Foreground = staged is not null ? (yours ? Palette.TagPurple : Palette.TagGreen) : yours ? Palette.TagRed : Palette.Fg,
            TextWrapping = TextWrapping.Wrap,
        });
        if (a is null) return Field("Audio", panel);
        var row = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        void Press(string text, Action act, bool key = false)
        {
            var b = new Button { Content = text, Classes = { "tool" } };
            if (key) b.Classes.Add("key");
            b.Click += (_, _) => act();
            row.Children.Add(b);
        }
        if (staged is not null || !yours) Press("▶ Play", () => Play(tag, false), key: true);
        if (staged is not null && !yours) Press("Play the game's", () => Play(tag, true));
        Press(staged is null && !yours ? "Replace with file…" : "Choose file…", async () => await Choose(tag), key: staged is null && yours);
        if (staged is not null) Press(yours ? "Remove audio" : "Undo replacement", () => { _owner.UnstageVoice(a.Value.Media); Status.Text = yours ? "Audio removed." : "The game's own line is back."; });
        panel.Children.Add(row);
        panel.Children.Add(Muted("Or drop a file here."));
        return Field("Audio", panel);
    }

    private static Control Ids(string text) => new SelectableTextBlock { Text = text, FontSize = 12, Foreground = Palette.Muted, Margin = new Avalonia.Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };

    private void ComposeLine(VoiceLine l)
    {
        var set = _setByKey.GetValueOrDefault(l.Set);
        var t = VoiceTriggers.Of(l);
        ComposerBody.Children.Add(Title("Your new line"));
        if (set is null || t is null)
        {
            ComposerBody.Children.Add(Muted($"This line's voice set or trigger is not in this game ({l.Set}, {l.Target}). It cannot be built; delete it or open the game it was made for."));
            ComposerBody.Children.Add(DeleteButton(l));
            return;
        }
        ComposerBody.Children.Add(Muted($"{set.Label}" + (set.ItemPackages.Count > 1 ? $", {FormName(set, l.ItemIn(set))}" : "") + $"  ·  {t.Name}"));
        // Its own file first: a line with none is the one thing that stops a build.
        ComposerBody.Children.Add(AudioField(l, "none yet"));

        var subtitle = new TextBox { Text = l.Subtitle, PlaceholderText = "What the subtitle shows while the line plays", TextWrapping = TextWrapping.Wrap };
        subtitle.TextChanged += (_, _) =>
        {
            if (l.Subtitle == subtitle.Text) return;
            l.Subtitle = subtitle.Text ?? "";
            if (_subtitleCells.TryGetValue(l, out var cell))
            {
                cell.Text = SubtitleCell(l);
                cell.Foreground = string.IsNullOrWhiteSpace(l.Subtitle) ? Palette.Muted : Palette.Fg;
            }
            _typing.Stop();
            _typing.Start();
        };
        ComposerBody.Children.Add(Field("Subtitle", subtitle));

        ComposerBody.Children.Add(Field("When", ConditionEditor(l, set, t)));
        if (VoiceTriggers.KeysDiffer(t, l) is { } stale)
            ComposerBody.Children.Add(new TextBlock
            {
                Text = $"This line's target {stale}. Until then it cannot be built.",
                Foreground = Palette.TagRed,
                TextWrapping = TextWrapping.Wrap,
            });

        // A trigger only ever spoken to teammates says so when Teammates is off: the line
        // would never be heard at all.
        var alliesNote = new TextBlock
        {
            Text = "Only teammates ever hear this trigger's lines: with Teammates off, nobody will.",
            Foreground = Palette.TagRed,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = t.NeedsAllies && !l.HearAllies,
        };
        var heard = new WrapPanel { ItemSpacing = 14 };
        heard.Children.Add(Flag("You", l.HearSelf, v => l.HearSelf = v));
        heard.Children.Add(Flag("Teammates", l.HearAllies, v => { l.HearAllies = v; alliesNote.IsVisible = t.NeedsAllies && !v; }));
        heard.Children.Add(Flag("Enemies", l.HearEnemies, v => l.HearEnemies = v));
        _relevantBox = Flag("Those it involves", l.HearRelevant ?? TemplateRelevant(l, set, t), v => l.HearRelevant = v);
        ToolTip.SetTip(_relevantBox,
            "Whoever the moment involves, on either team: the player a buff lands on or comes from, the teammate " +
            "a revive is for. Starts as the game's own lines in the same place have it.");
        heard.Children.Add(_relevantBox);
        var heardPanel = new StackPanel { Spacing = 2 };
        heardPanel.Children.Add(heard);
        heardPanel.Children.Add(alliesNote);
        ComposerBody.Children.Add(Field("Heard by", heardPanel));

        var foot = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Margin = new Avalonia.Thickness(0, 6, 0, 0) };
        var show = new Button { Content = "Show in the main window", Classes = { "tool" } };
        ToolTip.SetTip(show, "Its row under \"New lines\", where notes, tags and its volume are set.");
        show.Click += (_, _) => _owner.RevealNewLines();
        foot.Children.Add(show);
        foot.Children.Add(DeleteButton(l));
        ComposerBody.Children.Add(foot);
        ComposerBody.Children.Add(Ids($"Voice id {l.VoiceId}\n{l.EventName}\nMedia {l.MediaId}"));
    }

    /// <summary>Which entry the line joins, in the trigger's own terms.</summary>
    private Control ConditionEditor(VoiceLine l, VoiceSet set, VoiceTriggers.Trigger t)
    {
        var entries = EntriesOf(l, set, t);
        var item = l.ItemIn(set);
        var panel = new StackPanel { Spacing = 4 };
        var note = Muted("");

        void Retarget(IReadOnlyDictionary<string, string> keys, int index)
        {
            if (HealDeferred(set, item, t, keys))
            {
                note.Text = HealNote;
                return;
            }
            var target = VoiceTriggers.Target(t, keys, index);
            if (target != l.Target)
            {
                l.Target = target;
                _owner.VoiceLinesChanged();
                RefreshLines();
                // A line left as its siblings follows the template of the entry it now joins.
                if (l.HearRelevant is null && _relevantBox is not null)
                {
                    _quiet = true;
                    _relevantBox.IsChecked = TemplateRelevant(l, set, t);
                    _quiet = false;
                }
            }
            note.Text = JoinNote(l, set, t);
        }

        if (t.Shape == VoiceTriggers.Shape.Single)
        {
            note.Text = JoinNote(l, set, t);
            panel.Children.Add(note);
            return panel;
        }

        var (keys, index) = VoiceTriggers.Condition(l);

        if (t.HeroKey)
        {
            // Keyed by a hero: pick the hero; the entry is found, or made when it is new.
            var row = new StackPanel { Spacing = 6 };
            var choices = new List<(string Id, string Label)>();
            if (entries.Any(e => e.Keys.GetValueOrDefault("HeroID") == "0"))
                choices.Add(("0", "Anyone else"));
            foreach (var h in _heroes)
            {
                var have = entries.Where(e => e.Keys.GetValueOrDefault("HeroID") == h.HeroId).Sum(e => e.Voices.Count);
                choices.Add((h.HeroId, have > 0 ? $"{h.HeroName}   (has {have})" : h.HeroName));
            }
            var heroBox = new ComboBox { ItemsSource = choices.Select(c => c.Label).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
            var formBox = new ComboBox { MinWidth = 120 };
            row.Children.Add(heroBox);
            row.Children.Add(formBox);
            var hero = keys.GetValueOrDefault("HeroID") ?? "0";
            heroBox.SelectedIndex = Math.Max(0, choices.FindIndex(c => c.Id == hero));

            void FillForms(string heroId, string want)
            {
                List<int> forms = heroId == "0" ? [0] : Forms(heroId, entries);
                formBox.ItemsSource = forms.Select(f => $"form {f}").ToList();
                formBox.IsVisible = forms.Count > 1;
                formBox.Tag = forms;
                formBox.SelectedIndex = Math.Max(0, forms.IndexOf(int.TryParse(want, out var w) ? w : 0));
            }
            void Apply()
            {
                if (heroBox.SelectedIndex < 0) return;
                var heroId = choices[heroBox.SelectedIndex].Id;
                var forms = (List<int>)formBox.Tag ?? [0];
                var form = forms.ElementAtOrDefault(Math.Max(0, formBox.SelectedIndex));
                Retarget(new Dictionary<string, string> { ["HeroID"] = heroId, ["SculptID"] = form.ToString() }, -1);
            }
            FillForms(hero, keys.GetValueOrDefault("SculptID"));
            heroBox.SelectionChanged += (_, _) => { FillForms(choices[Math.Max(0, heroBox.SelectedIndex)].Id, "0"); Apply(); };
            formBox.SelectionChanged += (_, _) => Apply();
            panel.Children.Add(row);
            note.Text = JoinNote(l, set, t);
            panel.Children.Add(note);
            return panel;
        }

        // Any other trigger: one of the set's entries, and -- where the game picks new ones --
        // key values of your own.
        var entryBox = new ComboBox
        {
            ItemsSource = entries.Select(e => EntryText(set, e)).ToList(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var current = keys.Count > 0 ? VoiceTriggers.Find(entries, keys) : entries.ElementAtOrDefault(index);
        entryBox.SelectedIndex = current is null ? -1 : entries.IndexOf(current);
        panel.Children.Add(entryBox);

        var inputs = new Dictionary<string, AutoCompleteBox>();
        if (t.NewEntry && t.Keys is { Length: > 0 })
        {
            var grid = new StackPanel { Spacing = 6 };
            foreach (var k in t.Keys)
            {
                var box = new AutoCompleteBox
                {
                    ItemsSource = entries.Select(e => e.Keys.GetValueOrDefault(k) ?? "").Where(v => v.Length > 0).Distinct().ToList(),
                    Text = keys.GetValueOrDefault(k) ?? "",
                    MinimumPrefixLength = 0,
                    FilterMode = AutoCompleteFilterMode.Contains,
                    PlaceholderText = k,
                };
                ToolTip.SetTip(box, k);
                inputs[k] = box;
                grid.Children.Add(box);
            }
            panel.Children.Add(Muted("or your own, for a new group:"));
            panel.Children.Add(grid);
        }

        entryBox.SelectionChanged += (_, _) =>
        {
            if (_quiet || entryBox.SelectedIndex < 0) return;
            var e = entries[entryBox.SelectedIndex];
            if (HealDeferred(set, item, t, e.Keys))
            {
                note.Text = HealNote;
                _quiet = true;
                entryBox.SelectedIndex = CurrentEntry(l, t, entries) is { } now ? entries.IndexOf(now) : -1;
                _quiet = false;
                return;
            }
            if (inputs.Count > 0)
            {
                _quiet = true;
                foreach (var (k, box) in inputs) box.Text = e.Keys.GetValueOrDefault(k) ?? "";
                _quiet = false;
            }
            Retarget(e.Keys, e.Index);
        };
        foreach (var (k, box) in inputs)
            box.TextChanged += (_, _) =>
            {
                if (_quiet) return;
                // Numbers as the game writes them ("0123" is 123), so a typed value finds its entry.
                var typed = inputs.ToDictionary(i => i.Key, i =>
                {
                    var v = (i.Value.Text ?? "").Trim();
                    var numeric = entries.Count > 0 && entries.All(e => int.TryParse(e.Keys.GetValueOrDefault(i.Key), out _));
                    return numeric && int.TryParse(v, out var n) ? n.ToString() : v;
                });
                var bad = KeyProblem(t, entries, typed);
                if (bad is not null) { note.Text = bad; return; }
                var match = VoiceTriggers.Find(entries, typed);
                _quiet = true;
                entryBox.SelectedIndex = match is null ? -1 : entries.IndexOf(match);
                _quiet = false;
                Retarget(typed, -1);
            };
        note.Text = JoinNote(l, set, t);
        panel.Children.Add(note);
        return panel;
    }

    /// <summary>
    /// What is wrong with typed key values, or null. A key the game stores as a number has to
    /// be one, or the build cannot write it; the existing entries say which keys are numbers.
    /// A new entry whose trigger names a key it must not leave at 0 is one the game never picks.
    /// </summary>
    private static string KeyProblem(VoiceTriggers.Trigger t, List<VoiceTriggers.Entry> entries, Dictionary<string, string> typed)
    {
        foreach (var (k, v) in typed)
        {
            if (v.Length == 0) return $"{k} is empty.";
            var numeric = entries.Count > 0 && entries.All(e => int.TryParse(e.Keys.GetValueOrDefault(k), out _));
            if (numeric && !int.TryParse(v, out _)) return $"{k} is a number in this voice item.";
        }
        if (t.PickKey is { } pk && VoiceTriggers.Find(entries, typed) is null)
        {
            var value = typed.GetValueOrDefault(pk);
            if (!int.TryParse(value, out var n) || n == 0)
                return $"A new entry needs {pk}: the game never picks one left at 0.";
            if (entries.Any(e => VoiceItemPath.SameKey(e.Keys.GetValueOrDefault(pk), value)))
                return $"An entry with {pk} {value} exists, and the game picks it for every buff from that ability: pick that entry above instead.";
        }
        return null;
    }

    private const string HealNote =
        "This hero's heals are voiced by \"Healed\" and \"Healed while low\" instead: the game never picks a heal entry here.";

    /// <summary>What the line's target amounts to: joining an entry's lines, or a new entry.</summary>
    private string JoinNote(VoiceLine l, VoiceSet set, VoiceTriggers.Trigger t)
    {
        var entries = EntriesOf(l, set, t);
        if (HealDeferred(set, l.ItemIn(set), t, VoiceTriggers.Condition(l).Keys)) return HealNote;
        var entry = CurrentEntry(l, t, entries);
        var others = Project.VoiceLines.Count(o => o != l && o.Set == l.Set && o.Target == l.Target);
        var yours = others > 0 ? $" Your {others} other line{(others == 1 ? "" : "s")} here join{(others == 1 ? "s" : "")} it too." : "";
        if (entry is null)
            return t.NewEntry
                ? "The game has no lines for this, so it plays only yours." + yours
                : "This hero has no such group.";
        var n = entry.Voices.Count;
        var sample = n > 0 ? $", such as \"{SubtitleOf(set, entry.Voices[0])}\"" : "";
        return $"Joins {n} line{(n == 1 ? "" : "s")} the game already has here{sample}; one is picked at random." + yours;
    }

    // ---- the render harness -----------------------------------------------------------------

    /// <summary>
    /// What a person would do, done through the same controls, so a render shows the window
    /// as it is after real use: pick a set and a trigger, add a line, pick its condition in the
    /// composer, type its subtitle. Returns what each step left behind.
    /// </summary>
    internal string DriveForShot(Action pump)
    {
        var log = new System.Text.StringBuilder();
        void PickSet(string heroId, bool own = false) =>
            SetFilter.SelectedIndex = _sets.FindIndex(s => s.HeroId == heroId && s.IsDefault != own) + 1;
        void PickTrigger(string field) => Triggers.SelectedItem = Triggers.Items.OfType<ListBoxItem>().First(i => (i.Tag as VoiceTriggers.Trigger)?.Field == field);
        void Add()
        {
            var t = NewLine();
            while (!t.IsCompleted) { pump(); Thread.Sleep(10); }
            pump();
        }
        // The first of these triggers the picked set and form can take a line for.
        string AddFirst(params string[] fields)
        {
            foreach (var f in fields)
            {
                PickTrigger(f);
                if (!BtnNewLine.IsEnabled) continue;
                Add();
                return f;
            }
            return null;
        }
        IEnumerable<T> InComposer<T>() => ComposerBody.GetLogicalDescendants().OfType<T>();
        void Type(string text) => InComposer<TextBox>().First(b => b.PlaceholderText?.StartsWith("What the subtitle") == true).Text = text;
        void Hero(string name)
        {
            var box = InComposer<ComboBox>().First();
            box.SelectedIndex = ((IEnumerable<string>)box.ItemsSource).ToList().FindIndex(s => s.StartsWith(name, StringComparison.OrdinalIgnoreCase));
        }

        PickSet("1024");
        PickTrigger("KillVoices");
        Add(); Hero("Iron Man"); Type("Not so invincible now, Stark.");
        Add(); Hero("Iron Man"); Type("Thy armor makes a fine coffin.");
        PickTrigger("HealthPackVoices");
        Add(); Type("A little life, for the Queen of Hel.");
        InComposer<CheckBox>().First(c => (string)c.Content == "Enemies").IsChecked = true;
        PickTrigger("BuildingDestroyedVoices");
        Add(); Type("Another toy broken.");
        // Two voice sets of one hero, which share his voice bank: Loki's own and a skin's.
        PickSet("1016");
        PickTrigger("HealthPackVoices");
        Add(); Type("Loki, patched up.");
        PickSet("1016", own: true);
        PickTrigger("HealthPackVoices");
        Add(); Type("Loki in a different coat, patched up.");
        // Two voice sets sharing one VoiceItem: Spider-Man's own and his 505 skin's table.
        PickSet("1036");
        PickTrigger("HealthPackVoices");
        Add(); Type("Spidey, patched up.");
        PickSet("1036", own: true);
        PickTrigger("HealthPackVoices");
        Add(); Type("Spidey in a different suit, patched up.");
        // A hero with one VoiceItem per form: a line on the second form only.
        PickSet("1011");
        ItemFilter.SelectedIndex = 1;
        log.AppendLine("  Bruce Banner form 2: " + (AddFirst("KillVoices", "UltimateVoices", "RebornVoices", "HealthPackVoices") ?? "NO TRIGGER AVAILABLE"));
        Type("The other guy says hi.");
        // Ability lines (an enum key), and an entry that differs only by its condition.
        PickSet("1024");
        PickTrigger("AbilitiesVoices");
        Add(); Type("A new ability line for Hela.");
        PickSet("1016");
        PickTrigger("AbilitiesVoices");
        Add();
        var advance = InComposer<ComboBox>().First();
        advance.SelectedIndex = ((IEnumerable<string>)advance.ItemsSource).ToList().FindIndex(s => s.Contains("Advance"));
        log.AppendLine($"  Loki Advance entry picked: index {advance.SelectedIndex}");
        Type("Loki, advanced.");
        // The fourth audience: left as the template has it, and set by hand.
        PickSet("1024");
        PickTrigger("ApplyBuffVoices");
        Add(); Type("Hela's buff, heard as its siblings are.");
        PickTrigger("TakeBuffVoices");
        Add(); Type("Hela takes a buff, not heard by the one involved.");
        InComposer<CheckBox>().First(c => (string)c.Content == "Those it involves").IsChecked = false;
        PickSet("1024");
        pump();
        _typing.Stop();
        _owner.VoiceLinesChanged();

        foreach (var l in Project.VoiceLines)
            log.AppendLine($"  {l.VoiceId}  {l.Target}{(l.Item is null ? "" : "  in " + l.Item[(l.Item.LastIndexOf('/') + 1)..])}  \"{l.Subtitle}\"  " +
                           $"self={l.HearSelf} allies={l.HearAllies} enemies={l.HearEnemies} relevant={(l.HearRelevant?.ToString() ?? "as template")}");

        // Leave the first Iron Man line in the composer, under "All your lines".
        Triggers.SelectedIndex = 0;
        Lines.SelectedIndex = 0;
        pump();
        log.AppendLine("  composer: " + string.Join(" | ", ComposerBody.GetLogicalDescendants().OfType<TextBlock>()
                                                         .Select(b => b.Text).Where(s => !string.IsNullOrEmpty(s))));
        log.Append("  status: " + Status.Text);
        return log.ToString();
    }

    /// <summary>The render harness: the announcer's lines looked at, replaced and given alternatives.</summary>
    internal async Task TestSpeakers(string dir, string audio, Action<string, bool, string> check, Action<string> shoot, Action pump)
    {
        string Copy(string name) { var to = System.IO.Path.Combine(dir, name + System.IO.Path.GetExtension(audio)); System.IO.File.Copy(audio, to, true); return to; }
        List<T> Shown<T>() => Lines.Items.OfType<ListBoxItem>().Select(i => i.Tag).OfType<T>().ToList();
        async Task Until(Func<bool> done)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!done() && clock.Elapsed.TotalSeconds < 30) { pump(); await Task.Delay(10); }
        }
        await Until(() => _speakers.Count > 0);
        check("the other voices are listed", _speakers.Count >= 25 && _speakers[0].Id == VoiceSpeaker.Galacta, $"{_speakers.Count}");
        SetFilter.SelectedIndex = _sets.Count + 1;
        await Until(() => _clips.ContainsKey(VoiceMedia.Others));
        pump();
        check("Galacta's lines are listed", Shown<SpokenLine>().Count == _speaker.Lines.Count, $"{Shown<SpokenLine>().Count}");
        shoot("9-announcer");
        Search.Text = "ko double";
        pump();
        var line = Shown<SpokenLine>().Single(s => s.Line.VoiceId == 40170030);
        Pick(line);
        check("it has audio", ClipOf(line) is not null, "");
        await Dropped(line, [Copy("My double KO"), Copy("Another double KO")]);
        pump();
        check("two files take turns with it", AlternativesOf(line.Line).Count == 2 && AlternativesOf(line.Line).All(l => StagedOn(l.MediaId) is not null), Status.Text);
        await Dropped(AlternativesOf(line.Line)[1], [Copy("Third double KO")]);
        check("one's file can be changed", StagedOn(AlternativesOf(line.Line)[1].MediaId)?.FileName.StartsWith("Third") == true, Status.Text);
        await Dropped(line, [Copy("My replacement KO")]);
        pump();
        check("and hers replaced beside them", StagedOn(ClipOf(line).MediaId) is not null && AlternativesOf(line.Line).Count == 2, Status.Text);
        Pick(line);
        Compose();
        shoot("10-takes-turns");
        // How the three play, set in the panel: the shares, the game's line left out, order, one alongside.
        PlaybackPanel Panel() => ComposerBody.GetLogicalDescendants().OfType<PlaybackPanel>().Single();
        var panel = Panel();
        await Until(() => panel.Ready.IsCompleted);
        pump();
        uint mine0 = AlternativesOf(line.Line)[0].Ids.SoundId, mine1 = AlternativesOf(line.Line)[1].Ids.SoundId;
        check("the panel has the line and both files", panel.Rule.Items.Count == 3 && panel.Look.Now is null, $"{panel.Rule.Items.Count}");
        panel.SetChance(mine0, 80);
        panel.SetChance(mine1, 20);
        panel.SetChance(panel.Look.Template.Value, 0);
        check("80 to 20 with the game's line left out is heard so", Math.Abs(panel.Rule.Shares()[mine0] - 0.8) < 0.001, panel.Rule.Said());
        pump();
        shoot("10b-chances");
        panel.Set(panel.Rule with { Order = PlayOrder.InOrder, All = true, Between = PlayBetween.Pause, Seconds = 0.5 });
        panel.Move(mine1, -1);
        check("in order, one after another, the second first", panel.Rule.Items.First(i => i.Chance > 0).Sound == mine1 && Project.Playbacks.Count == 1, panel.Rule.Said());
        pump();
        shoot("10c-in-order");
        _owner.SetAlongside(panel.Look, AlternativesOf(line.Line)[0], true);
        check("a file can play along instead", panel.Rule.Items.Count == 2 && _owner.FilesOn(panel.Look).Count(l => !l.Alternative) == 1, panel.Rule.Said());
        _owner.SetAlongside(panel.Look, AlternativesOf(line.Line)[0], false);
        check("and join the others again", panel.Rule.Items.Count == 3 && panel.Rule.Items[^1].Sound == mine0, "");
        await TakeTurns(line, Copy("Unwanted"));
        RemoveAlternative(AlternativesOf(line.Line)[2]);
        check("and leaves the rule", panel.Rule.Items.Count == 3 && Project.Playbacks.Count == 1, "");
        check("one is removed with its audio", AlternativesOf(line.Line).Count == 2 && !_owner.StagedFiles.Any(p => p.FileName.StartsWith("Unwanted")), "");
        Search.Text = "";
        var wrong = 0;
        for (var i = 0; i < _speakers.Count; i++)
        {
            SetFilter.SelectedIndex = _sets.Count + 1 + i;
            pump();
            if (Shown<SpokenLine>().Count != _speakers[i].Lines.Count) wrong++;
        }
        check("every other voice opens", wrong == 0, "");
        SetFilter.SelectedIndex = _sets.Count + 2;
        shoot("11-other-voice");
    }

    /// <summary>The render harness: a hero's moment looked at, heard, replaced and added to, through what the controls call.</summary>
    internal async Task TestVoiceTab(string dir, string audio, Action<string, bool, string> said, Action<string> shoot, Action pump)
    {
        void check(string what, bool ok, string detail = "") => said(what, ok, detail);
        void Hero(string id) { SetFilter.SelectedIndex = _sets.FindIndex(s => s.HeroId == id && s.IsDefault) + 1; }
        void Moment(string field) => Triggers.SelectedItem = Triggers.Items.OfType<ListBoxItem>().First(i => (i.Tag as VoiceTriggers.Trigger)?.Field == field);
        List<T> Shown<T>() => Lines.Items.OfType<ListBoxItem>().Select(i => i.Tag).OfType<T>().ToList();
        string Copy(string name) { var to = System.IO.Path.Combine(dir, name + System.IO.Path.GetExtension(audio)); System.IO.File.Copy(audio, to, true); return to; }

        check("opens on a hero, with the game's lines listed", _set is not null && Shown<GameLine>().Count > 0, $"{_set?.Label}, {Shown<GameLine>().Count} lines");
        shoot("1-opened");

        Hero("1024");
        Moment("KillVoices");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!_clips.ContainsKey("1024") && clock.Elapsed.TotalSeconds < 30) { pump(); await Task.Delay(10); }
        var lines = Shown<GameLine>();
        check("the game's lines have audio", lines.Count > 0 && lines.All(g => ClipOf(_set, g.VoiceId) is not null), $"{lines.Count} lines, banks read in {clock.ElapsedMilliseconds} ms");
        var first = lines[0];
        var clip = ClipOf(_set, first.VoiceId);
        var own = _owner.VoiceBytes(clip.MediaId, clip.Bank, original: false);
        check("a game line plays the game's clip", own is { Length: > 1000 } && BnkBuilder.Seconds(own) > 0.2, $"{BnkBuilder.Seconds(own):0.0} s");

        Pick(first);
        shoot("2-game-line");
        await Dropped(first, [Copy("My replacement")]);
        pump();
        check("a file dropped on it replaces it", StagedOn(clip.MediaId)?.FileName.StartsWith("My replacement") == true, Status.Text);
        check("and is what plays", _owner.VoiceBytes(clip.MediaId, clip.Bank, false) is { } now && !now.AsSpan().SequenceEqual(own));
        check("the game's own can still be heard", _owner.VoiceBytes(clip.MediaId, clip.Bank, true).AsSpan().SequenceEqual(own));
        check("it stays picked", _picked is GameLine g0 && g0.VoiceId == first.VoiceId);
        shoot("3-replaced");
        _owner.UnstageVoice(clip.MediaId);
        pump();
        check("undone, the game's plays again", _owner.VoiceBytes(clip.MediaId, clip.Bank, false).AsSpan().SequenceEqual(own));
        await Dropped(first, [Copy("My replacement")]);

        var group = Shown<Group>().First(g => g.Entry?.Voices.Count > 0);
        await Dropped(group, [Copy("Line one"), Copy("Line two")]);
        pump();
        var mine = Project.VoiceLines.ToList();
        check("two files dropped on a heading make two lines there", mine.Count == 2 && mine.All(l => l.Target == group.Target && HasAudio(l)), Status.Text);
        mine[0].Subtitle = "First new line";
        mine[1].Subtitle = "Second new line";
        RefreshLines();
        Pick(mine[1]);
        Compose();
        shoot("4-your-line");
        Pick(Shown<Group>().First(g => g.Target == group.Target));
        shoot("5-group");

        // A search finds a line by what it says, in the moments and in the list.
        var word = SubtitleOf(_set, first.VoiceId).Split(' ').OrderByDescending(x => x.Length).First().Trim('.', ',', '!', '?');
        Search.Text = word;
        pump();
        var hits = Shown<GameLine>();
        check("search narrows the list", hits.Count > 0 && hits.Count < lines.Count && hits.Any(g => g.VoiceId == first.VoiceId), $"\"{word}\": {hits.Count} of {lines.Count}");
        shoot("6-search");
        Search.Text = "";
        pump();
        Moment("AbilitiesVoices");
        shoot("7-abilities");
        Triggers.SelectedIndex = 0;
        shoot("8-yours");
        check("your lines are listed together", Shown<VoiceLine>().Count == 2);

        // Every hero, form and moment draws, and each of the game's lines is listed.
        int sets = 0, moments = 0, wrong = 0;
        for (var i = 1; i <= _sets.Count; i++)
        {
            SetFilter.SelectedIndex = i;
            sets++;
            foreach (var t in VoiceTriggers.All.Where((_, n) => (n + i) % 6 == 0))
            {
                Moment(t.Field);
                moments++;
                if (Shown<GameLine>().Count != EntriesOf(_set, _item, t).Sum(e => e.Voices.Count)) wrong++;
            }
        }
        check("every hero opens", wrong == 0 && sets > 40, $"{sets} voice sets, {moments} moments");
        Hero("1024");
        Moment("KillVoices");
        pump();
        _typing.Stop();
        _owner.VoiceLinesChanged();
    }

    // ---- small parts ------------------------------------------------------------------------

    private Button DeleteButton(VoiceLine l)
    {
        // Two clicks, not a dialog: the second within a few seconds of the first deletes.
        var b = new Button { Content = "Delete line", Classes = { "tool" } };
        var armed = false;
        var disarm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        disarm.Tick += (_, _) => { disarm.Stop(); armed = false; b.Content = "Delete line"; };
        b.Click += (_, _) =>
        {
            if (!armed)
            {
                armed = true;
                b.Content = HasAudio(l) ? "Click again: deletes it and unstages its audio" : "Click again to delete";
                disarm.Start();
                return;
            }
            disarm.Stop();
            Delete(l);
        };
        return b;
    }

    private CheckBox Flag(string label, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = label, IsChecked = value, Foreground = Palette.Fg };
        c.IsCheckedChanged += (_, _) => { if (_quiet) return; set(c.IsChecked == true); _owner.VoiceLinesChanged(); };
        return c;
    }

    private static Control Field(string label, Control content)
    {
        var panel = new StackPanel { Spacing = 5, Margin = new Avalonia.Thickness(0, 4, 0, 0) };
        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, Foreground = Palette.Fg });
        panel.Children.Add(content);
        return panel;
    }

    private static TextBlock Muted(string text) =>
        new() { Text = text, Foreground = Palette.Muted, TextWrapping = TextWrapping.Wrap };
}
