using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace EveBoardComputer.Tray;

/// <summary>Dark, EVE-like look for the WinForms windows.</summary>
internal static class Theme
{
    public static readonly Color Back = Color.FromArgb(14, 18, 24);
    public static readonly Color Panel = Color.FromArgb(22, 28, 37);
    public static readonly Color Border = Color.FromArgb(44, 56, 72);
    public static readonly Color Hover = Color.FromArgb(34, 44, 58);
    public static readonly Color Text = Color.FromArgb(220, 228, 236);
    public static readonly Color Dim = Color.FromArgb(140, 155, 172);
    public static readonly Color Gold = Color.FromArgb(214, 170, 72);
    public static readonly Color Cyan = Color.FromArgb(110, 210, 250);
    public static readonly Color Good = Color.FromArgb(96, 200, 120);
    public static readonly Color Warn = Color.FromArgb(232, 176, 70);
    public static readonly Color Bad = Color.FromArgb(236, 90, 84);

    public static readonly Font Body = new("Segoe UI", 9.5f);
    public static readonly Font Small = new("Segoe UI", 8.5f);
    public static readonly Font Heading = new("Segoe UI Semibold", 12f);
    public static readonly Font Title = new("Segoe UI Semibold", 16f);
    public static readonly Font Display = new("Segoe UI Semibold", 22f);
    private static readonly Color AccentBack = Color.FromArgb(50, 43, 28);

    public static void Emphasize(Button button, bool active)
    {
        button.BackColor = active ? AccentBack : Panel;
        button.ForeColor = active ? Gold : Text;
        button.FlatAppearance.BorderColor = active ? Gold : Border;
    }

