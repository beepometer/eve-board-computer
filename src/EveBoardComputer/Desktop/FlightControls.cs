using Avalonia.Controls;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal static class FlightControls
{
    internal static StackPanel UtcHeading(string title)
    {
        var heading = (StackPanel)Heading(title, utc: true);
        heading.Spacing = 23;
        heading.Height += 2;
        return heading;
    }

    internal static CheckBox CompactToggle(string title, bool value, Action<bool> changed)
    {
        var toggle = Toggle(title, value, changed);
        toggle.Resources["CheckBoxCheckBackgroundFillChecked"] = Cyan;
        toggle.Resources["CheckBoxCheckBackgroundStrokeChecked"] = Cyan;
        toggle.Resources["CheckBoxCheckGlyphForegroundChecked"] = Back;
        return toggle;
    }
}
