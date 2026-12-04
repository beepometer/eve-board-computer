using EveBoardComputer.Auth;
using Avalonia.Automation;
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
    public async Task SecondLaunchSignalsTheOwnerAndDoesNotStartAnotherEngine()
    {
        var name = "eb" + Guid.NewGuid().ToString("N")[..8];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var show = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var quit = new ManualResetEventSlim();
        var first = Task.Run(() => DesktopInstance.Run(name, () => show.TrySetResult(), listen =>
        {
            listen();
            ready.SetResult();
            return quit.Wait(TimeSpan.FromSeconds(15)) ? 1 : -1;
        }));
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, DesktopInstance.Run(name, () => { }, _ => throw new Exception("Second engine started")));
            await show.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { quit.Set(); }
        Assert.Equal(1, await first);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShipCardOpensTheDisplayedOrderOrFightAfterAnEngineUpdate(bool fight)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            var alpha = new StoredCharacter(1, "Alpha", "alpha", [TradingOrderService.OrdersScope], Now);
            var bravo = new StoredCharacter(2, "Bravo", "bravo", [TradingOrderService.OrdersScope], Now);
            var (esi, responses) = TestEsiClientFactory.Create();
            using var replies = responses;
            for (var i = 0; i < 10; i++) responses.Queue404();
            using var replay = new ReplayEngine(Now, new(), esi);
            var computer = replay.Get<BoardComputer>();
            computer.UseDemoData();
            computer.Settings.Freeze(new ComputerConfig { Character = alpha.Name, TradingAlts = [2] });
            var store = replay.Get<TokenStore>();
            store.Upsert(alpha);
            store.Upsert(bravo);
            replay.Get<EveSsoService>().SeedAccessToken(1, "test-a", TimeSpan.FromMinutes(20));
            replay.Get<EveSsoService>().SeedAccessToken(2, "test-b", TimeSpan.FromMinutes(20));
            await replay.Get<CharacterRoster>().RefreshAsync(true);
            var debriefs = replay.Get<TrustFeature>().Debriefs;
            var first = new Debrief("shown", Now.AddMinutes(-5), Now.AddMinutes(-4), "Vexor", "Tama",
                null, null, null, null, null, "Left grid", true, null, [], []);
            if (fight) debriefs.Put(first);
            else SetOrderException(alpha);

            var window = new BoardWindow(replay.Services);
            try
            {
                window.Show();
                window.UpdateLayout();
                var card = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                    b => AutomationProperties.GetName(b) == (fight ? "Fight" : "Orders"));
                if (fight) debriefs.Put(first with { Id = "newest", End = Now, Ship = "Rifter" });
                else SetOrderException(bravo);

                card.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                if (fight)
                {
                    var list = Assert.Single(window.GetVisualDescendants().OfType<WholeRowListBox>());
                    Assert.Equal("shown", Assert.IsType<EncounterRow>(list.SelectedItem).Id);
                }
                else
                {
                    var picker = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>(),
                        c => AutomationProperties.GetName(c) == "Trading character");
                    Assert.Equal(alpha.Name, picker.SelectedItem);
                }
            }
            finally { window.Stop(); window.Close(); }
            return true;

            void SetOrderException(StoredCharacter pilot)
            {
                // Publish just the inbox snapshot that Ship and the drill-down consume.
                const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var polls = typeof(WatchersFeature).GetField("_tradingPolls", hidden)!.GetValue(replay.Get<WatchersFeature>())!;
                var item = new WatchersFeature.TradingInboxOrder(pilot.CharacterId, pilot.Name, pilot.CharacterId * 100,
                    "Tritanium", "Jita", "Undercut", 100, 99, Now, Now.AddDays(1), Now, Now, Now.AddMinutes(10), "ready");
                var type = polls.GetType();
                type.GetMethod("Clear")!.Invoke(polls, null);
                var pollType = type.GenericTypeArguments[1];
                var poll = Activator.CreateInstance(pollType, Now, (DateTime?)Now, new TradingOrderService.PilotOrders(pilot, []),
                    true, true, (DateTimeOffset?)new DateTimeOffset(Now.AddMinutes(10)), new[] { item },
                    new HashSet<Guid> { alpha.GrantId, bravo.GrantId });
                type.GetProperty("Item")!.SetValue(polls, poll, [pilot.GrantId]);
            }
        }, CancellationToken.None);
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
            var window = new Window { Width = 680, Height = 300 };
            var page = new OrdersPage(new BoardData(replay.Services, "trading-orders"), _ => { },
                window, CancellationToken.None, _ => { }, _ => Task.CompletedTask);
            var sample = TradingSample.Create("review", Now).Review;
            var template = sample.Orders.First(o => o.OrderId == 1);
            var review = sample with { Orders = Enumerable.Range(1, 12).Select(i => template with
            {
                OrderId = i, Item = $"Order {i}", UnitsAhead = i
            }).ToArray() };
            page.Show(review, allPilots: true, loading: false, connect: null);
            window.Content = page.View;
            try
            {
                window.Show();
                window.UpdateLayout();
                var list = Assert.Single(window.GetVisualDescendants().OfType<WholeRowListBox>());
                var selected = list.Items.OfType<OrderProjection>().Single(o => o.Key == (1L, 6L));
                list.SelectedItem = selected;
                list.ScrollIntoView(selected);
                window.UpdateLayout();
                var scroll = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
                Assert.True(scroll.Offset.Y > 0);
                scroll.Offset += new Vector(0, 8);
                window.UpdateLayout();
                var offset = scroll.Offset;
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == selected.Facts[0]);
                Assert.True(list.ContainerFromItem(selected)!.IsHitTestVisible);

                var updated = review with { Orders = review.Orders.Select(o => o.OrderId == selected.Key.Item2
                    ? o with { UnitsAhead = 760 } : o).ToArray() };
                page.Show(updated, allPilots: true, loading: false, connect: null);
                window.UpdateLayout();

                var refreshed = Assert.IsType<OrderProjection>(list.SelectedItem);
                Assert.Equal(selected.Key, refreshed.Key);
                Assert.Equal(760, refreshed.Order.UnitsAhead);
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == refreshed.Facts[0]);
                Assert.Equal(offset, scroll.Offset);
                var viewport = Assert.Single(list.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ScrollContentPresenter>());
                var clipped = list.GetRealizedContainers().Where(row => row.TranslatePoint(default, viewport) is { } top
                    && (top.Y < -0.5 || top.Y + row.Bounds.Height > viewport.Bounds.Height + 0.5)).ToArray();
                Assert.NotEmpty(clipped);
                Assert.All(clipped, row =>
                {
                    Assert.Equal(0, row.Opacity);
                    Assert.False(row.IsHitTestVisible);
                });
            }
            finally { window.Close(); }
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
