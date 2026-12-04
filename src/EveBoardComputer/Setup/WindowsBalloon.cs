#if WINDOWS
using System.Runtime.InteropServices;
using EveBoardComputer.Desktop;

namespace EveBoardComputer.Setup;

internal sealed class WindowsBalloon : IDisposable
{
    private const uint Callback = 0x8001, BalloonClicked = 0x405;
    private readonly WindowsMessageWindow _window;
    private NotifyIconData _icon;

    internal WindowsBalloon(BoardNotice notice, Action invoke)
    {
        _window = new((message, _, notification) =>
        {
            if (message == Callback && notification == BalloonClicked && notice.Button is not null) invoke();
        });
        _icon = new()
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = _window.Handle, Id = 1,
            Flags = 1 | 2 | 4 | 16, CallbackMessage = Callback, Icon = LoadIconW(0, 32512),
            Tip = "EVE Board Computer", Title = notice.Title[..Math.Min(63, notice.Title.Length)],
            Info = notice.Detail.Length > 250 ? notice.Detail[..250] + "…" : notice.Detail, InfoFlags = 2
        };
        if (Shell_NotifyIconW(0, ref _icon)) return;
        _window.Dispose();
        throw new InvalidOperationException("The notification area is unavailable.");
    }

    public void Dispose()
    {
        Shell_NotifyIconW(2, ref _icon);
        _window.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll")] private static extern bool Shell_NotifyIconW(uint operation, ref NotifyIconData data);
    [DllImport("user32.dll")] private static extern nint LoadIconW(nint module, nint resource);
}
#endif
