#if WINDOWS
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace EveBoardComputer.Setup;

/// <summary>A message-only HWND on the board's dispatcher thread.</summary>
internal sealed class WindowsMessageWindow : IDisposable
{
    private readonly SubclassProc _proc;
    internal nint Handle { get; private set; }

    internal WindowsMessageWindow(Action<uint, nint, nint> message)
    {
        _proc = (hwnd, msg, w, l, _, _) =>
        {
            message(msg, w, l);
            return DefSubclassProc(hwnd, msg, w, l);
        };
        Handle = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);
        if (Handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (SetWindowSubclass(Handle, _proc, 1, 0)) return;
        Dispose();
        throw new Win32Exception("Could not attach the board message listener.");
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        RemoveWindowSubclass(Handle, _proc, 1);
        DestroyWindow(Handle);
        Handle = 0;
    }

    private delegate nint SubclassProc(nint hwnd, uint message, nint w, nint l, nuint id, nuint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint extended, string cls, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint module, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nint w, nint l);
}
#endif