    /// <summary>Apply colors and fonts to a control tree.</summary>
    public static void Apply(Control root)
    {
        root.BackColor = (root is ListView or ComboBox or NumericUpDown || root is TextBoxBase && root.BackColor.IsSystemColor) ? Panel : root.BackColor == SystemColors.Control || root is Form ? Back : root.BackColor;
        if (root.ForeColor.IsSystemColor) root.ForeColor = Text;
        if (root.Font == Control.DefaultFont) root.Font = Body;
        switch (root)
        {
            case Button b:
                b.FlatStyle = FlatStyle.Flat;
                if (b is not NavigationButton)
                {
                    Emphasize(b, b.BackColor == AccentBack);
                    b.FlatAppearance.MouseOverBackColor = Hover;
                }
                b.Cursor = Cursors.Hand;
                b.Paint -= PaintButton;
                b.Paint += PaintButton;
                break;
            case TextBox t:
                t.BorderStyle = BorderStyle.FixedSingle;
                break;
            case ListView lv:
                lv.BorderStyle = BorderStyle.None;
                DarkHeader(lv);
                break;
            case ComboBox cb:
                DarkCombo(cb);
                break;
        }
        if (root is ScrollableControl or ListView or TextBoxBase or ScrollBar)
            DarkNative(root, "DarkMode_Explorer");
        if (root is Form f)
            DarkTitleBar(f);
        foreach (Control child in root.Controls)
            Apply(child);
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static void WhenCreated(Control c, Action<Control> action)
    {
        if (c.IsHandleCreated) action(c);
        else c.HandleCreated += (_, _) => action(c);
    }

    /// <summary>Windows 10/11 dark scrollbars and dropdowns for native controls.</summary>
    private static void DarkNative(Control c, string theme) => WhenCreated(c, x => SetWindowTheme(x.Handle, theme, null));

    private static void DarkTitleBar(Form f) => WhenCreated(f, x =>
    {
        var on = 1;
        DwmSetWindowAttribute(x.Handle, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
    });

    private static void DarkHeader(ListView lv)
    {
        if (lv.OwnerDraw) return;
        lv.OwnerDraw = true;
        lv.DrawItem += (_, e) => e.DrawDefault = true;
        lv.DrawSubItem += (_, e) => e.DrawDefault = true;
        lv.DrawColumnHeader += (_, e) =>
        {
            using var back = new SolidBrush(Back);
            e.Graphics.FillRectangle(back, e.Bounds);
            using var line = new Pen(Border);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            var text = e.Bounds with { X = e.Bounds.X + 4, Width = e.Bounds.Width - 4 };
            TextRenderer.DrawText(e.Graphics, e.Header?.Text, Small, text, Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        };
    }

    private static void DarkCombo(ComboBox combo)
    {
        if (combo.DrawMode != DrawMode.Normal) return;
        combo.DrawMode = DrawMode.OwnerDrawFixed;
        combo.DrawItem += (_, e) =>
        {
            var index = e.Index < 0 ? combo.SelectedIndex : e.Index;
            var inList = (e.State & DrawItemState.ComboBoxEdit) == 0;
            var background = inList && (e.State & DrawItemState.Selected) != 0 ? Border : Panel;
            PaintComboText(e.Graphics, combo, e.Bounds, index < 0 ? "" : combo.GetItemText(combo.Items[index]), background);
            if (inList) e.DrawFocusRectangle();
        };
    }

    internal static void DrawComboSelections(Form window, Bitmap bitmap)
    {
        // WM_PRINT falls back to classic chrome for native controls on a noninteractive desktop.
        using var graphics = Graphics.FromImage(bitmap);
        var extraHeight = bitmap.Height - window.Height;
        var fullPage = extraHeight <= 0 ? null : window.Controls.Cast<Control>()
            .SelectMany(control => control.Controls.OfType<FlowLayoutPanel>())
            .FirstOrDefault(panel => panel.Dock == DockStyle.Fill && panel.AutoScroll);
        DrawChildren(window, new Rectangle(Point.Empty, bitmap.Size));

        void DrawChildren(Control parent, Rectangle clip)
        {
            foreach (Control child in parent.Controls)
            {
                if (!child.Visible) continue;
                var origin = parent.PointToScreen(child.Location) - (Size)window.Location;
                var bounds = new Rectangle(origin, child.Size);
                if (child == fullPage || child == fullPage?.Parent) bounds.Height += extraHeight;
                var visible = Rectangle.Intersect(clip, bounds);
                if (visible.IsEmpty) continue;
                graphics.SetClip(visible);
                switch (child)
                {
                    case ComboBox combo:
                        DrawComboFrame(graphics, combo, bounds);
                        break;
                    case CheckBox check:
                        DrawCheckBox(graphics, check, bounds);
                        break;
                    case VScrollBar bar:
                        DrawScrollBar(graphics, bounds, bar.DeviceDpi,
                            bar.Value - bar.Minimum, bar.Maximum - bar.Minimum + 1, bar.LargeChange);
                        break;
                    default:
                        DrawChildren(child, visible);
                        break;
                }
            }
        }
    }

    private static void DrawComboFrame(Graphics graphics, ComboBox combo, Rectangle bounds)
    {
        using var outline = new Pen(combo.DroppedDown ? Dim : Border);
        using var surface = new SolidBrush(combo.Enabled ? Hover : Panel);
        var arrowWidth = 18 * combo.DeviceDpi / 96;
        var edit = Rectangle.FromLTRB(bounds.Left + 1, bounds.Top + 1, bounds.Right - arrowWidth, bounds.Bottom - 1);
        PaintComboText(graphics, combo, edit, combo.GetItemText(combo.SelectedItem), Panel);
        var arrow = Rectangle.FromLTRB(edit.Right, edit.Top, bounds.Right - 1, edit.Bottom);
        graphics.FillRectangle(surface, arrow);
        graphics.DrawRectangle(outline, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
        var center = new PointF(arrow.Left + arrow.Width / 2f, arrow.Top + arrow.Height / 2f);
        var scale = combo.DeviceDpi / 96f;
        using var mark = new Pen(combo.Enabled ? Text : Dim, scale);
        graphics.DrawLines(mark, [
            new PointF(center.X - 3 * scale, center.Y - scale),
            new PointF(center.X, center.Y + 2 * scale),
            new PointF(center.X + 3 * scale, center.Y - scale)
        ]);
    }

    private static void DrawCheckBox(Graphics graphics, CheckBox check, Rectangle bounds)
    {
        var scale = check.DeviceDpi / 96f;
        var size = (int)Math.Round(13 * scale);
        var box = new Rectangle(bounds.Left, bounds.Top + (bounds.Height - size) / 2, size, size);
        using var fill = new SolidBrush(check.Checked && check.Enabled ? Cyan : Panel);
        using var outline = new Pen(check.Checked && check.Enabled ? Cyan : Dim);
        graphics.FillRectangle(fill, box);
        graphics.DrawRectangle(outline, box.X, box.Y, box.Width - 1, box.Height - 1);
        if (!check.Checked) return;
        using var mark = new Pen(check.Enabled ? Back : Dim, 1.5f * scale);
        graphics.DrawLines(mark, [
            new PointF(box.Left + 3 * scale, box.Top + 6 * scale),
            new PointF(box.Left + 5.5f * scale, box.Top + 8.5f * scale),
            new PointF(box.Left + 10 * scale, box.Top + 4 * scale)
        ]);
    }

    private static void DrawScrollBar(Graphics graphics, Rectangle track, int dpi, int value, int total, int visible)
    {
        using var gutter = new SolidBrush(Panel);
        using var thumb = new SolidBrush(Dim);
        graphics.FillRectangle(gutter, track);
        var inset = Math.Min(8 * dpi / 96, track.Height / 4);
        var travel = track.Height - inset * 2;
        var height = Math.Clamp((int)Math.Round(travel * (double)visible / Math.Max(1, total)),
            Math.Min(travel, 14 * dpi / 96), travel);
        var top = track.Top + inset + (int)Math.Round((travel - height) * (double)value / Math.Max(1, total - visible));
        var width = Math.Max(2, 3 * dpi / 96);
        graphics.FillRectangle(thumb, track.Left + (track.Width - width) / 2, top, width, height);
    }

    internal static void DrawComboPopup(Form window, ComboBox combo, Bitmap bitmap)
    {
        if (combo.Parent is null || combo.Items.Count == 0) return;
        // The native popup is a separate window. WM_PRINT does not include it in the form bitmap.
        var origin = combo.Parent.PointToScreen(combo.Location) - (Size)window.Location;
        var count = Math.Min(combo.MaxDropDownItems, combo.Items.Count);
        var width = Math.Max(combo.Width, combo.DropDownWidth);
        var height = combo.ItemHeight * count + 2;
        var x = Math.Min(origin.X, bitmap.Width - width);
        var y = origin.Y + combo.Height + height <= bitmap.Height ? origin.Y + combo.Height : origin.Y - height;
        var start = Math.Clamp(combo.SelectedIndex - count + 1, 0, combo.Items.Count - count);
        var scrollWidth = count < combo.Items.Count ? 16 * combo.DeviceDpi / 96 : 0;

        using var graphics = Graphics.FromImage(bitmap);
        using var outline = new Pen(Border);
        for (var offset = 0; offset < count; offset++)
        {
            var index = offset + start;
            var item = new Rectangle(x + 1, y + 1 + offset * combo.ItemHeight, width - 2 - scrollWidth, combo.ItemHeight);
            PaintComboText(graphics, combo, item, combo.GetItemText(combo.Items[index]), index == combo.SelectedIndex ? Border : Panel);
        }
        if (scrollWidth > 0)
            DrawScrollBar(graphics, new Rectangle(x + width - scrollWidth - 1, y + 1, scrollWidth, height - 2),
                combo.DeviceDpi, start, combo.Items.Count, count);
        graphics.DrawRectangle(outline, x, y, width - 1, height - 1);
    }

    private static void PaintComboText(Graphics graphics, ComboBox combo, Rectangle bounds, string? text, Color background)
    {
        using var brush = new SolidBrush(background);
        graphics.FillRectangle(brush, bounds);
        bounds.Inflate(-3, 0);
        TextRenderer.DrawText(graphics, text, combo.Font, bounds, combo.Enabled ? Text : Dim,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
    }

    private static void PaintButton(object? sender, PaintEventArgs e)
    {
        if (sender is not Button button || button.Text.Length == 0) return;
        var hover = button.Enabled && button.ClientRectangle.Contains(button.PointToClient(Control.MousePosition));
        var back = !button.Enabled ? Panel : hover ? button.FlatAppearance.MouseOverBackColor : button.BackColor;
        e.Graphics.Clear(back);
        if (button.FlatAppearance.BorderSize != 0)
        {
            using var border = new Pen(button.Enabled ? button.FlatAppearance.BorderColor : Border);
            e.Graphics.DrawRectangle(border, 0, 0, button.Width - 1, button.Height - 1);
        }
        var bounds = Rectangle.FromLTRB(button.Padding.Left + 3, button.Padding.Top,
            button.Width - button.Padding.Right - 3, button.Height - button.Padding.Bottom);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
            | (button.TextAlign == ContentAlignment.MiddleLeft ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter);
        if (!button.UseMnemonic) flags |= TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(e.Graphics, button.Text, button.Font, bounds, button.Enabled ? button.ForeColor : Dim, flags);
        if (button.Focused)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(button.ClientRectangle, -4, -4), Dim, back);
    }

    /// <summary>Width a button needs for its text, in 96-DPI pixels.</summary>
    public static int TextWidth(string text, Font font)
    {
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        return (int)Math.Ceiling(TextRenderer.MeasureText(g, text, font).Width * 96f / g.DpiX);
    }

    public static Label Badge(string text, Color tone) => Label(text, Small, tone).Also(l =>
    {
        l.BackColor = Color.FromArgb((Panel.R * 7 + tone.R) / 8, (Panel.G * 7 + tone.G) / 8, (Panel.B * 7 + tone.B) / 8);
        l.Padding = new Padding(6, 2, 6, 2);
        l.Margin = new Padding(0, 0, 6, 0);
    });

    public static Label Label(string text, Font? font = null, Color? color = null) => new()
    {
        Text = text, AutoSize = true, Font = font ?? Body, ForeColor = color ?? Text, BackColor = Color.Transparent
    };
}

/// <summary>Dark tray menu matching the window.</summary>
internal sealed class DarkMenuRenderer() : ToolStripProfessionalRenderer(new DarkMenuColors())
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(Theme.Panel);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(Theme.Panel);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var border = new Pen(Theme.Border);
        e.Graphics.DrawRectangle(border, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Dim;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Theme.Dim;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle;
        using var pen = new Pen(Theme.Gold, Math.Max(1.5f, r.Height / 8f));
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        e.Graphics.DrawLines(pen, [
            new PointF(r.Left + r.Width * 0.2f, r.Top + r.Height * 0.55f),
            new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.75f),
            new PointF(r.Left + r.Width * 0.8f, r.Top + r.Height * 0.28f)]);
    }

    private sealed class DarkMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Panel;
        public override Color ImageMarginGradientBegin => Theme.Panel;
        public override Color ImageMarginGradientMiddle => Theme.Panel;
        public override Color ImageMarginGradientEnd => Theme.Panel;
        public override Color MenuBorder => Theme.Border;
        public override Color MenuItemBorder => Theme.Border;
        public override Color MenuItemSelected => Theme.Hover;
        public override Color MenuItemSelectedGradientBegin => Theme.Hover;
        public override Color MenuItemSelectedGradientEnd => Theme.Hover;
        public override Color MenuItemPressedGradientBegin => Theme.Panel;
        public override Color MenuItemPressedGradientEnd => Theme.Panel;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Border;
        public override Color CheckBackground => Theme.Panel;
        public override Color CheckSelectedBackground => Theme.Panel;
        public override Color CheckPressedBackground => Theme.Panel;
    }
}
