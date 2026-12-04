using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace EveBoardComputer.Desktop;

internal static class BoardTray
{
    internal static string[] Labels(bool muted) =>
        ["Open", "Analyze clipboard", "Fights", muted ? "Resume alerts" : "Mute 30 min", "Pair phone", "Quit"];

    internal static WindowIcon LoadIcon(bool muted)
    {
        var asset = muted ? "app-muted.png" : "app-256.png";
        using var stream = AssetLoader.Open(new Uri($"avares://eve-board-computer/Assets/{asset}"));
        return new WindowIcon(stream);
    }

    internal static Window Sample(string name)
    {
        if (name.StartsWith("tray-reroute-", StringComparison.Ordinal))
        {
            var notice = name == "tray-reroute-retry" ? BoardNotice.From(BoardSample.Reroute("auto")) with { Detail = "Stop not saved. Retry." }
                : BoardNotice.From(BoardSample.Reroute(name["tray-reroute-".Length..]));
            return Popup(notice, () => { }, () => { });
        }
        var muted = name == "tray-muted";
        var rows = BoardControls.Column();
        foreach (var label in Labels(muted))
        {
            var line = BoardControls.Label(label);
            line.Margin = new Thickness(10, 1, 0, 0);
            line.Height = 21;
            rows.Children.Add(line);
        }
        return new Window { Icon = LoadIcon(muted), Content = new Border { BorderBrush = BoardControls.Edge, BorderThickness = new Thickness(1),
            Background = BoardControls.Surface, Child = rows, Padding = new Thickness(0, 1) } };
    }

    internal static Window Popup(BoardNotice notice, Action invoke, Action dismiss) => new()
    {
        Width = 354, SizeToContent = SizeToContent.Height, WindowDecorations = WindowDecorations.None,
        CanResize = false, ShowActivated = false, Topmost = true, ShowInTaskbar = false,
        Title = notice.Title, Content = notice.Card(invoke, dismiss), Background = BoardControls.Surface
    };
}
