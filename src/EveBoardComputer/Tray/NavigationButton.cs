using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace EveBoardComputer.Tray;

internal sealed class NavigationButton : Button
{
    private bool _selected;
    private int _count;

    public NavigationButton(string label)
    {
        Name = Text = AccessibleName = label;
        Size = new Size(112, 36);
        TextAlign = ContentAlignment.MiddleLeft;
        Padding = new Padding(9, 0, 0, 0);
        Margin = new Padding(0, 0, 0, 3);
        Font = Theme.Body;
        UseMnemonic = false;
        FlatAppearance.BorderSize = 0;
    }

    public void SetState(bool selected, int count)
    {
        _selected = selected;
        _count = count;
        BackColor = selected ? Theme.Border : Theme.Panel;
        ForeColor = selected ? Theme.Gold : Theme.Dim;
        FlatAppearance.MouseOverBackColor = selected ? Theme.Border : Theme.Hover;
        FlatAppearance.MouseDownBackColor = Theme.Border;
        var name = selected ? $"{Text}, selected" : Text;
        if (count > 0) name += $", {count} to review";
        if (name == AccessibleName) return;
        AccessibleName = name;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var scale = DeviceDpi / 96f;
        using var gold = new SolidBrush(Theme.Gold);
        if (_selected)
            e.Graphics.FillRectangle(gold, 0, 5 * scale, 2 * scale, Height - 10 * scale);
        if (_count == 0) return;

        var count = _count > 99 ? "99+" : _count.ToString();
        var size = TextRenderer.MeasureText(e.Graphics, count, Theme.Small, Size.Empty, TextFormatFlags.NoPadding);
        var badgeHeight = Math.Max(size.Height, (int)(18 * scale));
        var badgeWidth = Math.Max(badgeHeight, size.Width + (int)(8 * scale));
        var badge = new Rectangle(Width - badgeWidth - (int)(7 * scale), (Height - badgeHeight) / 2, badgeWidth, badgeHeight);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var ends = new Rectangle(badge.X, badge.Y, badge.Height, badge.Height);
        e.Graphics.FillEllipse(gold, ends);
        ends.X = badge.Right - badge.Height;
        e.Graphics.FillEllipse(gold, ends);
        e.Graphics.FillRectangle(gold, badge.X + badge.Height / 2, badge.Y, badge.Width - badge.Height, badge.Height);
        TextRenderer.DrawText(e.Graphics, count, Theme.Small, badge, Theme.Back,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}
