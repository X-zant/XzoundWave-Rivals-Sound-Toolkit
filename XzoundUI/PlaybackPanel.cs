using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace MRAudioKit.UI;

/// <summary>
/// How an event plays its sounds, for the author to set: which comes next, one or all of them, what
/// lies between them, how often each is picked, and which files join in or play along. Used by the
/// voice-lines window and by <see cref="PlaybackWindow"/>; the settings are the project's, and Build
/// mod writes them (<see cref="EventPlayback"/>).
/// </summary>
public sealed class PlaybackPanel : StackPanel
{
    private readonly MainWindow _owner;
    private readonly string _bank;
    private readonly uint _event, _media;
    private readonly string _line;
    private readonly Func<string, Task> _add;
    private readonly Action _changed;
    private readonly Action<string> _say;
    private EventLook _look;

    /// <param name="line">what to call the game's sound here</param>
    /// <param name="add">adds a file to the event, asking for one when given none</param>
    /// <param name="changed">the project's files or rule changed</param>
    public PlaybackPanel(MainWindow owner, string bank, uint ev, uint media, string line,
                         Func<string, Task> add, Action changed, Action<string> say)
    {
        (_owner, _bank, _event, _media, _line, _add, _changed, _say) = (owner, bank, ev, media, line, add, changed, say);
        Spacing = 8;
        Children.Add(Muted("reading…"));
        Ready = Load();
    }

    internal Task Ready { get; }
    internal EventLook Look => _look;

    private async Task Load()
    {
        try { _look = await _owner.LookAt(_bank, _event, _media); }
        catch (Exception ex)
        {
            Children.Clear();
            Children.Add(Muted("This event could not be read: " + Trouble.Of(ex)));
            return;
        }
        Draw();
    }

    internal PlayRule Rule => _owner.RuleOf(_look);

    /// <summary>Set the rule and show it.</summary>
    internal void Set(PlayRule rule, bool redraw = true)
    {
        _owner.SetRule(_look, rule);
        if (redraw) Draw();
        _changed();
    }

    /// <summary>
    /// One sound's chance. With repeats kept away as far as they can be, the sounds go round and
    /// chances mean nothing, so setting one gives the draw room to use it.
    /// </summary>
    internal void SetChance(uint sound, double chance, bool redraw = true)
    {
        var rule = Rule;
        rule = rule with { Items = [.. rule.Items.Select(i => i.Sound == sound ? i with { Chance = chance } : i)] };
        var on = rule.Items.Where(i => i.Chance > 0).ToList();
        if (rule is { Order: PlayOrder.Random, All: false } && on.Count > 1 && rule.AvoidRepeat >= on.Count - 1 && on.Any(i => i.Chance != on[0].Chance))
        {
            rule = rule with { AvoidRepeat = on.Count - 2 };
            redraw = true;
        }
        Set(rule, redraw);
    }

    internal void Move(uint sound, int by)
    {
        var items = Rule.Items.ToList();
        var at = items.FindIndex(i => i.Sound == sound);
        if (at < 0 || at + by < 0 || at + by >= items.Count) return;
        (items[at], items[at + by]) = (items[at + by], items[at]);
        Set(Rule with { Items = items });
    }

