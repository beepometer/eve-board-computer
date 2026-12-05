using Avalonia.Controls;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.Extensions.Hosting;

namespace EveBoardComputer.Desktop;

internal sealed class RenderClock : TimeProvider
{
    private readonly DateTimeOffset _now = WebUi.WebUiDemo.LoadDemo()["phone"]!["At"]!.GetValue<DateTimeOffset>();
    public override DateTimeOffset GetUtcNow() => _now;
}

internal static class DesktopHost
{
    internal static int Run(IHost host, string? renderFolder)
    {
        using (host)
        {
            if (renderFolder is not null)
            {
                Builder(host).UseSkia().UseHeadless(new() { UseHeadlessDrawing = false, OverlayPopups = true }).SetupWithoutStarting();
                DesktopRender.Save(host.Services, renderFolder);
                return 0;
            }
            if (!OperatingSystem.IsWindows()) return Interactive(host);
            int code = 1;
            var ui = new Thread(() => code = Interactive(host));
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            ui.Join();
            return code;
        }
    }

    private static AppBuilder Builder(IHost host) =>
        AppBuilder.Configure(() => new BoardApplication(host)).WithInterFont();

    private static int Interactive(IHost host) => DesktopInstance.Run("EveBoardComputer",
        () => Dispatcher.UIThread.Post(() => (Application.Current as BoardApplication)?.Reveal()),
        listen => WithEngine(host, () =>
        {
            int StartDesktop() => Builder(host).UsePlatformDetect().AfterSetup(_ => listen())
                .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);

            return OperatingSystem.IsMacOS() ? MacDisplayStartup.Run(host, StartDesktop) : StartDesktop();
        }));

    internal static int WithEngine(IHost host, Func<int> runDesktop)
    {
        host.StartAsync().GetAwaiter().GetResult();
        try { return runDesktop(); }
        finally { host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
    }
}
