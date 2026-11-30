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
        var ask = Action("Ask", () =>
        {
            if (question() is { } text) CopyAssistantText(text);
        });
        ask.AccessibleName = accessibleName;
        var preview = Action("Preview", () =>
        {
            if (question() is { } text) ShowAskPreview(text);
        });
        preview.AccessibleName = "Preview question";
        return Row(ask, preview);
    }

    private void CopyAssistantText(string text)
    {
        Clipboard.SetText(text);
        Feedback("Copied", Theme.Good);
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
            Text = "Ask",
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
        var copy = Action("Copy", () => { CopyAssistantText(question); dialog.Close(); });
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
