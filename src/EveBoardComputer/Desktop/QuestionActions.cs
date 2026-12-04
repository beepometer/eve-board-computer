using Avalonia.Controls;
using Avalonia.Input.Platform;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal static class QuestionActions
{
    internal static Control Create(Window owner, Action<Func<Task>> run, Func<string> question)
    {
        var row = Row(BoardControls.Action("Copy question", () => run(() => owner.Clipboard!.SetTextAsync(question()))));
        row.Spacing = 1;
        row.Children.Add(BoardControls.Action("▾", () =>
        {
            var dialog = new Window { Title = "Question", Width = 560, Height = 243, Background = Back,
                FontFamily = Font, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var text = Input("Question", question());
            text.IsReadOnly = true; text.AcceptsReturn = true; text.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
            var close = BoardControls.Action("Close", dialog.Close);
            var copy = BoardControls.Action("Copy question", () => run(async () =>
            {
                await owner.Clipboard!.SetTextAsync(text.Text);
                dialog.Close();
            }));
            var buttons = Row(copy, close);
            DockPanel.SetDock(buttons, Dock.Bottom);
            dialog.Content = new DockPanel { Margin = new(12), Children = { buttons, text } };
            run(() => dialog.ShowDialog(owner));
        }));
        return row;
    }
}
