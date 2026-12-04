using System.Runtime.InteropServices;

namespace EveBoardComputer.Desktop;

internal static class ClipboardProof
{
    internal static bool PilotWindow(string? pilot, string title) =>
        pilot is not null && title.Equals("EVE - " + pilot, StringComparison.OrdinalIgnoreCase);

    internal static bool Matches(string? pilot, string title, uint owner, uint foreground) =>
        owner != 0 && foreground == owner && PilotWindow(pilot, title);

    internal static (string? Text, string? Error) Read(uint sequence, Func<uint> current, Func<string> read)
    {
        if (sequence == 0 || current() != sequence) return (null, "Clipboard changed");
        try
        {
            var text = read();
            return current() == sequence ? (text, null) : (null, "Clipboard changed");
        }
        catch (Exception ex) when (ex is ExternalException or UnauthorizedAccessException) { return (null, "Clipboard busy"); }
    }
}
