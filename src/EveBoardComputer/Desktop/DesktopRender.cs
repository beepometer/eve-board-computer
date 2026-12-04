using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EveBoardComputer.Computer;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Desktop;

internal static class DesktopRender
{
    internal sealed record Case(string Page, string Name, int Width = 888, int Height = 608, bool Full = false);
    internal static readonly Case[] Cases =
    [
        new("Ship", "ship"), new("Ship", "ship-maximized", 1024, 768),
        new("Ship", "first-run"), new("Ship", "first-run-maximized", 1024, 768), new("Ship", "first-run-retry"),
        new("Ship", "first-run-ready"), new("Ship", "ship-docked-confessor"), new("Ship", "ship-single-order"),
        new("Ship", "ship-undock-no-charges"), new("Ship", "ship-quiet"), new("Ship", "ship-assistant"), new("Ship", "ship-muted"),
        new("Ship", "ship-trigger", Full: true), new("Ship", "ship-reroute-auto", Full: true), new("Ship", "ship-reroute-security"),
        new("Ship", "ship-reroute-evidence"), new("Ship", "ship-reroute-stopped"), new("Ship", "ship-multibox", Full: true),
        new("Ship", "ship-pilot-picker-open"), new("Trading", "trading-orders"), new("Trading", "trading-all"),
        new("Trading", "trading-buy"), new("Trading", "trading-orders-ask"), new("Trading", "trading-buy-ask"), new("Trading", "trading-unchecked"), new("Trading", "trading-ownership"),
        new("Trading", "trading-missing-basis"), new("Trading", "trading-alt"), new("Trading", "trading-ship-orders"),
        new("Timers", "timers-order"), new("Timers", "timers-order-alt"),
        new("Trading", "trading-orders-minimum", 868, 512), new("Trading", "trading-orders-wide", 1044, 708),
        new("Trading", "trading-empty"), new("Trading", "trading-signed-out"), new("Trading", "trading-pilot-picker-open"),
        new("Scans", "scans", Full: true), new("Scans", "scans-share", Full: true),
        new("Scans", "scans-ask", Full: true), new("Scans", "scans-question", 560, 243),
        new("Timers", "timers", Full: true), new("Timers", "timers-checks-off"), new("Timers", "timers-board-paused"),
        new("Timers", "timers-history"), new("Timers", "timers-event"), new("Timers", "timers-inbox", Full: true),
        new("Timers", "timers-contract"), new("Timers", "timers-contract-partial"), new("Timers", "timers-contract-expired"),
        new("Fights", "fights-empty"), new("Fights", "fights-viewport"), new("Fights", "fights", Full: true), new("Fights", "fights-partial", Full: true),
        new("Fights", "fights-share", Full: true), new("Fights", "fights-ask", Full: true), new("Fights", "fights-debrief", Full: true),
        new("Fights", "fights-killmail"), new("Fights", "fights-scroll"), new("Settings", "settings-phone-pairing"), new("Settings", "settings-phone-lan"),
        new("Settings", "settings-phone"), new("Settings", "settings-phone-paired"), new("Settings", "settings-phone-unavailable"),
        new("Settings", "settings-phone-https-available"), new("Settings", "settings-phone-https-unavailable"),
        new("Settings", "settings-phone-https-certificatesoff"), new("Settings", "settings-phone-https-portinuse"),
        new("Settings", "settings-characters"), new("Settings", "settings-characters-signed-out"),
        new("Settings", "settings-characters-keychain"), new("Settings", "settings-contract-source-open"),
        new("Settings", "settings-alerts"), new("Settings", "settings-alerts-no-phones"), new("Settings", "settings-alerts-paired"),
        new("Settings", "settings-alerts-setup"), new("Settings", "settings-alerts-enabled", Full: true), new("Settings", "settings-alerts-ntfy"),
        new("Settings", "settings-alerts-muted", Full: true), new("Settings", "settings-voice"), new("Settings", "settings-voice-open"),
        new("Settings", "settings-intel-channels-test", Full: true), new("Settings", "settings-intel-channels-cooldown", Full: true),
        new("Settings", "settings-intel-channels-expired", Full: true),
        new("Settings", "settings-assistant"), new("Settings", "settings-assistant-prompt"), new("Settings", "settings-prompt-picker-open"),
        new("Settings", "settings-diagnostics", Full: true), new("Settings", "settings-diagnostics-downloading", Full: true),
        new("Settings", "settings-diagnostics-retry", Full: true), new("Settings", "settings-diagnostics-ready", Full: true),
        new("Settings", "settings-modules", Full: true), new("Settings", "settings-diagnostics-wide", 1044, 708, Full: true),
        new("Settings", "settings-static-data-dialog", 440, 130)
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
            var window = example.Name == "scans-question"
                ? QuestionActions.Preview(board, board.Run, ScansPage.Question(BoardSample.Scans(computer.UtcNow).Single(s => s.Kind == "D-scan")))
                : board;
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
                if (example.Full && window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll)
                    window.Height += Math.Ceiling(Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                Dispatcher.UIThread.RunJobs();
                if (example.Name.EndsWith("-picker-open") || example.Name is "settings-voice-open" or "settings-contract-source-open")
                {
                    var picker = window.GetVisualDescendants().OfType<ComboBox>().Single();
                    picker.Focus();
                    picker.IsDropDownOpen = true;
                    Dispatcher.UIThread.RunJobs();
                }
                using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException($"No frame for {example.Name}");
                frame.Save(Path.Combine(folder, $"window-{example.Name}{(example.Full ? "-full" : "")}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
            finally
            {
                board.Stop();
                window.Close();
                if (window != board) board.Close();
            }
        }
    }
}