    private void Draw()
    {
        Children.Clear();
        if (_look is null) { Children.Add(Muted("The game has no .bnk for this event.")); return; }
        if (_look.Template is null)
        {
            Children.Add(Muted($"How this plays cannot be changed: {_look.Why}. Its audio can still be replaced."));
            return;
        }
        var files = _owner.FilesOn(_look);
        var rule = Rule;
        var on = rule.Items.Count(i => i.Chance > 0);
        var shares = new List<(TextBlock Text, uint Sound)>();
        var along = files.Count(l => !l.Alternative);
        var said = new TextBlock { Text = Says(rule, along), Foreground = Palette.Fg, TextWrapping = TextWrapping.Wrap };

        if (rule.Items.Count > 1)
        {
            Children.Add(Choice("Each time", ["Play one sound", "Play all, one after another"], rule.All ? 1 : 0,
                                i => Set(Rule with { All = i == 1 })));
            Children.Add(Choice("Order", ["Random", "Shuffle: all once before repeats", "In the order below"], (int)rule.Order,
                                i => Set(Rule with { Order = (PlayOrder)i })));
            if (rule.All)
            {
                Children.Add(Choice("Between them", ["Nothing", "A pause", "A crossfade", "Start one every…"], (int)rule.Between,
                                    i => Set(Rule with { Between = (PlayBetween)i, Seconds = Rule.Seconds > 0 ? Rule.Seconds : 1 })));
                if (rule.Between != PlayBetween.Nothing)
                    Children.Add(Labelled("Seconds", Number(rule.Seconds, 0.01, 600, v => { Set(Rule with { Seconds = v }, false); said.Text = Says(Rule, _owner.FilesOn(_look).Count(l => !l.Alternative)); })));
            }
            if (rule.Order != PlayOrder.InOrder && on > 1)
                Children.Add(Choice("Repeats", [.. Enumerable.Range(0, Math.Min(on, 8)).Select(n => n switch
                                    { 0 => "Allowed", 1 => "Never twice in a row", _ => $"Never one of the last {n}" })],
                                    Math.Clamp(rule.AvoidRepeat, 0, Math.Min(on, 8) - 1), i => Set(Rule with { AvoidRepeat = i })));
            Children.Add(said);
        }
        else Children.Add(Muted("Only this plays. Add a file, then choose how they play together."));

        var buttons = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        buttons.Children.Add(Press("+ Add a file…", async () => { await _add(null); Draw(); }, key: true));
        if (_owner.RuleIsSet(_look)) buttons.Children.Add(Press("Reset how it plays", () => Set(null)));
        Children.Add(buttons);

        var byChance = rule.Order == PlayOrder.Random;
        for (var k = 0; k < rule.Items.Count; k++) Children.Add(ItemRow(rule, k, files, byChance, shares, said));
        foreach (var l in files.Where(l => !l.Alternative)) Children.Add(FileCard(l, null, []));
        ShowShares(shares);

        if (_look.Others.Count > 0)
            Children.Add(Muted($"The game plays these same sounds from {_look.Others.Count} other event(s), which change with this one: " +
                               string.Join(", ", _look.Others.Take(3)) + (_look.Others.Count > 3 ? "…" : ".")));
    }

    private static string Says(PlayRule rule, int along) =>
        rule.Said() + (along == 0 ? "" : along == 1 ? " Your other file plays along every time." : $" {along} more files play along every time.");

    private void ShowShares(List<(TextBlock Text, uint Sound)> shares)
    {
        var rule = Rule;
        var s = rule.Shares();
        foreach (var (text, sound) in shares)
            text.Text = rule.Items.First(i => i.Sound == sound).Chance <= 0 ? "left out"
                      : rule.All ? "" : $"{s.GetValueOrDefault(sound) * 100:0}% of plays";
    }

    private Control ItemRow(PlayRule rule, int at, List<ProjectLayer> files, bool byChance, List<(TextBlock, uint)> shares, TextBlock said)
    {
        var item = rule.Items[at];
        var actions = new List<Control>();
        if (rule.Items.Count > 1)
        {
            if (item.Chance > 0 && byChance)
                actions.Add(Labelled("Chance", Number(item.Chance, 0.1, 100, v =>
                {
                    SetChance(item.Sound, v, redraw: false);
                    ShowShares(shares);
                    said.Text = Says(Rule, _owner.FilesOn(_look).Count(l => !l.Alternative));
                })));
            if (rule.Order == PlayOrder.InOrder)
            {
                actions.Add(Press("▲", () => Move(item.Sound, -1), on: at > 0));
                actions.Add(Press("▼", () => Move(item.Sound, 1), on: at < rule.Items.Count - 1));
            }
            var others = rule.Items.Any(i => i.Sound != item.Sound && i.Chance > 0);
            actions.Add(item.Chance > 0 ? Press("Leave out", () => SetChance(item.Sound, 0), on: others)
                                        : Press("Put back", () => SetChance(item.Sound, PlayRule.Even)));
        }
        if (files.FirstOrDefault(l => l.Alternative && l.Ids.SoundId == item.Sound) is { } mine) return FileCard(mine, item, actions, shares);

        var media = _look.Sounds.FirstOrDefault(s => s.Sound == item.Sound).Media;
        var staged = _owner.StagedFiles.FirstOrDefault(p => p.MediaId == media && media != 0);
        var name = media == 0 ? "A group of the game's sounds"
                 : _look.Sounds.Count == 1 || media == _media ? _line : $"The game's sound {media}";
        return Card(name + (staged is null ? "" : $"\nreplaced with {staged.FileName}"), staged is null ? Palette.Fg : Palette.TagGreen,
                    media == 0 ? null : () => _say(_owner.PlayVoice(media, _look.Bank, name, false)), item, actions, shares);
    }

