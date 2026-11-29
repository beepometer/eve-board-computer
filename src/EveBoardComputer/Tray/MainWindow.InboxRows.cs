using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private sealed record InboxBadge(string Text, Color Color);

    private static FlowLayoutPanel InboxSection(string title)
    {
        var card = Column(card: true);
        card.Controls.Add(Section(title).Also(label => label.Margin = new Padding(0, 0, 0, 4)));
        return card;
    }

    private Control InboxRow(string title, string? meta = null, string? time = null, InboxBadge? status = null,
        Color? color = null, Action? open = null, bool external = false, bool separator = true)
    {
        const int width = PageWidth - 32; // Card padding.
        const TextFormatFlags textFlags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        const TextFormatFlags wrapFlags = textFlags | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;
        Control row = open is null ? new Label { AutoSize = false } : Action("", open);
        row.BackColor = Theme.Panel;
        row.Margin = Padding.Empty;
        row.AccessibleName = string.Join(", ", new[] { title, meta, status?.Text, time }.OfType<string>());
        if (external) row.AccessibleDescription = "Open kill";

        using var graphics = CreateGraphics();
        var inset = Px(6);
        var gap = Px(10);
        var timeRight = Px(width - 24);
        var timeWidth = time is null ? 0 : Math.Max(Px(113), Measure(time, Theme.Small).Width);
        var badgeRight = timeRight - (time is null ? 0 : timeWidth + gap);
        var badgeWidth = status is null ? 0 : Measure(status.Text, Theme.Small).Width + inset * 2;
        var titleRight = badgeRight - (status is null ? 0 : badgeWidth + gap);
        var titleWidth = titleRight - inset;
        var titleHeight = Measure(title, Theme.Body, titleWidth).Height;
        var metaHeight = meta is null ? 0 : Measure(meta, Theme.Small, titleWidth).Height + Px(2);
        var badgeHeight = status is null ? 0 : Measure(status.Text, Theme.Small).Height + Px(4);
        var topHeight = Math.Max(titleHeight, badgeHeight);
        var height = inset * 2 + topHeight + metaHeight;
        row.Size = new Size(width, (int)Math.Ceiling(height / S));

        var hover = false;
        if (open is not null)
        {
            row.MouseEnter += (_, _) => { hover = true; row.Invalidate(); };
            row.MouseLeave += (_, _) => { hover = false; row.Invalidate(); };
        }
        row.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.Clear(hover || row.Focused ? Theme.Border : Theme.Panel);
            if (separator)
            {
                using var line = new Pen(Theme.Border);
                g.DrawLine(line, 0, 0, row.ClientSize.Width, 0);
            }
            if (row.Focused)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(row.ClientRectangle, -1, -1), Theme.Gold, Theme.Border);

            Draw(title, Theme.Body, color ?? Theme.Text,
                new Rectangle(inset, inset + (topHeight - titleHeight) / 2, titleWidth, titleHeight), wrapFlags);
            if (meta is not null)
                Draw(meta, Theme.Small, Theme.Dim,
                    new Rectangle(inset, inset + topHeight + Px(2), titleWidth, metaHeight - Px(2)), wrapFlags);
            if (status is not null)
            {
                var badge = new Rectangle(badgeRight - badgeWidth, inset + (topHeight - badgeHeight) / 2, badgeWidth, badgeHeight);
                using var fill = new SolidBrush(status.Color == Theme.Bad ? Color.FromArgb(66, 38, 39)
                    : status.Color == Theme.Warn ? Color.FromArgb(61, 49, 28) : Color.FromArgb(35, 47, 61));
                g.FillRectangle(fill, badge);
                Draw(status.Text, Theme.Small, status.Color, badge, textFlags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            if (time is not null)
                Draw(time, Theme.Small, Theme.Dim, new Rectangle(timeRight - timeWidth, inset, timeWidth, topHeight),
                    textFlags | TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            if (open is not null)
                Draw(external ? "↗" : "›", Theme.Heading, Theme.Cyan,
                    new Rectangle(timeRight, inset, row.ClientSize.Width - timeRight, topHeight),
                    textFlags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            void Draw(string value, Font font, Color ink, Rectangle area, TextFormatFlags flags) =>
                TextRenderer.DrawText(g, value, font, area, ink, flags);
        };
        return row;

        Size Measure(string value, Font font, int maxWidth = int.MaxValue) =>
            TextRenderer.MeasureText(graphics, value, font, new Size(maxWidth, int.MaxValue),
                maxWidth == int.MaxValue ? textFlags | TextFormatFlags.SingleLine : wrapFlags);
    }

    private Control RecentInboxEvents(Alert[] shown)
    {
        var card = InboxSection("Events");
        if (shown.Length == 0) card.Controls.Add(InboxRow("No events", color: Theme.Dim, separator: false));
        foreach (var alert in shown)
        {
            var action = AlertActionFor(alert);
            Action? open = action is { } link ? () => Open(link.Target)
                : TrustFeature.ReviewId(alert) is not null ? () => OpenEvent(alert) : null;
            card.Controls.Add(InboxRow(TrustFeature.InboxText(alert), time: InboxTime(alert.Time),
                status: new(InboxEventKind(alert), alert.Priority >= 2 ? Theme.Warn : Theme.Dim),
                open: open, external: action is not null));
        }
        return card;
    }

    private static string InboxEventKind(Alert alert) => alert.Kind switch
    {
        "market" when alert.RuleId is "contract.first" or "contract.find" => "Contract watch",
        "skills" => "Skills",
        "intel" or "kill" => "Intel",
        "combat" => "Combat",
        "debrief" => "Fight review",
        _ => char.ToUpperInvariant(alert.Kind[0]) + alert.Kind[1..]
    };
}
