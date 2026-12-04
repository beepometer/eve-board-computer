#if WINDOWS
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using EveBoardComputer.Desktop;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Setup;

internal sealed class WindowsClipboardWatch : IClipboardWatch, IDisposable
{
    private readonly FollowedClipboard _copies;
    private readonly CancellationTokenSource _stop = new();
    private readonly WindowsMessageWindow _window;
    private WindowsClipboardWatch(BoardData data)
    {
        _copies = new(data, GetClipboardSequenceNumber, ReadText);
        _window = new((message, _, _) =>
        {
            if (message == 0x031D && !_stop.IsCancellationRequested) Copied();
        });
    }

    internal static WindowsClipboardWatch? Listen(IServiceProvider services, ILogger log)
    {
        WindowsClipboardWatch? watch = null;
        try
        {
            watch = new(new(services, null));
            if (!AddClipboardFormatListener(watch._window.Handle)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return watch;
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException)
        {
            log.LogInformation(ex, "Clipboard listener unavailable");
            watch?.Dispose();
            return null;
        }
    }

    public bool Enabled { get => _copies.Enabled; set => _copies.Enabled = value; }

    private string ReadText()
    {
        if (!OpenClipboard(_window.Handle)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var data = GetClipboardData(13); // CF_UNICODETEXT
            if (data == 0) return "";
            var pointer = GlobalLock(data);
            if (pointer == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var length = checked((int)(GlobalSize(data) / sizeof(char)));
                var text = Marshal.PtrToStringUni(pointer, length);
                int end = text.IndexOf('\0');
                return end < 0 ? text : text[..end];
            }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }

    private void Copied()
    {
        var sequence = GetClipboardSequenceNumber();
        GetWindowThreadProcessId(GetClipboardOwner(), out var owner);
        if (sequence == 0 || owner == 0) return;
        try
        {
            using var process = Process.GetProcessById((int)owner);
            if (!process.ProcessName.Equals("exefile", StringComparison.OrdinalIgnoreCase)) return;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { return; }
        var window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out var foreground);
        var title = new StringBuilder(256);
        GetWindowText(foreground == owner ? window : GetClipboardOwner(), title, title.Capacity);
        _ = _copies.Copied(sequence, title.ToString(), owner, foreground, _stop.Token);
    }

    public Task<string?> AnalyzeAsync(Action refresh, CancellationToken stop) => _copies.AnalyzeAsync(refresh, stop);

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        RemoveClipboardFormatListener(_window.Handle);
        _window.Dispose();
        _stop.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint data);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint data);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint data);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int limit);
}
#endif
