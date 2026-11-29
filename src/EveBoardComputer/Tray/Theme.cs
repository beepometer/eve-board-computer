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

    /// <summary>Apply colors and fonts to a control tree.</summary>
    public static void Apply(Control root)
    {
        root.BackColor = root is TextBoxBase or ListView or ComboBox or NumericUpDown ? Panel : root.BackColor == SystemColors.Control || root is Form ? Back : root.BackColor;
        root.ForeColor = Text;
        if (root.Font == Control.DefaultFont) root.Font = Body;
        switch (root)
        {
            case Button b:
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Border;
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(34, 44, 58);
                b.BackColor = Panel;
                b.Cursor = Cursors.Hand;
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
        if (root is ScrollableControl or ListView or ComboBox or TextBoxBase)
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

    private static void DarkCombo(ComboBox cb)
    {
        if (cb.DrawMode != DrawMode.Normal) return;
        cb.FlatStyle = FlatStyle.Flat;
        cb.DrawMode = DrawMode.OwnerDrawFixed;
        cb.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var selected = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
            using var back = new SolidBrush(selected ? Border : Panel);
            e.Graphics.FillRectangle(back, e.Bounds);
            TextRenderer.DrawText(e.Graphics, cb.Items[e.Index]?.ToString(), cb.Font, e.Bounds, Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        };
    }

    /// <summary>Width a button needs for its text, in 96-DPI pixels.</summary>
    public static int TextWidth(string text, Font font)
    {
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        return (int)Math.Ceiling(TextRenderer.MeasureText(g, text, font).Width * 96f / g.DpiX);
    }

    public static Label Label(string text, Font? font = null, Color? color = null) => new()
    {
        Text = text, AutoSize = true, Font = font ?? Body, ForeColor = color ?? Text, BackColor = Color.Transparent
    };
}
