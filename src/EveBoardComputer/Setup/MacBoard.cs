using System.Runtime.InteropServices;

namespace EveBoardComputer.Setup;

internal static class MacBoard
{
    internal const string Identifier = "com.beepometer.eve-board-computer";
    internal const string Library = "eveboard-mac";

    internal static bool Bundled { get; } = IsBundled();

    private static bool IsBundled()
    {
        if (!OperatingSystem.IsMacOS() ||
            Environment.ProcessPath?.Contains(".app/Contents/MacOS/", StringComparison.Ordinal) != true) return false;
        try { return IsBoardBundle() != 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    [DllImport(Library, EntryPoint = "ebc_bundle")] private static extern int IsBoardBundle();
    [DllImport(Library, EntryPoint = "ebc_login")] internal static extern int Login(int operation);
}

internal sealed class MacLoginItem : IAutostart
{
    public string Label => "Start at login";
    public bool Enabled
    {
        get => MacBoard.Login(-1) == 1;
        set
        {
            int status = MacBoard.Login(value ? 1 : 0);
            if (status == 2) throw new UnauthorizedAccessException("Allow EVE Board Computer in Login Items.");
            if (status != (value ? 1 : 0)) throw new IOException("Could not update login item.");
        }
    }
}