    private Control FileCard(ProjectLayer l, PlayItem item, List<Control> actions, List<(TextBlock, uint)> shares = null)
    {
        var staged = _owner.StagedFiles.FirstOrDefault(p => p.MediaId == l.MediaId);
        var role = new ComboBox { ItemsSource = new[] { "Is one of these", "Plays along every time" }, SelectedIndex = l.Alternative ? 0 : 1 };
        role.SelectionChanged += (_, _) => { _owner.SetAlongside(_look, l, role.SelectedIndex == 1); Draw(); _changed(); };
        return Card(staged?.FileName ?? "(no audio yet)", staged is null ? Palette.TagRed : Palette.TagPurple,
                    staged is null ? null : () => _say(_owner.PlayVoice(l.MediaId, null, staged.FileName, false)), item,
                    [role, .. actions, Press("Remove", () => { _owner.RemoveLayers([l.MediaId]); Draw(); _changed(); })], shares);
    }

    private static Control Card(string name, IBrush colour, Action play, PlayItem item, List<Control> actions, List<(TextBlock, uint)> shares)
    {
        var top = new Grid { ColumnDefinitions = new("Auto,*,Auto") };
        var button = new Button { Content = "▶", Classes = { "play" }, IsEnabled = play is not null };
        button.Click += (_, _) => play();
        top.Children.Add(button);
        var text = new TextBlock { Text = name, Foreground = colour, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        top.Children.Add(text);
        if (item is not null)
        {
            var share = new TextBlock { Foreground = Palette.Muted, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(share, 2);
            top.Children.Add(share);
            shares?.Add((share, item.Sound));
        }
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(top);
        if (actions.Count > 0)
        {
            var row = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(28, 0, 0, 0) };
            row.Children.AddRange(actions);
            body.Children.Add(row);
        }
        return new Border
        {
            BorderBrush = Palette.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 7, 0, 1),
            Opacity = item is { Chance: <= 0 } ? 0.6 : 1, Child = body,
        };
    }

    private static Button Press(string text, Action act, bool key = false, bool on = true)
    {
        var b = new Button { Content = text, Classes = { "tool" }, IsEnabled = on };
        if (key) b.Classes.Add("key");
        b.Click += (_, _) => act();
        return b;
    }

    private static Control Choice(string label, string[] options, int at, Action<int> set)
    {
        var box = new ComboBox { ItemsSource = options, SelectedIndex = at, HorizontalAlignment = HorizontalAlignment.Stretch };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) set(box.SelectedIndex); };
        var row = new Grid { ColumnDefinitions = new("96,*") };
        row.Children.Add(new TextBlock { Text = label, Foreground = Palette.Muted, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(box, 1);
        row.Children.Add(box);
        return row;
    }

    private static Control Labelled(string label, Control box)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock { Text = label, Foreground = Palette.Muted, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(box);
        return row;
    }

    /// <summary>A number, taken when the box is left or Enter is pressed; anything else puts the old one back.</summary>
    private static TextBox Number(double value, double min, double max, Action<double> set)
    {
        var box = new TextBox { Text = value.ToString("0.##"), Width = 58 };
        void Take()
        {
            if (double.TryParse((box.Text ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v))
            {
                v = Math.Clamp(v, min, max);
                if (Math.Abs(v - value) > 0.0005) { value = v; set(v); }
            }
            box.Text = value.ToString("0.##");
        }
        box.LostFocus += (_, _) => Take();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Take(); };
        return box;
    }

    private static TextBlock Muted(string text) => new() { Text = text, Foreground = Palette.Muted, TextWrapping = TextWrapping.Wrap };
}
