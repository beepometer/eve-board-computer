using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using EveBoardComputer.Computer;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed class ShareActions
{
    internal FightShareFields Fields { get; private set; }
    internal StackPanel View { get; }

    internal ShareActions(Window owner, Action<Func<Task>> run, Action<string?> feedback, CancellationToken stop,
        ShareReport report, bool expanded, Control? source = null, Control? link = null,
        Func<Control>? ask = null, Action<bool>? expansionChanged = null)
    {
        var options = Column();
        options.IsVisible = expanded;
        var share = BoardControls.Action(expanded ? "Close" : "Share", null);
        share.Name = "share";
        share.IsEnabled = true;
        share.Click += (_, _) =>
        {
            options.IsVisible = !options.IsVisible;
            share.Content = options.IsVisible ? "Close" : "Share";
            expansionChanged?.Invoke(options.IsVisible);
        };

        var tools = Row();
        tools.Margin = new Thickness(0, 5, 0, 5);
        if (source is not null) tools.Children.Add(source);
        tools.Children.Add(share);
        if (ask is not null) tools.Children.Add(ask());
        if (link is not null) tools.Children.Add(link);

        var include = Row(Caption("Include", Dim), FieldToggle("Pilot", report.Pilot, FightShareFields.Pilot),
            FieldToggle("Ship", report.Ship, FightShareFields.Ship), FieldToggle("Location", report.Location, FightShareFields.Location));
        include.Margin = new Thickness(3, 1, 0, 4);
        var copy = BoardControls.Action("Copy summary", () => run(async () =>
        {
            if (owner.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(report.Text(Fields));
            if (!stop.IsCancellationRequested) feedback("Copied");
        }));
        copy.HorizontalAlignment = HorizontalAlignment.Left;
        options.Children.Add(include);
        options.Children.Add(copy);
        View = Column(tools, options);

        CheckBox FieldToggle(string label, string? value, FightShareFields field)
        {
            var toggle = FlightControls.CompactToggle(label, false, enabled => Fields = enabled ? Fields | field : Fields & ~field);
            toggle.IsEnabled = value is not null;
            return toggle;
        }
    }
}
