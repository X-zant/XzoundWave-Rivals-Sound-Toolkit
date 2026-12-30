using Avalonia.Controls;
using Avalonia.Media;

namespace MRAudioKit.UI;

/// <summary>Right-click › How this event plays…: <see cref="PlaybackPanel"/> for the event of any sound.</summary>
public partial class PlaybackWindow : Window
{
    internal PlaybackPanel Panel { get; }

    public PlaybackWindow() => InitializeComponent();

    internal PlaybackWindow(MainWindow owner, SoundRow row) : this()
    {
        Body.Children.Add(new TextBlock { Text = row.EventName ?? row.EventHash.ToString(), FontWeight = FontWeight.SemiBold,
                                          Foreground = Palette.Fg, TextWrapping = TextWrapping.Wrap });
        Panel = new PlaybackPanel(owner, row.Bank, row.EventHash, row.MediaId, "The game's sound",
                                  path => owner.AddAlternativeTo(row, path), () => Status.Text = "Build mod puts it in the game.",
                                  s => Status.Text = s);
        Body.Children.Add(Panel);
    }
}
