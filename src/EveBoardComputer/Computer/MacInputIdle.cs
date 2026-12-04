using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EveBoardComputer.Computer;

[SupportedOSPlatform("macos")]
internal sealed class MacInputIdle : IInputIdle
{
    // IOHIDSystem reports nanoseconds since physical input, including for headless engines
    // without access to WindowServer's combined event session.
    public TimeSpan? Read()
    {
        var matching = IOServiceMatching("IOHIDSystem");
        if (matching == 0) return null;
        var service = IOServiceGetMatchingService(0, matching); // consumes matching
        if (service == 0) return null;
        nint key = 0, value = 0;
        try
        {
            key = CFStringCreateWithCString(0, "HIDIdleTime", 0x08000100); // UTF-8
            if (key == 0) return null;
            value = IORegistryEntryCreateCFProperty(service, key, 0, 0);
            return value != 0 && CFNumberGetValue(value, 4, out var nanoseconds) && nanoseconds >= 0
                ? TimeSpan.FromTicks(nanoseconds / 100) : null;
        }
        finally
        {
            if (value != 0) CFRelease(value);
            if (key != 0) CFRelease(key);
            IOObjectRelease(service);
        }
    }

    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(IOKit)] private static extern nint IOServiceMatching(string name);
    [DllImport(IOKit)] private static extern uint IOServiceGetMatchingService(uint port, nint matching);
    [DllImport(IOKit)] private static extern nint IORegistryEntryCreateCFProperty(uint service, nint key, nint allocator, uint options);
    [DllImport(IOKit)] private static extern int IOObjectRelease(uint service);
    [DllImport(CoreFoundation)] private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFNumberGetValue(nint number, nint type, out long result);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
