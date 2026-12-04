#if WINDOWS
using Microsoft.Win32;

namespace EveBoardComputer.Setup;

/// <summary>Start the board through the current user's Run key.</summary>
internal sealed class WindowsAutostart : IAutostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "EVE Board Computer";
    private static string Command => $"\"{Environment.ProcessPath}\" --tray";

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
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
#endif
