using System.Globalization;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EveBoardComputer.Computer;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Desktop;

internal static class DesktopRender
{
    internal sealed record Case(string Page, string Name, int Width = 888, int Height = 608, bool Full = false, string? Picker = null)
    {
        internal string FileName => (Page == "Tray" ? "" : "window-") + Name + (Full ? "-full" : "") + ".png";
    }
    internal static readonly Case[] Cases =
    [
        new("Tray", "tray-menu", 144, 136), new("Tray", "tray-muted", 144, 136),
        new("Tray", "tray-reroute-auto", 354, 133), new("Tray", "tray-reroute-stopped", 354, 111),
        new("Tray", "tray-reroute-evidence", 354, 92), new("Tray", "tray-reroute-security", 354, 107),
        new("Settings", "settings-diagnostics-no-logs", Full: true),
        new("Settings", "settings-alerts-voice-commands"), new("Scans", "scans-clipboard-watch", Full: true),
        new("Tray", "tray-reroute-retry", 354, 133), new("Ship", "ship-notification-banner"),
        new("Ship", "ship"), new("Ship", "ship-maximized", 1024, 768),
        new("Ship", "first-run"), new("Ship", "first-run-maximized", 1024, 768), new("Ship", "first-run-retry"),
        new("Ship", "first-run-ready"), new("Ship", "ship-docked-confessor"), new("Ship", "ship-single-order"),
        new("Ship", "ship-undock-no-charges"), new("Ship", "ship-quiet"), new("Ship", "ship-assistant"), new("Ship", "ship-muted"),
        new("Ship", "ship-trigger", Full: true), new("Ship", "ship-reroute-auto", Full: true), new("Ship", "ship-reroute-security"),
        new("Ship", "ship-reroute-evidence"), new("Ship", "ship-reroute-stopped"), new("Ship", "ship-multibox", Full: true),
        new("Ship", "ship-pilot-picker-open", Picker: "Followed pilot"), new("Trading", "trading-orders"), new("Trading", "trading-all"),
        new("Trading", "trading-buy"), new("Trading", "trading-order-receipt"), new("Trading", "trading-orders-ask"), new("Trading", "trading-buy-ask"), new("Trading", "trading-unchecked"), new("Trading", "trading-ownership"),
        new("Trading", "trading-missing-basis"), new("Trading", "trading-alt"), new("Ship", "trading-ship-orders"),
        new("Timers", "timers-order"), new("Timers", "timers-order-alt"),
        new("Trading", "trading-orders-minimum", 868, 512), new("Trading", "trading-orders-wide", 1044, 708),
        new("Trading", "trading-empty"), new("Trading", "trading-signed-out"), new("Trading", "trading-pilot-picker-open", Picker: "Trading character"),
        new("Trading", "trading-add-basis"), new("Trading", "trading-sale-basis"),
        new("Trading", "trading-performance"), new("Trading", "trading-partial"), new("Trading", "trading-missing-journal"),
        new("Trading", "trading-closed"), new("Trading", "trading-performance-scroll", 868, 512),
        new("Trading", "trading-hubs"), new("Trading", "trading-haul"), new("Trading", "trading-contracts"), new("Trading", "trading-contract-match"),
        new("Trading", "trading-haul-plan"), new("Trading", "trading-haul-saved-only"), new("Trading", "trading-haul-below-floor"),
        new("Trading", "trading-haul-route", Full: true), new("Trading", "trading-haul-route-shortest", Full: true),
        new("Trading", "trading-haul-watch"), new("Trading", "trading-haul-off-route"),
        new("Trading", "trading-haul-plan-route", Full: true),
        new("Trading", "trading-haul-origin-open", Picker: "Origin"),
        new("Trading", "trading-haul-destination-open", Picker: "Destination"),
        new("Trading", "trading-contract-region-open", Picker: "Pickup region"),
        new("Trading", "trading-haul-stale"), new("Trading", "trading-contract-error"),
        new("Scans", "scans", Full: true), new("Scans", "scans-share", Full: true),
        new("Scans", "scans-ask", Full: true), new("Scans", "scans-question", 560, 243),
        new("Timers", "timers", Full: true), new("Timers", "timers-checks-off"), new("Timers", "timers-board-paused"),
        new("Timers", "timers-history"), new("Timers", "timers-event"), new("Timers", "timers-inbox", Full: true), new("Timers", "timers-limited-access", Full: true),
        new("Timers", "timers-contract"), new("Timers", "timers-contract-partial"), new("Timers", "timers-contract-expired"),
        new("Fights", "fights-empty"), new("Fights", "fights-viewport"), new("Fights", "fights", Full: true), new("Fights", "fights-partial", Full: true),
        new("Fights", "fights-share", Full: true), new("Fights", "fights-ask", Full: true), new("Fights", "fights-debrief", Full: true),
        new("Fights", "fights-killmail"), new("Fights", "fights-scroll"), new("Settings", "settings-phone-local"), new("Settings", "settings-phone-pairing"), new("Settings", "settings-phone-lan"),
        new("Settings", "settings-phone"), new("Settings", "settings-phone-paired"), new("Settings", "settings-phone-unavailable"),
        new("Settings", "settings-phone-https-available"), new("Settings", "settings-phone-https-unavailable"),
        new("Settings", "settings-phone-https-certificatesoff"), new("Settings", "settings-phone-https-portinuse"),
        new("Settings", "settings-characters"), new("Settings", "settings-characters-limited-access"), new("Settings", "settings-characters-signed-out"),
        new("Settings", "settings-characters-keychain"), new("Settings", "settings-contract-source-open", Picker: "Contract source"),
        new("Settings", "settings-alerts"), new("Settings", "settings-alerts-no-phones"), new("Settings", "settings-alerts-paired"),
        new("Settings", "settings-alerts-setup"), new("Settings", "settings-alerts-enabled", Full: true), new("Settings", "settings-alerts-ntfy"),
        new("Settings", "settings-alerts-muted", Full: true), new("Settings", "settings-voice"), new("Settings", "settings-voice-open", Picker: "Voice"),
        new("Settings", "settings-intel-channels-test", Full: true), new("Settings", "settings-intel-channels-cooldown", Full: true),
        new("Settings", "settings-intel-channels-expired", Full: true),
        new("Settings", "settings-assistant"), new("Settings", "settings-assistant-prompt"), new("Settings", "settings-prompt-picker-open", Picker: "Prompt"),
        new("Settings", "settings-diagnostics", Full: true), new("Settings", "settings-diagnostics-downloading", Full: true),
        new("Settings", "settings-diagnostics-retry", Full: true), new("Settings", "settings-diagnostics-ready", Full: true),
        new("Settings", "settings-modules", Full: true), new("Settings", "settings-diagnostics-wide", 1044, 708, Full: true),
        new("Settings", "settings-static-data-dialog", 440, 130),
        new("Route", "route", Full: true), new("Route", "route-shortest", Full: true), new("Route", "route-public", Full: true),
        new("Route", "route-checking", Full: true), new("Route", "route-detour", Full: true), new("Route", "route-confirm-detour", Full: true),
        new("Route", "route-confirm", Full: true), new("Route", "route-confirm-low-sec", Full: true), new("Route", "route-watching"),
        new("Route", "route-unavailable"), new("Route", "route-off-route"), new("Route", "route-blind"),
        new("Route", "route-station"), new("Route", "route-waypoint-stop"), new("Route", "route-approaching"),
        new("Route", "route-assistant"),
        new("Route", "route-assistant-watch-proposed", Full: true), new("Route", "route-assistant-watch-armed", Full: true),
        new("Route", "route-assistant-watch-paused", Full: true), new("Route", "route-confirm-auto-reroute-off", Full: true),
        new("Route", "route-reroute-auto"), new("Route", "route-reroute-stopped"), new("Route", "route-reroute-security"),
        new("Route", "route-reroute-evidence"), new("Route", "route-reroute-stop-retry"), new("Route", "route-multibox", Full: true),
        new("Route", "route-mission-variants"), new("Route", "route-mission-preview"), new("Route", "route-mission-tracked"),
        new("Route", "route-mission-picker-open", Picker: "Mission variant"), new("Route", "route-mission-level-open", Picker: "Mission level")
    ];

