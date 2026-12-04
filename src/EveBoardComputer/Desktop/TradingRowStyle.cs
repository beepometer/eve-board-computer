using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Styling;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal static class TradingRowStyle
{
    private const string SelectionMark = "trade-selection";

    internal static void Apply(WholeRowListBox list)
    {
        var style = new Style(s => s.OfType<ListBoxItem>());
        style.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Back));
        style.Setters.Add(new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        list.Styles.Add(style);
        var accent = new Style(s => s.OfType<ListBoxItem>().Class(":selected").Descendant().OfType<Border>().Class(SelectionMark));
        accent.Setters.Add(new Setter(Border.BackgroundProperty, Gold));
        list.Styles.Add(accent);
    }

    internal static Border Row(Control cells, int height, int verticalPadding)
    {
        var accent = new Border
        {
            Width = 2, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false,
            Classes = { SelectionMark }
        };
        var row = new Grid { Children = { new Border { Child = cells, Padding = new Thickness(0, verticalPadding) }, accent } };
        return new Border { MinHeight = height, BorderBrush = Edge, BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
    }
}
