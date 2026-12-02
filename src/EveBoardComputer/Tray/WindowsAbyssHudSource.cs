using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Services.Abyss.Hud;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Tray;

/// <summary>Copies only visible physical client pixels. All window operations are queries.</summary>
internal sealed class WindowsAbyssHudSource(TimeProvider time, ILogger<WindowsAbyssHudSource> log,
    Func<nint, nint>? windowAbove = null) : IAbyssHudSource
{
    private readonly Func<nint, nint> _windowAbove = windowAbove ?? (window => GetWindow(window, 3)); // GW_HWNDPREV
    private nint _window;
    private uint _processId;
    private string? _title;
    private Dib? _buffer;
    private (nint Window, uint ProcessId) _occluder;

    public bool Bind(string pilotName)
    {
        var title = "EVE - " + pilotName;
        if (_window != 0)
        {
            if (_title == title && MatchesBinding()) return true;
            Reset();
            return false;
        }

        nint match = 0;
        uint processId = 0;
        bool ambiguous = false;
        EnumWindows((hwnd, _) =>
        {
            if (!HasTitle(hwnd, title)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || !IsGame(pid)) return true;
            if (match != 0)
            {
                ambiguous = true;
                return false;
            }
            (match, processId) = (hwnd, pid);
            return true;
        }, 0);
        if (ambiguous || match == 0) return false;
        (_window, _processId, _title) = (match, processId, title);
        return true;
    }

    public AbyssHudCapture Capture(AbyssHudProfile? profile)
    {
        // The capture runs on a pool thread and can precede WinForms initialization.
        var oldDpi = SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        if (oldDpi == 0) return Gap("dpi_unavailable");
        try
        {
            if (!MatchesBinding()) return Gap("window_lost");
            if (IsIconic(_window)) return Gap("minimized");
            if (!IsDefaultInputDesktop()) return Gap("desktop_unavailable");
            if (!IsWindowVisible(_window) || IsCloaked(_window)) return Gap("window_hidden");
            if (!TryClientArea(_window, out var client)) return Gap("client_unavailable");
            var region = profile?.Region(client.Width, client.Height);
            var info = new AbyssHudFrameInfo(client.Width, client.Height, region, GetDpiForWindow(_window));
            if (GetForegroundWindow() != _window) return Gap("not_foreground", info);
            if (profile is null) return Gap("uncalibrated", info);
            if (region is not { } roi) return Gap("profile_mismatch", info);
            var screen = new Rect(client.Left + roi.X, client.Top + roi.Y,
                client.Left + roi.X + roi.Width, client.Top + roi.Y + roi.Height);
            if (!OnMonitor(screen)) return Gap("off_screen", info);
            if (Covered(_window, screen)) return Gap("occluded", info);

            var desktop = GetDC(0);
            if (desktop == 0) return Gap("capture_failed", info);
            try
            {
                if (_buffer?.Width != roi.Width || _buffer.Height != roi.Height)
                {
                    _buffer?.Dispose();
                    _buffer = Dib.Create(desktop, roi.Width, roi.Height);
                }
                if (_buffer is not { } buffer) return Gap("capture_failed", info);
                var at = time.GetUtcNow();
                if (!BitBlt(buffer.Dc, 0, 0, roi.Width, roi.Height, desktop, screen.Left, screen.Top, 0x40CC0020) ||
                    !GdiFlush())
                    return Gap("capture_failed", info);
                if (!MatchesBinding()) return Gap("window_lost", info);
                if (IsIconic(_window)) return Gap("minimized", info);
                if (GetForegroundWindow() != _window || !IsDefaultInputDesktop() || !IsWindowVisible(_window) || IsCloaked(_window) ||
                    !TryClientArea(_window, out var after) || after != client || GetDpiForWindow(_window) != info.Dpi ||
                    Covered(_window, screen))
                    return Gap("visibility_changed", info);
                Marshal.Copy(buffer.Bits, buffer.Pixels, 0, buffer.Pixels.Length);
                return new(at, "captured", info, new(buffer.Pixels, roi.Width, roi.Height, roi.Width * 4));
            }
            finally { ReleaseDC(0, desktop); }
        }
        finally { SetThreadDpiAwarenessContext(oldDpi); }
    }

    private AbyssHudCapture Gap(string quality, AbyssHudFrameInfo? info = null) => new(time.GetUtcNow(), quality, info);

    private bool MatchesBinding()
    {
        if (_window == 0 || _title is null || GetWindowThreadProcessId(_window, out uint pid) == 0 || pid != _processId)
            return false;
        return HasTitle(_window, _title);
    }

    private static bool HasTitle(nint hwnd, string title)
    {
        if (GetWindowTextLengthW(hwnd) != title.Length) return false;
        var buffer = new StringBuilder(title.Length + 1);
        return GetWindowTextW(hwnd, buffer, buffer.Capacity) == title.Length &&
            string.Equals(title, buffer.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGame(uint pid) => string.Equals(ProcessName(pid), "exefile", StringComparison.OrdinalIgnoreCase);

    private static string? ProcessName(uint pid)
    {
        if (pid == 0) return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    private static bool IsDefaultInputDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (desktop == 0) return false;
        try
        {
            var name = new StringBuilder(128);
            return GetUserObjectInformationW(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
                string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    private static bool TryClientArea(nint window, out Rect client)
    {
        client = default;
        if (!GetClientRect(window, out var bounds) || bounds.Width <= 0 || bounds.Height <= 0) return false;
        var point = new Point();
        if (!ClientToScreen(window, ref point)) return false;
        client = new(point.X, point.Y, point.X + bounds.Width, point.Y + bounds.Height);
        return true;
    }

    private static bool OnMonitor(Rect screen)
    {
        var monitor = MonitorFromRect(ref screen, 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return monitor != 0 && GetMonitorInfoW(monitor, ref info) && info.Monitor.Contains(screen);
    }

    internal bool Covered(nint window, Rect screen)
    {
        int visited = 0;
        for (var above = _windowAbove(window); above != 0; above = _windowAbove(above))
        {
            if (++visited > 1024) return ReportOcclusion(above, "window scan limit");
            if (!IsWindowVisible(above) || IsIconic(above) || IsCloaked(above)) continue;
            if (!GetWindowRect(above, out var bounds)) return ReportOcclusion(above, "window bounds unavailable");
            if (bounds.Intersects(screen) && !IsFullyTransparent(above)) return ReportOcclusion(above, "overlapping bounds");
        }
        _occluder = default;
        return false;
    }

    private bool ReportOcclusion(nint window, string reason)
    {
        var pid = GetWindowThreadProcessId(window, out var processId) == 0 ? 0 : processId;
        if (_occluder != (window, pid))
        {
            _occluder = (window, pid);
            var name = new StringBuilder(256);
            var windowClass = GetClassNameW(window, name, name.Capacity) > 0 ? name.ToString() : "unknown";
            log.LogWarning("Abyss HUD capture blocked by window class {WindowClass}, process {ProcessName} (PID {ProcessId}): {Reason}",
                windowClass, ProcessName(pid) ?? "unknown", pid, reason);
        }
        return true;
    }

    internal static bool IsFullyTransparent(nint window)
        => GetLayeredWindowAttributes(window, 0, out var alpha, out var flags)
            && (flags & 0x02 /* LWA_ALPHA */) != 0 && alpha == 0;

    private static bool IsCloaked(nint window)
        => DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    public void Reset()
    {
        (_window, _processId, _title) = (0, 0, null);
        _occluder = default;
        _buffer?.Dispose();
        _buffer = null;
    }

    public void Dispose() => Reset();

    private sealed class Dib(nint dc, nint bitmap, nint previous, nint bits, int width, int height) : IDisposable
    {
        internal nint Dc { get; } = dc;
        internal nint Bits { get; } = bits;
        internal int Width { get; } = width;
        internal int Height { get; } = height;
        internal byte[] Pixels { get; } = new byte[width * height * 4];

        internal static Dib? Create(nint desktop, int width, int height)
        {
            var dc = CreateCompatibleDC(desktop);
            if (dc == 0) return null;
            var header = new BitmapHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = width, Height = -height, Planes = 1, BitCount = 32
            };
            var bitmap = CreateDIBSection(desktop, ref header, 0, out var bits, 0, 0);
            if (bitmap != 0)
            {
                var previous = SelectObject(dc, bitmap);
                if (previous != 0 && previous != -1) return new(dc, bitmap, previous, bits, width, height);
                DeleteObject(bitmap);
            }
            DeleteDC(dc);
            return null;
        }

        public void Dispose()
        {
            SelectObject(Dc, previous);
            DeleteObject(bitmap);
            DeleteDC(Dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
        internal bool Contains(Rect other) => Left <= other.Left && Top <= other.Top && Right >= other.Right && Bottom >= other.Bottom;
        internal bool Intersects(Rect other) => Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    private delegate bool WindowCallback(nint hwnd, nint data);

    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder className, int maxCount);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowTextLengthW(nint hwnd);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(nint hwnd, nint colorKey, out byte alpha, out uint flags);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref Rect rect, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder value, int length, out int required);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage,
        out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dest, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
