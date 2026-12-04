#if WINDOWS
using Microsoft.Win32;

namespace EveBoardComputer.Setup;

/// <summary>Start the board through the current user's Run key.</summary>
internal sealed class WindowsAutostart(string mode = "--tray") : IAutostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "EVE Board Computer";
    private string Command => string.Join(" ", StartupCommand.Arguments(mode).Select(arg => arg == mode ? arg : $"\"{arg}\""));

    public string Label => "Start with Windows";

    public bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string value && value.Equals(Command, StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(ValueName, Command);
            else if (Enabled) key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
#endif
