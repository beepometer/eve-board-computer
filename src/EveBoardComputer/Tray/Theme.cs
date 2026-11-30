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
                Emphasize(b, b.BackColor == AccentBack);
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(34, 44, 58);
                b.Cursor = Cursors.Hand;
                b.Paint -= PaintDisabledButton;
                b.Paint += PaintDisabledButton;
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
        if (root is ScrollableControl or ListView or ComboBox or TextBoxBase or ScrollBar)
            DarkNative(root, root is ComboBox ? "DarkMode_CFD" : "DarkMode_Explorer");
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
        combo.FlatStyle = FlatStyle.Flat;
        if (combo.DrawMode != DrawMode.Normal) return;
        combo.DrawMode = DrawMode.OwnerDrawFixed;
        combo.DrawItem += (_, e) =>
        {
            var index = e.Index < 0 ? combo.SelectedIndex : e.Index;
            if (index < 0) return;
            var inList = (e.State & DrawItemState.ComboBoxEdit) == 0;
            var background = inList && (e.State & DrawItemState.Selected) != 0 ? Border : Panel;
            PaintComboText(e.Graphics, combo, e.Bounds, combo.GetItemText(combo.Items[index]), background);
            if (inList) e.DrawFocusRectangle();
        };
    }

    internal static void DrawComboSelections(Form window, Bitmap bitmap)
    {
        // WM_PRINT can paint the native border and arrow without drawing the closed selection.
        using var graphics = Graphics.FromImage(bitmap);
        DrawChildren(window, new Rectangle(Point.Empty, bitmap.Size));

        void DrawChildren(Control parent, Rectangle clip)
        {
            foreach (Control child in parent.Controls)
            {
                if (!child.Visible) continue;
                var origin = child.PointToScreen(Point.Empty) - (Size)window.Location;
                var bounds = new Rectangle(origin, child.ClientSize);
                var visible = Rectangle.Intersect(clip, bounds);
                if (visible.IsEmpty) continue;
                if (child is ComboBox { SelectedItem: { } item } combo)
                {
                    var border = Math.Max(1, combo.DeviceDpi / 96);
                    var edit = Rectangle.FromLTRB(bounds.Left + border, bounds.Top + border,
                        bounds.Right - SystemInformation.VerticalScrollBarWidth - border, bounds.Bottom - border);
                    if (edit.Width <= 0 || edit.Height <= 0) continue;
                    graphics.SetClip(visible);
                    PaintComboText(graphics, combo, edit, combo.GetItemText(item), Panel);
                    graphics.ResetClip();
                }
                else DrawChildren(child, visible);
            }
        }
    }

    private static void PaintComboText(Graphics graphics, ComboBox combo, Rectangle bounds, string? text, Color background)
    {
        using var brush = new SolidBrush(background);
        graphics.FillRectangle(brush, bounds);
        bounds.Inflate(-3, 0);
        TextRenderer.DrawText(graphics, text, combo.Font, bounds, combo.Enabled ? Text : Dim,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
    }

    private static void PaintDisabledButton(object? sender, PaintEventArgs e)
    {
        if (sender is not Button { Enabled: false } button) return;
        e.Graphics.Clear(Panel);
        using var border = new Pen(Border);
        e.Graphics.DrawRectangle(border, 0, 0, button.Width - 1, button.Height - 1);
        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        if (!button.UseMnemonic) flags |= TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(e.Graphics, button.Text, button.Font, button.ClientRectangle, Dim, flags);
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
        public override Color MenuItemSelected => Color.FromArgb(34, 44, 58);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(34, 44, 58);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(34, 44, 58);
        public override Color MenuItemPressedGradientBegin => Theme.Panel;
        public override Color MenuItemPressedGradientEnd => Theme.Panel;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Border;
        public override Color CheckBackground => Theme.Panel;
        public override Color CheckSelectedBackground => Theme.Panel;
        public override Color CheckPressedBackground => Theme.Panel;
    }
}
