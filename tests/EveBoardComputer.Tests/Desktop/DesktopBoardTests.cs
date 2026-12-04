using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.Services;
using Microsoft.Extensions.Hosting;
using SkiaSharp;

namespace EveBoardComputer.Tests.Desktop;

[Collection("Avalonia desktop")]
public sealed class DesktopBoardTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 9, 54, 0, DateTimeKind.Utc);

    [Fact]
    public void ShipOrdersDeadlinesAcrossPilotsAndRetainsCoverage()
    {
        var state = ShipProjection.Build(Now, null, BoardSample.Camp(Now), "In space", "Vexor", "Amamake", 0.4, true,
            BoardSample.ShipRoute(true, Now), null, new(), BoardSample.Deadlines(Now), BoardSample.TradingChecks(Now), null);
        Assert.Equal("Likely gate camp", state.Warning);
        Assert.Contains("3 observed losses", state.Evidence);
        Assert.Equal("Amamake · 0.4", state.Location);
        Assert.Equal(["War starts", "Extractor expires", "Courier due"], state.Cards.Single(c => c.Name == "Deadlines").Lines.Select(l => l.Text));
        Assert.Contains(state.Cards.Single(c => c.Name == "Route").Lines, l => l.Detail == "No coverage");
    }

    [Fact]
    public void OrderFactsBelongToTheSelectedPilotAndExpireWithTheBook()
    {
        var row = TradingSample.Create("all", Now).Review.Orders.Single(o => o.OrderId == 6);
        var fresh = OrderProjection.Build(row, Now, true, 43_000m);
        Assert.Equal((2L, 6L), fresh.Key);
        Assert.Equal("Demo Trader", fresh.Cells[1].Bottom);
        Assert.Equal(2800.ToString("N0"), fresh.Facts[0]);
        Assert.Contains(row.Station, fresh.Cells[1].Tip);
        Assert.Contains($"{row.Price:N2} ISK", fresh.Cells[3].Tip);
        Assert.Contains(EveTime.Stamp(row.ExpiresAt.UtcDateTime), fresh.Cells[4].Tip);
        Assert.NotNull(fresh.Quote.Price);
        var expired = OrderProjection.Build(row, Now.AddMinutes(5), true, 43_000m);
        Assert.Null(expired.Quote.Price);
        Assert.Equal("—", expired.Facts[0]);
        Assert.Equal("—", expired.Facts[2]);
    }

    [Fact]
    public void ReleaseNotesUseCurrentNavigation()
    {
        var changelog = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md"));
        var releaseSection = changelog.Replace("\r\n", "\n")
            .Split("\n## ")
            .Single(section => section.StartsWith("1.0.0 ", StringComparison.Ordinal));
        var releaseNotes = releaseSection.Split('\n', 2).ElementAtOrDefault(1) ?? string.Empty;
        Assert.Contains("Timers holds deadlines, order exceptions, and contract matches", releaseNotes);
        Assert.Contains("Route → Mission", releaseNotes);
        Assert.Contains("Fights lists encounters", releaseNotes);
        Assert.DoesNotContain("Alerts holds", releaseNotes);
        Assert.DoesNotContain("Contracts holds", releaseNotes);
        Assert.DoesNotContain("tank estimate", releaseNotes);
    }

    [Fact]
    public void DamageBinsSurviveALogGapAndTotalsStayUnknown()
    {
        var fight = BoardSample.Fights(Now).Single(f => f.Id == "fight-partial");
        var projection = DamageProjection.From(fight, fight.Evidence!);
        Assert.True(projection.Evidence.HasLogGap);
        Assert.Equal("In", projection.Incoming);
        Assert.Equal("Out", projection.Outgoing);
        Assert.NotEmpty(projection.Evidence.Damage);
    }

    [Fact]
    public void PairingSecretOnlyEntersTheFragmentOfAnActivePhoneAddress()
    {
        const string origin = "https://board.demo.ts.net";
        var state = PhoneProjection.Build(true, true, true, null, origin, "0427", "example");
        var loopback = PhoneProjection.Build(true, true, true, null, null, "0427", "example", 8790);
        Assert.Equal("http://localhost:8790/#pair=example", loopback.LocalUrl?.AbsoluteUri);
        Assert.Null(loopback.PairUrl);
        Assert.Null(state.LocalUrl);
        Assert.Equal(origin, state.Address);
        Assert.Equal(origin + "/#pair=example", state.PairUrl);
        Assert.Null(PhoneProjection.Build(true, false, true, null, origin, "0427", "example").PairUrl);
        Assert.Null(PhoneProjection.Build(true, true, true, null, null, "0427", "example").PairUrl);
    }

    [Fact]
    public async Task SecondLaunchDuringStartupRevealsOnlyAfterTheOwnerIsReady()
    {
        var name = "eb" + Guid.NewGuid().ToString("N")[..8];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var show = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var start = new ManualResetEventSlim();
        using var quit = new ManualResetEventSlim();
        var first = Task.Run(() => DesktopInstance.Run(name, () => show.TrySetResult(start.IsSet), listen =>
        {
            ready.SetResult();
            if (!start.Wait(TimeSpan.FromSeconds(15))) return -1;
            listen();
            return quit.Wait(TimeSpan.FromSeconds(15)) ? 1 : -1;
        }));
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, DesktopInstance.Run(name, () => { }, _ => throw new Exception("Second engine started")));
            start.Set();
            Assert.True(await show.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { start.Set(); quit.Set(); }
        Assert.Equal(1, await first);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<DesktopTestApplication>()
        .WithInterFont().UseSkia().UseHeadless(new() { UseHeadlessDrawing = false });

    public sealed class DesktopTestApplication : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());
    }

    [LinuxFact]
    public async Task LinuxBoardCanQuitWithoutATray()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(() =>
        {
            using var replay = new ReplayEngine(Now, new());
            using var host = new ReplayHost(replay.Services);
            using var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var application = new BoardApplication(host) { ApplicationLifetime = lifetime };
            bool exited = false;
            lifetime.Exit += (_, _) => exited = true;
            application.OnFrameworkInitializationCompleted();
            var window = lifetime.MainWindow!;
            try
            {
                application.Reveal();
                var quit = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Quit"));
                quit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(exited);
            }
            finally
            {
                if (!exited) lifetime.Shutdown();
                if (window.IsVisible) window.Close();
            }
        }, CancellationToken.None);
    }

    private sealed class ReplayHost(IServiceProvider services) : IHost
    {
        public IServiceProvider Services => services;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task SelectingAnotherOrderUpdatesItsFooterAndRefreshKeepsSelection()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(() =>
        {
            using var replay = new ReplayEngine(Now, new());
            replay.Get<BoardComputer>().UseDemoData();
            var window = new BoardWindow(replay.Services, "trading-orders", "Trading");
            try
            {
                window.Show();
                var list = window.GetVisualDescendants().OfType<WholeRowListBox>().Single();
                var buy = list.Items.OfType<OrderProjection>().Single(o => o.Order.Item == "Mexallon");
                list.SelectedItem = buy;
                list.ScrollIntoView(buy);
                window.UpdateLayout();
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == buy.Facts[0]);
                Assert.True(list.ContainerFromItem(buy)!.IsHitTestVisible);
                var all = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "All orders"));
                all.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(buy.Key, ((OrderProjection)list.SelectedItem!).Key);
                Assert.All(list.GetRealizedContainers().Where(c => c.Opacity == 0), c => Assert.False(c.IsHitTestVisible));
            }
            finally { window.Stop(); window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RenderCommandDrawsTheBoardWithRedirectedStdin()
    {
        var temp = Directory.CreateTempSubdirectory("evebc-render-");
        try
        {
            var output = Path.Combine(temp.FullName, "png");
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
                ? "eve-board-computer.exe" : "eve-board-computer"))
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("--render-desktop");
            start.ArgumentList.Add(output);
            start.Environment["EVEBC_DATA"] = Path.Combine(temp.FullName, "data");
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            Assert.True(process.ExitCode == 0, await errors);
            Assert.Empty(await stdout);
            foreach (var c in DesktopRender.Cases)
            {
                using var image = SKBitmap.Decode(Path.Combine(output, c.FileName));
                Assert.NotNull(image);
                Assert.Equal(c.Width, image.Width);
                Assert.True(image.Height >= c.Height);
                if (c.Page == "Tray")
                {
                    Assert.Equal(new SKColor(44, 56, 72), image.GetPixel(c.Width - 1, 0));
                    continue;
                }
                Assert.Equal(c.Name is "scans-question" or "settings-static-data-dialog" ? new SKColor(14, 18, 24) : new SKColor(22, 28, 37), image.GetPixel(0, 0));
                Assert.Equal(new SKColor(14, 18, 24), image.GetPixel(c.Width - 1, 0));
            }
        }
        finally { temp.Delete(true); }
    }
}

internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Requires Linux.";
    }
}
