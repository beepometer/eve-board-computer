using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal static class QuestionActions
{
    internal static Control Create(Window owner, Action<Func<Task>> run, Func<string?> question,
        string? accessibleName = null, int height = 34)
    {
        var copyQuestion = BoardControls.Action("Copy question", () => run(async () =>
        {
            if (question() is { } instruction && owner.Clipboard is { } clipboard) await clipboard.SetTextAsync(instruction);
        }), height: height);
        if (accessibleName is not null) AutomationProperties.SetName(copyQuestion, accessibleName);
        var row = Row(copyQuestion);
        row.Spacing = 1;
        var options = BoardControls.Action("▾", () =>
        {
            if (question() is not { } instruction) return;
            var dialog = new Window { Title = "Question", Width = 560, Height = 243, Background = Back,
                FontFamily = Font, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var text = Input("Question", instruction);
            text.IsReadOnly = true; text.AcceptsReturn = true; text.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
            var close = BoardControls.Action("Close", dialog.Close);
            var copy = BoardControls.Action("Copy question", () => run(async () =>
            {
                if (question() == instruction && owner.Clipboard is { } clipboard) await clipboard.SetTextAsync(instruction);
                dialog.Close();
            }));
            var buttons = Row(copy, close);
            DockPanel.SetDock(buttons, Dock.Bottom);
            dialog.Content = new DockPanel { Margin = new(12), Children = { buttons, text } };
            run(() => dialog.ShowDialog(owner));
        }, height: height);
        AutomationProperties.SetName(options, "Question options");
        row.Children.Add(options);
        return row;
    }
}
