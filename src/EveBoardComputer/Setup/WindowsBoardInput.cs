#if WINDOWS
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using EveBoardComputer.Desktop;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Setup;

internal sealed class WindowsBoardVoice(IServiceProvider services) : IVoiceCommands
{
    private readonly Tray.VoiceCommands _commands = new(services);
    public void Rebind() => _commands.Rebind();
    public void Dispose() => _commands.Dispose();
}

internal sealed class WindowsClipboardWatch : NativeWindow, IClipboardWatch, IDisposable
{
    private readonly FollowedClipboard _copies;
    private readonly CancellationTokenSource _stop = new();
    private WindowsClipboardWatch(BoardData data) => _copies = new(data, GetClipboardSequenceNumber, Clipboard.GetText);

    internal static WindowsClipboardWatch? Listen(IServiceProvider services, ILogger log)
    {
        var watch = new WindowsClipboardWatch(new(services, null));
        try
        {
            watch.CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
            if (!AddClipboardFormatListener(watch.Handle)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return watch;
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException)
        {
            log.LogInformation(ex, "Clipboard listener unavailable");
            watch.Dispose();
            return null;
        }
    }

    public bool Enabled { get => _copies.Enabled; set => _copies.Enabled = value; }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x031D && !_stop.IsCancellationRequested) Copied();
        base.WndProc(ref m);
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
        if (Handle != 0) { RemoveClipboardFormatListener(Handle); DestroyHandle(); }
        _stop.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int limit);
}
#endif
