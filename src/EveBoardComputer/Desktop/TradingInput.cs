using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal static class TradingInput
{
    internal static TextBox Box(string name, string text, int? width = null)
    {
        var input = Input(name, text);
        input.PlaceholderText = null;
        input.Height = 25;
        input.MinHeight = 0;
        input.Padding = new Thickness(5, 0);
        input.BorderThickness = new Thickness(1);
        input.BorderBrush = Edge;
        input.CornerRadius = new(0);
        input.VerticalContentAlignment = VerticalAlignment.Center;
        if (width is { } size) input.Width = size;
        return input;
    }
}
