using System.Runtime.InteropServices;

namespace EveBoardComputer.Tray;

/// <summary>Tells an MCP launch (stdin is a pipe from the client) from a double-click (no usable stdin).</summary>
public static class StdIo
{
    private const int StdInputHandle = -10;
    private const uint FileTypePipe = 3;

    public static bool InputIsPipe()
    {
        var handle = GetStdHandle(StdInputHandle);
        return handle != IntPtr.Zero && handle != new IntPtr(-1) && GetFileType(handle) == FileTypePipe;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(IntPtr hFile);
}
