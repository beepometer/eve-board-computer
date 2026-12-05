using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Desktop;

internal static class MacDisplayStartup
{
    private const string CoreVideo = "/System/Library/Frameworks/CoreVideo.framework/Versions/A/CoreVideo";
    // CoreVideo can report invalid argument when no display is available at startup.
    private const int InvalidArgument = -6661;
    private const int InvalidDisplay = -6670;
    private const string RenderTimerError = "Avalonia.Native was not able to start the RenderTimer. Native error code is: ";

    internal static int Run(IHost host, Func<int> startDesktop) =>
        Run(host, startDesktop, Probe, TimeSpan.FromSeconds(2));

    internal static int Run(IHost host, Func<int> startDesktop, Func<int> probe, TimeSpan retryDelay)
    {
        var stop = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        while (!stop.IsCancellationRequested)
        {
            var status = probe();
            if (status == 0) break;
            if (status is not (InvalidArgument or InvalidDisplay))
                throw new InvalidOperationException($"Could not check for a macOS display (CoreVideo error {status}).");
            stop.WaitHandle.WaitOne(retryDelay);
        }
        if (stop.IsCancellationRequested) return 0;

        try { return startDesktop(); }
        catch (InvalidOperationException ex) when (ex.Message == $"{RenderTimerError}{InvalidArgument}"
            || ex.Message == $"{RenderTimerError}{InvalidDisplay}")
        {
            // Avalonia's one-time setup cannot be restarted after a partial initialization.
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(MacDisplayStartup))
                .LogWarning("The display became unavailable during macOS startup. The engine is running headless.");
            stop.WaitHandle.WaitOne();
            return 0;
        }
    }

    private static int Probe()
    {
        var status = CVDisplayLinkCreateWithActiveCGDisplays(out var link);
        if (status == 0) CVDisplayLinkRelease(link);
        return status;
    }

    [DllImport(CoreVideo)]
    private static extern int CVDisplayLinkCreateWithActiveCGDisplays(out IntPtr link);

    [DllImport(CoreVideo)]
    private static extern void CVDisplayLinkRelease(IntPtr link);
}
