using EveBoardComputer.Setup;

namespace EveBoardComputer.Tray;

public static class Autostart
{
    public static bool Enabled
    {
        get => SystemAutostart.Current!.Enabled;
        set => SystemAutostart.Current!.Enabled = value;
    }
}
