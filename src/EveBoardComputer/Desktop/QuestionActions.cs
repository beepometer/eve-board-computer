using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal static class QuestionActions
{
    internal static Control Create(Window owner, Action<Func<Task>> run, Func<string> question,
        string accessibleName = "Copy question", Action<string?>? feedback = null, CancellationToken stop = default)
    {
        var copy = BoardControls.Action("Copy question", () => run(async () =>
        {
            stop.ThrowIfCancellationRequested();
            await CopyAsync(owner, question(), feedback, stop);
        }));
        AutomationProperties.SetName(copy, accessibleName);

        var preview = new MenuItem { Header = "Preview question" };
        preview.Click += (_, _) => run(async () =>
        {
            stop.ThrowIfCancellationRequested();
            var dialog = Preview(owner, run, question(), feedback, stop);
            using var registration = stop.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(dialog.Close));
            await dialog.ShowDialog(owner);
        });
        var menu = new ContextMenu { Items = { preview } };
        var options = BoardControls.Action("▾", null);
        options.IsEnabled = true;
        options.MinWidth = 46;
        options.ContextMenu = menu;
        options.Click += (_, _) => menu.Open(options);
        AutomationProperties.SetName(options, "Question options");
        var row = Row(copy, options);
        row.Spacing = 1;
        return row;
    }

    internal static Window Preview(Window owner, Action<Func<Task>> run, string question,
        Action<string?>? feedback = null, CancellationToken stop = default)
    {
        var dialog = new Window { Title = "Question", Width = 560, Height = 243, Background = Back, Foreground = Ink,
            FontFamily = Font, FontSize = Body, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var text = Input("Question", question);
        text.IsReadOnly = true;
        text.AcceptsReturn = true;
        text.TextWrapping = TextWrapping.Wrap;
        text.LineHeight = 17;
        text.BorderBrush = Edge;
        text.CornerRadius = new CornerRadius(0);
        text.Padding = new Thickness(5, 3);
        text.VerticalContentAlignment = VerticalAlignment.Top;
        var close = BoardControls.Action("Close", dialog.Close);
        close.IsCancel = true;
        var copy = BoardControls.Action("Copy question", () => run(async () =>
        {
            await CopyAsync(owner, question, feedback, stop);
            if (!stop.IsCancellationRequested) dialog.Close();
        }));
        copy.IsDefault = true;
        var buttons = Row(copy, close);
        buttons.Margin = new Thickness(0, 4, 0, 4);
        DockPanel.SetDock(buttons, Dock.Bottom);
        dialog.Content = new DockPanel { Margin = new Thickness(12), Children = { buttons, text } };
        return dialog;
    }

    private static async Task CopyAsync(Window owner, string question, Action<string?>? feedback, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (owner.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(question);
        if (!stop.IsCancellationRequested) feedback?.Invoke("Question copied to clipboard");
    }
}
