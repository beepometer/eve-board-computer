using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace EveBoardComputer.Desktop;

internal static class BoardControls
{
    internal static readonly IBrush Back = Brush.Parse("#0e1218"), Surface = Brush.Parse("#161c25"),
        Edge = Brush.Parse("#2c3848"), Hover = Brush.Parse("#222c3a"), Ink = Brush.Parse("#dce4ec"),
        Dim = Brush.Parse("#8c9bac"), Gold = Brush.Parse("#d6aa48"), Cyan = Brush.Parse("#6ed2fa"),
        Good = Brush.Parse("#60c878"), Warn = Brush.Parse("#e8b046"), Bad = Brush.Parse("#ec5a54"),
        Selected = Brush.Parse("#322b1c");
    internal const double Body = 9.5 * 96 / 72, Small = 8.5 * 96 / 72, Subtitle = 16, Title = 16 * 96 / 72, Display = 22 * 96 / 72;
    internal const int PageWidth = 680;
    internal static readonly FontFamily Font = new("avares://Avalonia.Fonts.Inter/Assets#Inter");

    internal static TextBlock Label(string text, double size = Body, IBrush? tone = null) => new()
    {
        Text = text, FontSize = size, FontFamily = Font, Foreground = tone ?? Ink,
        FontWeight = size >= Subtitle ? FontWeight.Medium : FontWeight.Normal,
        LineHeight = Math.Ceiling(size * 1.4), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    internal static StackPanel Page(params Control[] children) => Column(children);
    internal static StackPanel Column(params Control[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    internal static Border Card(params Control[] children) => new()
    {
        Background = Surface, Padding = new Thickness(16, 10, 16, 12), Margin = new Thickness(0, 0, 0, 10),
        Child = Column(children)
    };

    internal static StackPanel Row(params Control[] children)
    {
        var row = Column(children);
        row.Orientation = Orientation.Horizontal;
        row.Spacing = 8;
        return row;
    }

    internal static Grid Cells(string widths, params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(widths) };
        for (int i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }

    internal static Control Heading(string text, bool utc = false)
    {
        var title = Row(Label(text, Display));
        title.Margin = new Thickness(6, 0, 0, 12);
        title.Height = 41;
        if (utc) title.Children.Add(Label("UTC", Small, Dim));
        return title;
    }

    internal static TextBlock Section(string text)
    {
        var label = Label(text, Subtitle);
        label.Margin = new Thickness(3, 4, 0, 6);
        return label;
    }

    internal static TextBlock Caption(string text, IBrush? tone = null) => Label(text, Body, tone ?? Dim);
    internal static TextBlock Field(string text, int width = 114)
    {
        var label = Caption(text);
        label.Width = width;
        return label;
    }

    internal static Button Action(string text, Action? click, bool primary = false, double height = 34)
    {
        var button = new Button
        {
            Content = text, Background = primary ? Selected : Surface, Foreground = primary ? Gold : Ink,
            BorderBrush = primary ? Gold : Edge, BorderThickness = new Thickness(1), CornerRadius = new(0),
            Padding = new Thickness(14, 0), Height = height, MinHeight = 0, FontFamily = Font, FontSize = Body,
            VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, IsEnabled = click is not null
        };
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }

    internal static CheckBox Toggle(string label, bool value, Action<bool> changed)
    {
        var check = new CheckBox { Content = label, IsChecked = value };
        check.IsCheckedChanged += (_, _) => changed(check.IsChecked == true);
        return check;
    }

    internal static TextBox Input(string label, string? text = null)
    {
        var box = new TextBox { Text = text, PlaceholderText = label, Background = Surface, Foreground = Ink };
        AutomationProperties.SetName(box, label);
        return box;
    }

    internal static ComboBox Picker(string label, string[] choices, string? selected, int width, Action<string> changed)
    {
        var picker = new ComboBox
        {
            ItemsSource = choices, SelectedItem = selected, Width = width, Height = 25, MinHeight = 0,
            Background = Surface, BorderBrush = Edge, Foreground = Ink, Padding = new Thickness(6, 0),
            CornerRadius = new(0), FontSize = Body, VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(picker, label);
        picker.SelectionChanged += (_, _) => { if (picker.SelectedItem is string item) changed(item); };
        return picker;
    }

    internal static Border Badge(int count) => new()
    {
        Background = Gold, MinWidth = 18, Height = 18, CornerRadius = new(9), Padding = new Thickness(4, 0),
        VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock
        {
            Text = count > 99 ? "99+" : count.ToString(), Foreground = Back, FontSize = Small, FontFamily = Font,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        }
    };
}
