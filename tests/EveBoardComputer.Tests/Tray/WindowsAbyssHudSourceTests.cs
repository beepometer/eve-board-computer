using System.Runtime.InteropServices;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

[Trait("Platform", "Windows")]
public sealed class WindowsAbyssHudSourceTests
{
    [Fact]
    public void ClickThroughWindowRequiresConfirmedZeroOpacity()
    {
        const uint layeredClickThrough = 0x80000 | 0x20;
        const uint popup = 0x80000000;
        const uint colorKey = 0x01, opacity = 0x02;
        var window = CreateWindowExW(layeredClickThrough, "STATIC", null, popup, 0, 0, 32, 32, 0, 0, 0, 0);
        Assert.NotEqual(nint.Zero, window);
        try
        {
            Assert.False(WindowsAbyssHudSource.IsFullyTransparent(window));
            Assert.True(SetLayeredWindowAttributes(window, 0, 0, colorKey));
            Assert.False(WindowsAbyssHudSource.IsFullyTransparent(window));
            Assert.True(SetLayeredWindowAttributes(window, 0, 128, opacity));
            Assert.False(WindowsAbyssHudSource.IsFullyTransparent(window));
            Assert.True(SetLayeredWindowAttributes(window, 0, 0, opacity));
            Assert.True(WindowsAbyssHudSource.IsFullyTransparent(window));
        }
        finally { DestroyWindow(window); }
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string? title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
}