    internal static void Save(IServiceProvider services, string folder)
    {
        Directory.CreateDirectory(folder);
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        var computer = services.GetRequiredService<BoardComputer>();
        computer.UseDemoData();
        foreach (var example in Cases)
        {
            computer.Settings.Freeze(new ComputerConfig
            {
                Enabled = example.Name != "timers-board-paused", Watchers = example.Name != "timers-checks-off"
            });
            var board = new BoardWindow(services, example.Name, example.Page);
            board.OpenSampleState(example.Name);
            if (example.Name == "ship-notification-banner")
                _ = board.ShowBanner(BoardNotice.From(BoardSample.Reroute("auto")), () => { }, CancellationToken.None);
            var window = example.Name == "scans-question"
                ? QuestionActions.Preview(board, board.Run, ScansPage.Question(BoardSample.Scans(computer.UtcNow).Single(s => s.Kind == "D-scan")))
                : board;
            if (example.Page == "Tray") window = BoardTray.Sample(example.Name);
            if (example.Name == "settings-static-data-dialog")
            {
                var download = new StaticDataDialog();
                download.Present("Downloading static data · 42%", 42);
                window = download;
            }
            window.WindowDecorations = WindowDecorations.None;
            window.Width = example.Width;
            window.Height = example.Height;
            try
            {
                window.Show();
                window.SetRenderScaling(1);
                Dispatcher.UIThread.RunJobs();
                if (BoardSample.HasHaulRoute(example.Name)) OpenHaulState(board, example.Name);
                if (example.Full && window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll)
                    window.Height += Math.Ceiling(Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                Dispatcher.UIThread.RunJobs();
                if (example.Picker is { } name)
                {
                    var picker = window.GetVisualDescendants().OfType<ComboBox>()
                        .Single(p => p.IsEffectivelyVisible && AutomationProperties.GetName(p) == name);
                    picker.Focus();
                    picker.IsDropDownOpen = true;
                    Dispatcher.UIThread.RunJobs();
                }
                using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException($"No frame for {example.Name}");
                frame.Save(Path.Combine(folder, example.FileName), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
            finally
            {
                board.Stop();
                window.Close();
                if (window != board) board.Close();
            }
        }
    }

    private static void OpenHaulState(BoardWindow board, string name)
    {
        Click(name == "trading-haul-plan-route" ? "haul-plan-route" : "opportunity-action");
        if (name == "trading-haul-route-shortest") Click("route-shortest");
        if (name is "trading-haul-watch" or "trading-haul-off-route") Click("haul-watch");
        if (name == "trading-haul-off-route") board.DeviateHaulWatchSample();
        Dispatcher.UIThread.RunJobs();

        void Click(string id)
        {
            var button = board.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Name == id);
            if (!button.IsEffectivelyEnabled) throw new InvalidOperationException($"{id} is disabled for {name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
    }
}
