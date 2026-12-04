using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EveBoardComputer.Computer;

internal interface IInputIdle
{
    TimeSpan? Read();
}

internal sealed class LinuxInputIdle : IInputIdle
{
    private readonly object _gate = new();
    private long _checked = -5000;
    private TimeSpan? _last;

    public TimeSpan? Read()
    {
        lock (_gate)
        {
            if (Environment.TickCount64 - _checked < 5000) return _last;
            _checked = Environment.TickCount64;
            return _last = X11() ?? LoginSession();
        }
    }

    private static TimeSpan? X11()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) return null;
        try
        {
            var display = XOpenDisplay(0);
            if (display == 0) return null;
            try
            {
                return XScreenSaverQueryExtension(display, out _, out _) != 0 &&
                    XScreenSaverQueryInfo(display, XDefaultRootWindow(display), out var info) != 0
                    ? TimeSpan.FromMilliseconds((double)info.Idle) : null;
            }
            finally { XCloseDisplay(display); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    // loginctl reads the session's IdleHint from org.freedesktop.login1 on the system bus.
    private static TimeSpan? LoginSession()
    {
        var session = Environment.GetEnvironmentVariable("XDG_SESSION_ID") ?? "self";
        try
        {
            using var child = Process.Start(new ProcessStartInfo("loginctl")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "show-session", "--property=IdleHint", "--value", "--", session }
            });
            if (child is null) return null;
            if (!child.WaitForExit(500)) { child.Kill(); return null; }
            return child.ExitCode == 0 ? Hint(child.StandardOutput.ReadToEnd().Trim()) : null;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException) { return null; }
    }

    internal static TimeSpan? Hint(string value) => value switch
    {
        "yes" => TimeSpan.FromMinutes(5), "no" => TimeSpan.Zero, _ => null
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public nuint Window;
        public int State, Kind;
        public nuint Until, Idle, Mask;
    }

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libXss.so.1")] private static extern int XScreenSaverQueryExtension(nint display, out int ev, out int error);
    [DllImport("libXss.so.1")] private static extern int XScreenSaverQueryInfo(nint display, nuint window, out Info info);
}
