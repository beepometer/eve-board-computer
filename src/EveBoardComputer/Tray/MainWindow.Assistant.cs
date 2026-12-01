using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    internal enum AssistantDemo { None, Connected, Saved, BelowFloor }
    internal AssistantDemo DemoAssistant;
    private bool _assistantSeen;

    private bool HasAssistant() => _computer.IsDemo ? DemoAssistant != AssistantDemo.None
        : _assistantSeen || (_assistantSeen = _services.GetRequiredService<AssistantActivity>()
            .Clients().Any(client => client.LastUsed is not null));

    private WriteReceipt? LatestAssistantReceipt(long pilotId, string? kind = null, string? objectId = null)
    {
        if (_computer.IsDemo)
            return DemoAssistant == AssistantDemo.Saved && pilotId == 1 && kind is null
                ? Demo<WriteReceipt>("assistant-fitting") : null;
        return _computer.Receipts?.LatestAssistant(pilotId, kind, objectId);
    }

    private Control AskActions(Func<string?> question, string accessibleName)
    {
        var copy = Action("Copy question", () =>
        {
            if (question() is { } text) CopyAssistantText(text, "Question copied to clipboard");
        });
        copy.AccessibleName = accessibleName;
        copy.Margin = new Padding(0, 4, 1, 4);
        var menu = new ContextMenuStrip { BackColor = Theme.Panel, ForeColor = Theme.Text };
        menu.Items.Add("Preview question", null, (_, _) =>
        {
            if (question() is { } text) ShowAskPreview(text);
        });
        var more = ActionButton("▾");
        more.AccessibleName = "Question options";
        more.Click += (_, _) => menu.Show(more, new Point(0, more.Height));
        more.Disposed += (_, _) => menu.Dispose();
        return Row(copy, more);
    }

    private void CopyAssistantText(string text, string feedback = "Copied")
    {
        Clipboard.SetText(text);
        Feedback(feedback, Theme.Good);
    }

    private void ShowAskPreview(string question)
    {
        using var dialog = CreateAskPreview(question);
        dialog.ShowDialog(this);
    }

    private Form CreateAskPreview(string question)
    {
        var dialog = new Form
        {
            Text = "Question",
            ClientSize = Px(new Size(560, 243)),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            Padding = new Padding(Px(12))
        };
        var text = new TextBox
        {
            Dock = DockStyle.Fill, Text = question.ReplaceLineEndings("\r\n"), ReadOnly = true, Multiline = true,
            ScrollBars = ScrollBars.Vertical, AccessibleName = "Question"
        };
        var copy = Action("Copy question", () => { CopyAssistantText(question, "Question copied to clipboard"); dialog.Close(); });
        var close = ActionButton("Close");
        close.DialogResult = DialogResult.Cancel;
        var buttons = Row(copy, close);
        buttons.Scale(new SizeF(S, S));
        buttons.Dock = DockStyle.Bottom;
        dialog.Controls.AddRange([text, buttons]);
        dialog.AcceptButton = copy;
        dialog.CancelButton = close;
        Theme.Apply(dialog);
        dialog.Shown += (_, _) => { text.Focus(); text.Select(0, 0); };
        return dialog;
    }
}
