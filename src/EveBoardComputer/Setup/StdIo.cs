#if WINDOWS
using System.Runtime.InteropServices;

namespace EveBoardComputer.Setup;

/// <summary>Tells an MCP launch (stdin is a pipe from the client) from a double-click (no usable stdin).</summary>
internal static class StdIo
{
    private const int StdInputHandle = -10;
    private const uint FileTypePipe = 3;

    public static bool InputIsRedirected()
    {
        var handle = GetStdHandle(StdInputHandle);
        return handle != IntPtr.Zero && handle != new IntPtr(-1) && GetFileType(handle) is FileTypePipe or 1 /* disk file */;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(IntPtr hFile);
}
#endif
