using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Sde;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

[Trait("Platform", "Windows")]
public sealed class MainWindowTests
{
    [Fact]
    public Task NavigationKeepsLabelsAndReflectsCachedReviewCounts() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            var buttons = Descendants(view).OfType<NavigationButton>().ToDictionary(button => button.Text);
            Assert.Equal(7, buttons.Count);
            Assert.Equal("Ship, selected", buttons["Ship"].AccessibleName);
            Assert.Equal("Timers, 3 to review", buttons["Timers"].AccessibleName);
            Assert.Equal("Trading, 2 to review", buttons["Trading"].AccessibleName);
            buttons["Timers"].PerformClick();
            Assert.Equal("Timers, selected, 3 to review", buttons["Timers"].AccessibleName);
            window.ShowTimers(fullDemo: true);
            Assert.Equal("Timers, selected, 7 to review", buttons["Timers"].AccessibleName);
            computer.Settings.Freeze(new ComputerConfig { Watchers = false });
            window.RefreshView();
            Assert.Equal("Timers, selected", buttons["Timers"].AccessibleName);
            Assert.Equal("Trading", buttons["Trading"].AccessibleName);
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task TradingAndSettingsShareAContentWidthAtDefaultAndWideSizes() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            foreach (var width in new[] { view.Width, view.Width + 300 })
            {
                view.Width = width;
                window.ShowSetting("Characters");
                var cardWidth = Descendants(view).OfType<ComboBox>().Single().Parent!.Parent!.Width;
                window.ShowTradingDemo("all");
                var grid = Assert.Single(Descendants(view).OfType<WholeRowGrid>(), table => table.Visible);
                Assert.Equal(cardWidth, grid.Width);
            }
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task ShipCardsAndSetupShareTheCenteredColumnAtDefaultAndWideSizes() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            int? initialLeft = null;
            foreach (var width in new[] { view.Width, view.Width + 300 })
            {
                view.Width = width;
                window.ShowConnectedDemo();
                var picker = Assert.Single(Descendants(view).OfType<ComboBox>(), c => c.AccessibleName == "Followed pilot");
                var profile = picker.Parent!.Parent!;
                var tiles = Descendants(view).OfType<Button>().Where(b => b.Visible && b.Name.StartsWith("ship-board-", StringComparison.Ordinal))
                    .Select(b => b.Parent!).ToArray();
                Assert.Equal(4, tiles.Length);
                var left = Left(profile);
                if (initialLeft is { } prior) Assert.Equal(prior + 150, left);
                initialLeft = left;
                Assert.Equal(left, Left(tiles[0]));
                Assert.Equal(left, Left(tiles[2]));
                Assert.Equal(left + profile.Width, Left(tiles[1]) + tiles[1].Width);
                Assert.Equal(left + profile.Width, Left(tiles[3]) + tiles[3].Width);
                Assert.Equal(tiles[0].Top, tiles[1].Top);
                Assert.Equal(tiles[2].Top, tiles[3].Top);
                var cardWidth = profile.Width;

                window.ShowFirstRunDemo(failed: true);
                var connect = Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Connect EVE");
                var setup = connect.Parent!.Parent!;
                Assert.Equal(left, Left(setup));
                Assert.Equal(cardWidth, setup.Width);
                Assert.Equal(Left(connect), Left(Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Retry")));
            }
            return Task.CompletedTask;
        });

        static int Left(Control control)
        {
            var x = 0;
            for (Control? parent = control; parent is not null; parent = parent.Parent) x += parent.Left;
            return x;
        }
    });

    [Fact]
    public Task WholeRowGridRecognizesOnlyTheClippedTrailingRow() => RunOnSta(_ =>
    {
        using var grid = new WholeRowGrid
        {
            Width = 270, Height = 100, BorderStyle = BorderStyle.None, RowHeadersVisible = false,
            AllowUserToAddRows = false, ColumnHeadersHeight = 25, RowTemplate = { Height = 30 }
        };
        grid.Columns.Add("name", "Name");
        grid.Rows.Add(5);
        grid.CreateControl();
        Assert.False(grid.IsPartialRow(0));
        Assert.False(grid.IsPartialRow(1));
        Assert.True(grid.IsPartialRow(2));
        Assert.False(grid.IsPartialRow(3));
        grid.CurrentCell = grid.Rows[2].Cells[0];
        grid.FirstDisplayedScrollingRowIndex = 0;
        grid.RevealCurrentRow();
        Assert.Equal(1, grid.FirstDisplayedScrollingRowIndex);
        Assert.False(grid.IsPartialRow(2));
        Assert.False(grid.IsPartialRow(1));
        Assert.True(grid.IsPartialRow(3));
        return Task.CompletedTask;
    });

    [Fact]
    public Task FightHistoryReservesThreeCompleteRowsWhenMoreEncountersExist() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowFightScrollDemo();
            var grid = Assert.Single(Descendants(view).OfType<WholeRowGrid>());
            Assert.Equal(5, grid.RowCount);
            Assert.Equal(grid.ColumnHeadersHeight + 3 * grid.RowTemplate.Height, grid.Height);
            var graph = Assert.Single(Descendants(view), control =>
                control.AccessibleName == "Logged damage by seconds since first contact");
            Assert.Equal(grid.Width, graph.Parent!.Width);
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task QuietShipShowsFlightStateAndActiveMute() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowConnectedDemo(quiet: true, docked: true);
            Assert.Contains(Labels(), text => text == "Docked");
            Assert.DoesNotContain("No active alerts", Labels());
            window.ShowConnectedDemo(quiet: true);
            Assert.Contains("In space", Labels());
            computer.MuteAlertsFor(TimeSpan.FromMinutes(30));
            window.RefreshView();
            Assert.Contains($"Muted until {EveTime.Clock(computer.UtcNow.AddMinutes(30))} UTC", Labels());
            computer.ResumeAlerts();
            window.RefreshView();
            Assert.DoesNotContain(Labels(), text => text.StartsWith("Muted until", StringComparison.Ordinal));
            return Task.CompletedTask;

            IEnumerable<string> Labels() => Descendants(view).OfType<Label>().Where(label => label.Visible).Select(label => label.Text);
        });
    });

    [Fact]
    public Task ShipBoardShowsUpcomingWorkAndOpensItsSource() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowConnectedDemo();
            Assert.Contains("Likely gate camp", Labels());
            Assert.Contains("Auto reroute on", Labels());
            Assert.Contains("Kills reported", Labels());
            Assert.Contains("No kills", Labels());
            Assert.Contains("No coverage", Labels());
            Assert.Contains("3 jumps left", Labels());
            var gateState = Assert.Single(Descendants(view).OfType<Label>(), label => label.Text == "Kills reported");
            Assert.True(gateState.Width > 0 && gateState.Height > 0);
            Assert.InRange(gateState.Right, 1, gateState.Parent!.Width);
            var route = Card("Route");
            var deadlines = Card("Deadlines");
            Assert.Equal(route.Parent!.Top, deadlines.Parent!.Top);
            var deadline = deadlines.AccessibleName!;
            Assert.Equal("Deadlines, War starts, Demo Trader, in 17m, Extractor expires, Demo Pilot, in 32m, Courier due, Demo Trader, in 48m", deadline);
            Assert.Contains("1 undercut", Card("Orders").AccessibleName!);
            Assert.Contains("1 outbid", Card("Orders").AccessibleName!);
            Assert.Contains(Descendants(view).OfType<NavigationButton>(), b => b.AccessibleName == "Timers, 3 to review");
            Assert.Contains(Descendants(view).OfType<NavigationButton>(), b => b.AccessibleName == "Trading, 2 to review");
            Assert.Contains("Confessor · Amamake", Card("Fight").AccessibleName!);

            route.PerformClick();
            Assert.Contains("Huola · Demo Pilot", Labels());
            window.ShowPage("Ship");
            Card("Fight").PerformClick();
            var fight = Descendants(view).OfType<DataGridView>().Single().SelectedRows[0];
            Assert.Equal("Confessor", fight.Cells[2].Value);
            Assert.Equal("Amamake", fight.Cells[3].Value);
            Assert.Equal("Jumped out", fight.Cells[4].Value);

            window.ShowPage("Ship");
            Card("Deadlines").PerformClick();
            Assert.Contains(Descendants(view), control => control.AccessibleName?.StartsWith("War starts, Demo Trader", StringComparison.Ordinal) == true);

            window.ShowConnectedDemo(quiet: true);
            Assert.DoesNotContain("Likely gate camp", Labels());
            computer.Configure(config => { config.AutoReroute = false; config.Watchers = false; });
            window.RefreshView();
            Assert.Contains("Auto reroute off", Labels());
            Assert.DoesNotContain(Descendants(view), c => c.Visible && c.Name is "ship-board-deadlines" or "ship-board-orders");
            Assert.True(Card("Fight").Visible);
            return Task.CompletedTask;

            Button Card(string title) => Assert.Single(Descendants(view).OfType<Button>(),
                button => button.Visible && button.Name == $"ship-board-{title.ToLowerInvariant()}");
            IEnumerable<string> Labels() => Descendants(view).OfType<Label>().Where(label => label.Visible).Select(label => label.Text);
        });
    });

    [Theory]
    [InlineData(false, "All trading characters", "Large Skill Injector")]
    [InlineData(true, "Demo Trader", "Nanite Repair Paste")]
    public Task ShipOrdersOpenTheReviewOrSelectTheOnlyException(bool single, string character, string item) => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowTimers();
            window.ShowConnectedDemo(quiet: true, singleOrder: single);
            Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Name == "ship-board-orders").PerformClick();
            Assert.Equal(character, Assert.Single(Descendants(view).OfType<ComboBox>(), c => c.AccessibleName == "Trading character").Text);
            var grid = Assert.Single(Descendants(view).OfType<DataGridView>(), grid => grid.Visible);
            Assert.Equal(item, grid.SelectedRows[0].Cells[0].Value);
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task FirstRunShowsDataReadinessAndLinksToSetupPages() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowFirstRunDemo(failed: false);
            Assert.Contains("Setup", Labels());
            Assert.Contains("Downloading · 42%", Labels());
            Assert.Equal(42, Assert.Single(Descendants(view).OfType<ProgressBar>(), bar => bar.Visible).Value);
            Assert.DoesNotContain(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Retry");
            Click("Pair");
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Pair phone");
            Assert.DoesNotContain("Setup", Labels());
            window.ShowPage("Ship");
            Click("Set up");
            Assert.Contains("Claude Code", Labels());
            window.ShowFirstRunDemo(failed: true);
            Assert.Contains("Download failed", Labels());
            Click("Retry");
            window.ShowFirstRunDemo(failed: false, ready: true);
            Assert.Contains("Ready", Labels());
            Assert.DoesNotContain(Descendants(view).OfType<ProgressBar>(), bar => bar.Visible);
            window.ShowConnectedDemo();
            Assert.DoesNotContain("Setup", Labels());
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Visible && b.Name == "ship-board-route");
            return Task.CompletedTask;

            IEnumerable<string> Labels() => Descendants(view).OfType<Label>().Where(label => label.Visible).Select(label => label.Text);
            void Click(string text) => Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == text).PerformClick();
        });
    });

    [Fact]
    public Task TimersSortAcrossPilotsAndCanResumeTheBoardOrEnableChecks() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowTimers(fullDemo: true);
            var rows = Descendants(view).Where(control => control.AccessibleName?.Contains(" UTC", StringComparison.Ordinal) == true)
                .Select(control => control.AccessibleName!).ToArray();
            Assert.StartsWith("War starts, Demo Trader", rows[0]);
            Assert.EndsWith("in 17m", rows[0]);
            Assert.Contains(rows, row => row.StartsWith("2 extractors idle, Demo Pilot · Siseide III", StringComparison.Ordinal));
            Assert.Contains(Descendants(view), control => control.AccessibleName == "PI, Permission required");
            computer.Configure(c => { c.Enabled = false; c.Watchers = false; });
            window.RefreshView();
            Assert.DoesNotContain(Descendants(view), control => control is Label { Text: "Order exceptions" });
            Assert.DoesNotContain(Descendants(view), control => control is Button { Text: "Data access" });
            Click("Resume board");
            Assert.True(computer.Config.Enabled);
            Assert.False(computer.Config.Watchers);
            Assert.DoesNotContain(Descendants(view), control => control is Label { Text: "Order exceptions" });
            Assert.DoesNotContain(Descendants(view), control => control is Button { Text: "Data access" });
            Click("Enable checks");
            Assert.True(computer.Config.Watchers);
            Assert.Contains(Descendants(view), control => control.AccessibleName?.StartsWith("War starts, Demo Trader", StringComparison.Ordinal) == true);
            Click("Data access");
            Assert.Contains(Descendants(view), control => control is Label { Text: "Demo Scout" });
            return Task.CompletedTask;

            void Click(string title) => Descendants(view).OfType<Button>().Single(button => button.Text == title).PerformClick();
        });
    });

    [Fact]
    public Task FightTimesDistinguishEventsInsideOneUtcMinute() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowPartialReviewDemo();
            var controls = Descendants(view).ToArray();
            var labels = controls.OfType<Label>().Select(label => label.Text).ToArray();
            Assert.Contains("+5s", labels);
            Assert.Contains("+13s", labels);
            Assert.Contains("+43s", labels);
            Assert.Contains(labels, label => label.Contains(EveTime.PreciseStamp(computer.UtcNow.AddMinutes(-36)), StringComparison.Ordinal));
            Assert.Contains(controls, control => control.AccessibleName == "Logged damage by seconds since first contact");
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task ShipShowsTheNamedHullFromEsiWhenThePilotStartsOffline() => RunOnSta(async stop =>
    {
        var now = DateTime.UtcNow;
        var (esi, http) = TestEsiClientFactory.Create();
        http.QueueJsonResponse(new { ship_type_id = 34317, ship_item_id = 1, ship_name = "Demo Ship" },
            expiresIn: TimeSpan.FromMinutes(-1));
        http.Queue404();
        using var replay = new ReplayEngine(now, new ComputerConfig(), esi, configure: b =>
        {
            b.AddWebUi();
            b.Services.AddSingleton(new SsoOptions { ClientId = "ship-test", TokenFile = b.Configuration["EveSso:TokenFile"] });
        });
        var pilot = new StoredCharacter(42, "Pilot", "refresh", ["esi-location.read_ship_type.v1"], now);
        replay.Get<TokenStore>().Upsert(pilot);
        replay.Get<EveSsoService>().SeedAccessToken(pilot.CharacterId, "test", TimeSpan.FromMinutes(20));
        var map = ReplayEngine.Sde();
        map.Types[34317] = new("Confessor", 0, true, null);
        replay.Pilot.SetSde(map);
        replay.Pilot.SetWho(pilot);
        Assert.False(replay.Pilot.Now.Online);

        var engineReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEngine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = replay.Get<SettingsStore>().Ownership.RunAsync($"ship-test-{Guid.NewGuid():N}",
            TimeSpan.Zero, () => { }, _ =>
            {
                engineReady.SetResult();
                return stopEngine.Task;
            }, CancellationToken.None);
        try
        {
            Assert.Same(engineReady.Task, await Task.WhenAny(engineReady.Task, engine).WaitAsync(stop));
            await WithViewAsync(replay.Services, async (window, view) =>
            {
                var label = Descendants(view).OfType<Label>().Single(l => l.AccessibleName == "Ship");
                Assert.DoesNotContain(Descendants(view), control => control.Visible && control.Name.StartsWith("ship-board-", StringComparison.Ordinal));
                const string ship = "Confessor · Demo Ship";
                var lastKnown = $"{ship} · Last known";
                await AssertShipLabelAsync(lastKnown);
                Assert.EndsWith("/characters/42/ship", Assert.Single(http.Requests).RequestUri!.AbsolutePath);

                replay.Pilot.SetOnline(true);
                window.RefreshView();
                Assert.Equal(ship, label.Text);

                replay.Time.Advance(TimeSpan.FromSeconds(31));
                await AssertShipLabelAsync(lastKnown);
                Assert.Equal(2, http.Requests.Count);

                async Task AssertShipLabelAsync(string expected)
                {
                    if (label.Text != expected)
                    {
                        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        void OnTextChanged(object? sender, EventArgs args)
                        {
                            if (label.Text is not ("—" or "Checking…")) changed.TrySetResult();
                        }

                        label.TextChanged += OnTextChanged;
                        try
                        {
                            window.RefreshView();
                            await changed.Task.WaitAsync(stop);
                        }
                        finally { label.TextChanged -= OnTextChanged; }
                    }
                    Assert.Equal(expected, label.Text);
                }
            });
        }
        finally
        {
            stopEngine.TrySetResult();
            await engine;
        }
    });

    [Fact]
    public Task DesktopRailKeepsMissionAndAlertDetailsInTheirDestinations() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            var rail = view.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToArray();
            Assert.Equal(["Ship", "Route", "Scans", "Fights", "Trading", "Timers", "Settings"], rail.Select(b => b.Text));
            AssertSelected("Ship");
            Assert.DoesNotContain(Labels(), l => l.Text is "Static data" or "Combat logs");

            window.ShowPrepDemo("flight");
            Descendants(view).OfType<Button>().Single(b => b.Text == "Mission").PerformClick();
            AssertSelected("Route");
            Assert.Contains(Labels(), l => l.Text == "Mission");
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Text == "Mark triggered");

            rail.Single(b => b.Name == "Timers").PerformClick();
            AssertSelected("Timers");
            Assert.Contains(Labels(), l => l.Text == "Deadlines");
            Descendants(view).OfType<CheckBox>().Single(b => b.Text == "History").Checked = true;
            Assert.DoesNotContain(Labels(), l => l.Text == "Deadlines");
            window.OpenEvent(computer.Recent(1).Single());
            AssertSelected("Timers");
            Assert.Contains(Labels(), l => l.Text == "Scrambled");

            window.ShowLossDemo();
            AssertSelected("Fights");
            var encounters = Descendants(view).OfType<DataGridView>().Single();
            Assert.Equal("Vexor", encounters.SelectedRows[0].Cells[2].Value);
            Assert.Equal("Ship lost", encounters.SelectedRows[0].Cells[4].Value);
            Assert.Contains(Labels(), l => l.Text.StartsWith("Killmail only", StringComparison.Ordinal));
            Assert.DoesNotContain(Labels(), l => l.Text == "EVE Board Computer" || l.Text == "Ship lost");
            encounters.Rows[0].Selected = true;
            Assert.Contains(Labels(), l => l.Text == "Logged damage");
            var firstMoment = Assert.Single(Labels(), l => l.Text == "Under fire · Hostile Pilot · Svipul");
            var bottom = firstMoment.Bottom;
            for (var parent = firstMoment.Parent; parent is not null && parent != view; parent = parent.Parent)
                bottom += parent.Top;
            Assert.InRange(bottom, 1, view.ClientSize.Height);
            Assert.DoesNotContain(Labels(), l => l.Text == "Debrief");
            window.DemoAssistant = MainWindow.AssistantDemo.Connected;
            window.OpenFights();
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Visible && b.AccessibleName == "Copy question for a debrief");
            window.DemoAssistant = MainWindow.AssistantDemo.Saved;
            window.OpenFights();
            Assert.Contains(Labels(), l => l.Text.StartsWith("Claude · ", StringComparison.Ordinal));
            Assert.DoesNotContain(Descendants(view).OfType<Button>(), b => b.Visible && b.AccessibleName == "Copy question for a debrief");

            window.ShowConnectedDemo(quiet: true);
            Assert.Contains(Labels(), l => l.Text == "Vexor · Saved to fittings by Claude");
            window.DemoAssistant = MainWindow.AssistantDemo.None;

            window.OpenEvent(new(DateTime.UtcNow, 1, "market", "Outbid", RuleId: "market.outbid",
                Payload: JsonSerializer.SerializeToElement(new { pilot_id = 2, order_id = 6 })));
            AssertSelected("Trading");

            window.ShowOpportunityDemo("haul");
            Descendants(view).OfType<Button>().Single(b => b.Name == "opportunity-action").PerformClick();
            AssertSelected("Route");
            var watch = Assert.Single(Descendants(view).OfType<Button>(), b => b.Name == "haul-watch" && b.Visible);
            Assert.True(watch.Enabled);
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Text == "Set destination & watch" && b.Visible && b.Enabled);
            watch.PerformClick();
            Assert.Contains(Labels(), l => l.Text.EndsWith(" · Watch only", StringComparison.Ordinal));
            window.DeviateHaulWatchDemo();
            Assert.Contains(Labels(), l => l.Text == "Watch only · Off route");
            rail.Single(b => b.Name == "Route").PerformClick();
            Assert.Contains(Descendants(view).OfType<TextBox>(), b => b.Visible && b.AccessibleName == "Origin");

            window.DemoAssistant = MainWindow.AssistantDemo.Saved;
            window.ShowOpportunityDemo("haul", withoutQuotes: true);
            Assert.Contains(Labels(), l => l.Text == "Plans");
            Assert.Contains(Labels(), l => l.Text == "No quotes");
            Assert.Contains(Labels(), l => l.Text.StartsWith("Quote ", StringComparison.Ordinal));
            Assert.Contains(Labels(), l => l.Text == "Stale");
            var plans = Assert.Single(Descendants(view).OfType<ComboBox>(), c => c.AccessibleName == "Saved haul plans");
            Assert.Contains("Amarr → Jita · 294", plans.Text);
            Assert.Contains(Descendants(view).OfType<ComboBox>(), c => c.AccessibleName == "Origin" && c.Text == "Amarr");
            Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Name == "haul-plan-route").PerformClick();
            AssertSelected("Route");

            window.DemoAssistant = MainWindow.AssistantDemo.BelowFloor;
            window.ShowOpportunityDemo("haul");
            Assert.Contains(Labels(), l => l.Text == "Below your floor");
            Assert.DoesNotContain(Labels(), l => l.Text.StartsWith("Buy the quoted load", StringComparison.Ordinal));
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Visible && b.Name == "haul-plan-refresh");
            Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Name == "haul-plan-route").PerformClick();
            AssertSelected("Route");
            Assert.Contains(Labels(), l => l.Text.StartsWith("Saved quote", StringComparison.Ordinal));
            Assert.Contains(Labels(), l => l.Text.StartsWith("Buy the quoted load", StringComparison.Ordinal));

            IEnumerable<Label> Labels() => Descendants(view).OfType<Label>().Where(l => l.Visible);
            void AssertSelected(string destination) =>
                Assert.Equal(destination, Assert.Single(rail, b => b.AccessibleName!.Contains(", selected")).Text);

            return Task.CompletedTask;
        });
        Assert.Empty(http.Requests);
    });

    [Fact]
    public Task ScansAndReviewExposeEvidenceAndContractOpensInOneStep() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http, abyssEnabled: true);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.DemoAssistant = MainWindow.AssistantDemo.Connected;
            window.ShowPrepDemo("scans");
            var scan = view.Controls.Find("scan-D-scan", true).Single();
            var labels = Descendants(scan).OfType<Label>().Select(l => l.Text).ToArray();
            Assert.Contains(labels, l => l.EndsWith("8 ships", StringComparison.Ordinal));
            Assert.Contains("Combat scanner probes", labels);
            Assert.Contains("Added · Stiletto", labels);
            Assert.Contains(labels, l => l.Contains("5 × Svipul", StringComparison.Ordinal));
            var copy = Assert.Single(Descendants(scan).OfType<Button>(), b => b.Text == "Copy question");
            Assert.Equal("Copy question about these scans", copy.AccessibleName);
            Assert.Contains(Descendants(scan).OfType<Button>(), b => b.AccessibleName == "Question options");
            Assert.DoesNotContain(Descendants(scan).OfType<Button>(), b => b.Text == "Ask" || b.Text == "Preview");
            using var preview = window.CreateScanPreviewDemo();
            Assert.Equal("Question", preview.Text);
            Assert.Equal("Copy question", Assert.IsType<Button>(preview.AcceptButton).Text);

            window.OpenFights();
            Assert.Single(Descendants(view).OfType<Button>(), b => b.Text == "Last Abyss run (alpha)").PerformClick();
            Assert.Contains(Descendants(view).OfType<Label>(), l => l.Text == "Last Abyss run (alpha)");
            Assert.Contains(Descendants(view).OfType<Label>(), l => l.Text == "Elapsed · 13:00");
            Assert.Contains(Descendants(view).OfType<Label>(), l => l.Text == "Room 2 · 5:06");

            window.ShowContractDemo(expired: false);
            var open = Assert.Single(Descendants(view).OfType<Button>(), b => b.Text == "Open contract in EVE");
            open.PerformClick();
            Assert.DoesNotContain(Descendants(view).OfType<Button>(), b => b.Text.StartsWith("Confirm open", StringComparison.Ordinal));
            window.ShowContractDemo(expired: true);
            Assert.DoesNotContain(Descendants(view).OfType<Button>(), b => b.Text == "Open contract in EVE");
            return Task.CompletedTask;
        });
        Assert.Empty(http.Requests);
    });

    [Fact]
    public Task InboxContractSecurityUsesADecimalPointInGermanCulture() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
                window.ShowContractDemo(expired: false);
                Assert.Contains(Descendants(view).OfType<Label>(), label => label.Text == "High-sec pickup · 1.0 sec · 9 jumps");
            }
            finally { CultureInfo.CurrentCulture = previous; }
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task OrdersDemoLaysOutPopulatedGridWithoutCreatingAWindowHandle() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowTradingDemo("review");
            var grid = Assert.Single(Descendants(view).OfType<DataGridView>(), g => g.Visible);
            Assert.Contains(grid.Rows.Cast<DataGridViewRow>(), row => Equals(row.Cells[0].Value, "Large Skill Injector"));
            Assert.Equal("Station", grid.Columns[1].HeaderText);
            Assert.DoesNotContain("Demo Pilot", grid.Rows[0].Cells[1].ToolTipText);
            Assert.False(grid.IsHandleCreated);
            window.ShowTradingDemo("unchecked");
            grid = Assert.Single(Descendants(view).OfType<DataGridView>(), g => g.Visible);
            Assert.Equal("Unchecked", grid.Rows[0].Cells[2].Value);
            Assert.Equal("", grid.Rows[0].Cells[5].Value);
            window.ShowTradingDemo("all");
            grid = Assert.Single(Descendants(view).OfType<DataGridView>(), g => g.Visible);
            Assert.Equal("Station / pilot", grid.Columns[1].HeaderText);
            Assert.Contains(grid.Rows.Cast<DataGridViewRow>(), row => row.Cells[1].ToolTipText.Contains("Demo Pilot"));
            window.ShowSetting("Characters");
            var orderAccess = Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Order access");
            Assert.True(orderAccess.Enabled);
            Assert.Contains(orderAccess.Parent!.Controls.OfType<Label>(), l => l.Text == "Demo Scout");
            return Task.CompletedTask;
        });
        Assert.Empty(http.Requests);
    });

    [Fact]
    public void HaulPlanPrefersTheExactQuoteAndKeepsSavedLoadsScopedToPilotRouteItemAndQuantity()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var load = new HaulBoardRoute("jita", "amarr", 34, 200);
        var original = load.QuoteId(now.AddMinutes(-3), now.AddMinutes(-4));
        var refreshed = load.QuoteId(now, now);
        var saved = Plan(2, load, original);
        var plans = new[]
        {
            Plan(1, load, refreshed), Plan(2, load with { To = "rens" }, refreshed),
            Plan(2, load with { TypeId = 99 }, refreshed), Plan(2, load, refreshed), saved
        };

        Assert.Equal(now.AddMinutes(-4), load.QuotedAt(original));
        Assert.Same(saved, MainWindow.FindHaulPlan(plans, 2, "jita", "amarr", 34, 200, original));
        Assert.Same(plans[3], MainWindow.FindHaulPlan(plans, 2, "jita", "amarr", 34, 200, "new-quote"));
        Assert.Null(MainWindow.FindHaulPlan(plans, 3, "jita", "amarr", 34, 200, original));
        Assert.Null(MainWindow.FindHaulPlan(plans, 2, "jita", "amarr", 34, 20, "new-quote"));

        BoardResultView Plan(long pilot, HaulBoardRoute route, string quote) =>
            new(new(Guid.NewGuid(), "Codex", now, new(AssistantBoard.HaulPlan, pilot, quote, "Plan",
                ["quote"], now, quote, HaulRoute: route)), "current");
    }

    [Fact]
    public void SavedHaulPlansAreNewestFirstWithoutAQuoteAndDefaultToThePilotsHub()
    {
        const long pilotId = 90000001;
        var now = new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero);
        var load = new HaulBoardRoute("amarr", "jita", 97545, 294);
        var old = Plan(now.AddMinutes(-1), pilotId);
        var recent = Plan(now, pilotId);
        Assert.Equal([recent, old], MainWindow.SavedHaulPlans([old, Plan(now, 5), recent], pilotId));
        Assert.Empty(MainWindow.SavedHaulPlans([old, recent], 5));

        var map = new EveBoardComputer.Sde.SdeLite();
        map.Systems[30002187] = new("Amarr", 1, 10000043, 0);
        var pilot = new EveBoardComputer.Auth.StoredCharacter(pilotId, "Demo Pilot", "refresh", [], now);
        var docked = PilotFix.Unknown with { Who = pilot, SystemId = 30002187, Sde = map, Docked = true };
        Assert.Equal((1, 0), MainWindow.DefaultHaulHubs(docked, pilot.CharacterId));
        Assert.Equal((0, 1), MainWindow.DefaultHaulHubs(docked, 5));
        Assert.Equal((1, 0), MainWindow.DefaultHaulHubs(docked, 5, new() { StationId = 60008494 }));

        BoardResultView Plan(DateTimeOffset savedAt, long ownerId) =>
            new(new(Guid.NewGuid(), "Codex", savedAt, new(AssistantBoard.HaulPlan, ownerId, "quote", "Plan",
                ["quote"], savedAt, savedAt.ToString(), HaulRoute: load)), "stale");
    }

    [Fact]
    public void RouteCoverageLabelsTheOldestCheckAcrossDifferentSystemWindows()
    {
        var oldest = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var now = oldest.AddMinutes(4);
        var option = new RouteService.Option([1, 2], [new("Alpha", .9, true, oldest), new("Bravo", .8, true, now)], [], true);

        Assert.Equal("2/2 systems checked · oldest 4 min ago", MainWindow.RouteCoverageLabel(option, now));
        Assert.Equal("2/2 systems checked · oldest just now", MainWindow.RouteCoverageLabel(option, oldest));
        var partial = option with { Stops = [option.Stops[0], new("Bravo", .8, false)], Complete = false };
        Assert.Equal("1/2 systems checked · oldest 4 min ago", MainWindow.RouteCoverageLabel(partial, now));
    }

    [Fact]
    public Task DetourCanBeConfirmedWithItsSecurityAndTheCurrentAutoRerouteSetting() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var board = replay.Get<BoardComputer>();
        board.UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowRouteDemo("detour");
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Watch only");
            var toggle = Assert.Single(Descendants(view).OfType<CheckBox>(), b => b.Text == "Auto reroute");
            Assert.True(toggle.Checked);
            Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Set destination & watch").PerformClick();
            Assert.True(HasLabel("Detour · 7 jumps"));
            Assert.True(HasLabel("5 low-sec"));
            Assert.True(HasLabel("Auga"));
            Assert.DoesNotContain(Descendants(view).OfType<Label>(), l => l.Visible && l.Text == "Vard");
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Visible && b.Enabled && b.Text == "Replace via low-sec");
            board.Settings.Freeze(new ComputerConfig { AutoReroute = false });
            window.RefreshView();
            Assert.False(Assert.Single(Descendants(view).OfType<CheckBox>(), b => b.Text == "Auto reroute").Checked);
            window.ShowSetting("Alerts");
            Assert.DoesNotContain(Descendants(view).OfType<CheckBox>(), b => b.Text == "Auto reroute");
            return Task.CompletedTask;

            bool HasLabel(string text) => Descendants(view).OfType<Label>().Any(l => l.Visible && l.Text == text);
        });
    });

    [Fact]
    public Task RouteComparisonAttachesZeroKillsToTheQuietOption() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowRouteDemo();
            var quiet = Assert.Single(Descendants(view).OfType<Label>(), label => label.Text == "0 observed gate kills");
            Assert.Contains(quiet.Parent!.Controls.OfType<Button>(), button => button.Text == "Safer");
            window.ShowRouteDemo("shortest");
            Assert.Contains(Descendants(view).OfType<Label>(), label =>
                label.Text.StartsWith("7 kills · 22 min span", StringComparison.Ordinal));
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task WatchedRouteLeadsWithRemainingJumpsAndKeepsThePlannerBehindAnAction() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowRouteDemo("watching");
            var labels = Descendants(view).OfType<Label>().Where(l => l.Visible).Select(l => l.Text).ToList();
            Assert.Contains("2 jumps · Watch only", labels);
            Assert.Contains("01", labels);
            Assert.Contains("02", labels);
            Assert.DoesNotContain(Descendants(view).OfType<TextBox>(), t => t.Visible && t.AccessibleName == "Destination");
            Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Plan route").PerformClick();
            Assert.Contains(Descendants(view).OfType<TextBox>(), t => t.Visible && t.AccessibleName == "Destination");
            return Task.CompletedTask;
        });
    });

    [Theory]
    [InlineData("evidence", RouteFeature.NoSaferRoute)]
    [InlineData("security", RouteFeature.AddsLowSec)]
    public Task TrayShowsTheDeclinedReasonImmediatelyBelowTheTitle(string state, string reason) => RunOnSta(_ =>
    {
        using var toast = new RerouteNotification(MainWindow.DemoReroute(state), _ => throw new InvalidOperationException());
        var labels = Descendants(toast).OfType<Label>().Select(l => l.Text).ToArray();
        Assert.Equal(RouteFeature.NotRerouted, labels[0]);
        Assert.Equal(reason, labels[1]);
        Assert.StartsWith("Osoggur / Amamake gate · Demo Pilot · 2 jumps ahead", labels[2]);
        return Task.CompletedTask;
    });

    [Fact]
    public Task LeavingRouteDuringARecheckPreservesOnlyTheCompletedPreview()
        => CheckRouteReentry(fails: false);

    [Fact]
    public Task FailedRouteRecheckClearsTheCompletedPreviewAndConfirmation()
        => CheckRouteReentry(fails: true);

    private static Task CheckRouteReentry(bool fails) => RunOnSta(async stop =>
    {
        var now = DateTime.UtcNow;
        var clock = new RouteClock(now);
        var handler = new RouteKills();
        using var http = new HttpClient(handler);
        using var replay = new ReplayEngine(now, new ComputerConfig(), configure: b =>
        {
            b.AddWebUi();
            b.Services.Replace(ServiceDescriptor.Singleton(new ZkillClient(http, clock)));
        });
        if (fails) replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, async (window, view) =>
        {
            window.ShowPage("Route");
            Input("Origin").Text = "Tama";
            Input("Destination").Text = ReplayEngine.Kedama.ToString();
            await StartCheck().WaitAsync(stop);
            Assert.True(TextIs("0 observed gate kills"));

            if (fails)
            {
                FindButton("Set destination & watch").PerformClick();
                Assert.True(TextIs("Replace waypoints"));
                Assert.True(FindButton("Replace via low-sec").Enabled);

                // The same destination ID no longer exists in the current map.
                var map = ReplayEngine.Sde();
                map.Systems.Remove(ReplayEngine.Kedama);
                map.Index();
                replay.Pilot.SetSde(map);
                await StartCheck().WaitAsync(stop);
                Assert.True(TextIs("Enter a system or NPC station."));
            }
            else
            {
                handler.Block = true;
                clock.UtcNow = now.AddMinutes(6);
                var check = StartCheck();
                Assert.Same(handler.Started.Task, await Task.WhenAny(handler.Started.Task, check).WaitAsync(stop));
                // Let the UI process the preview posted before the HTTP request started.
                await Task.Yield();
                Assert.True(TextIs("0/2 systems checked"));
            }

            window.ShowPage("Ship");
            window.ShowPage("Route");
            Assert.Equal(!fails, TextIs("0 observed gate kills"));
            Assert.False(TextIs("Replace waypoints"));
            Assert.DoesNotContain(ControlsOf<Label>(), label => label.Text == "0/2 systems checked");
            Assert.True(FindButton("Check").Enabled);
            if (fails)
                Assert.DoesNotContain(ControlsOf<Button>(), button => button.Text is "Watch only" or "Replace & watch" or "Set destination & watch");
            else
                await handler.Cancelled.Task.WaitAsync(stop);

            Task StartCheck()
            {
                var check = FindButton("Check");
                Assert.True(check.Enabled);
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                check.EnabledChanged += OnEnabledChanged;
                check.PerformClick();
                Assert.False(check.Enabled);
                return completed.Task;

                void OnEnabledChanged(object? sender, EventArgs args)
                {
                    if (!check.Enabled) return;
                    check.EnabledChanged -= OnEnabledChanged;
                    completed.TrySetResult();
                }
            }

            TextBox Input(string name) => ControlsOf<TextBox>().Single(input => input.AccessibleName == name);
            Button FindButton(string text) => ControlsOf<Button>().Single(button => button.Text == text);
            bool TextIs(string text) => ControlsOf<Label>().Any(label => label.Visible && label.Text == text);
            IEnumerable<T> ControlsOf<T>() where T : Control => Descendants(view).OfType<T>();
        });
    });

    private static ReplayEngine OfflineDesktopReplay(MockHttpMessageHandler http, bool abyssEnabled = false) =>
        new(DateTime.UtcNow, new ComputerConfig(), configure: b =>
        {
            b.AddWebUi();
            b.Services.AddSingleton(new DataPathOptions(b.Configuration["Computer:DataPath"]));
            b.Services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new OfflineHttpFactory(http)));
            b.Services.RemoveAll<MissionService>(); // Tracked missions come from the in-memory fixture.
            b.Services.AddSingleton(new NpcCatalogStore(() => throw new InvalidOperationException("Unexpected NPC catalog access")));
        }, abyssEnabled: abyssEnabled);

    private sealed class OfflineHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static async Task WithViewAsync(IServiceProvider services, Func<MainWindow, Control, Task> run)
    {
        await services.GetRequiredService<CharacterRoster>().RefreshAsync();
        using var view = new Panel();
        using var window = new MainWindow(services) { StartPosition = FormStartPosition.Manual };
        window.InitializeView();
        view.ClientSize = window.ClientSize;

        // Keep ordinary control visibility and layout without showing or activating a top-level form.
        view.Controls.AddRange(window.Controls.Cast<Control>().ToArray());
        await run(window, view);
    }

    private static async Task RunOnSta(Func<CancellationToken, Task> run)
    {
        var timeout = TimeSpan.FromSeconds(60);
        using var deadline = new CancellationTokenSource(timeout);
        var stop = deadline.Token;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                var context = new StaContext();
                SynchronizationContext.SetSynchronizationContext(context);
                context.Run(run(stop), stop);
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await finished.Task.WaitAsync(timeout);
    }

    // Dispatch managed continuations on the STA without a WinForms message loop.
    private sealed class StaContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _posted = new();

        public override void Post(SendOrPostCallback callback, object? state) => _posted.Add((callback, state));

        internal void Run(Task task, CancellationToken stop)
        {
            _ = task.ContinueWith(_ => Post(static _ => { }, null), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            while (!task.IsCompleted)
            {
                var (callback, state) = _posted.Take(stop);
                callback(state);
            }
            task.GetAwaiter().GetResult();
        }
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }

    private sealed class RouteClock(DateTime utcNow) : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class RouteKills : HttpMessageHandler
    {
        internal volatile bool Block;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Block)
            {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { Cancelled.TrySetResult(); }
            }
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]") };
        }
    }

    [Fact]
    public void ReturningFromHaulKeepsTheQuoteBoundToTheTaxPilot()
    {
        var now = DateTimeOffset.UtcNow;
        var quote = new TradingOpportunities.Haul("Tritanium", 34, 500, 5, 1_000, 1_500, 500,
            new(now.AddMinutes(-1), now.AddMinutes(5)), 5, 5);
        var trip = new MainWindow.HaulTrip(TradeHubs.All[0], TradeHubs.All[1], quote, 2, "Trading Alt");

        Assert.True(trip.Fresh(now));
        Assert.Equal("Trading Alt", trip.PilotName);
        Assert.True(trip.MatchesPilot(2));
        Assert.False(trip.MatchesPilot(1));
        Assert.False(trip.MatchesPilot(null));
    }

    [Fact]
    public Task HaulRouteActionsRequireFollowingTheQuotePilot() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            var now = DateTimeOffset.UtcNow;
            var quote = new TradingOpportunities.Haul("Tritanium", 34, 500, 5, 1_000, 1_500, 500,
                new(now.AddMinutes(-1), now.AddMinutes(5)), 5, 5);
            var trip = new MainWindow.HaulTrip(TradeHubs.All[0], TradeHubs.All[1], quote, 2, "Trading Alt");
            window.OpenHaulRoute(trip);

            Assert.False(FindButton("Watch only").Enabled);
            Assert.False(FindButton("Set destination & watch").Enabled);
            Assert.Contains(Descendants(view).OfType<Label>(), label => label.Visible && label.Text == "Follow Trading Alt");

            window.OpenHaulRoute(trip with { PilotId = 1, PilotName = "Demo Pilot" });
            Assert.True(FindButton("Watch only").Enabled);
            Assert.True(FindButton("Set destination & watch").Enabled);
            return Task.CompletedTask;

            Button FindButton(string text) => Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == text);
        });
    });

    [Fact]
    public Task HaulQuoteUsesTheVisibleInputsAfterSwitchingPilots() => RunOnSta(async stop =>
    {
        var now = DateTime.UtcNow;
        var (esi, http) = TestEsiClientFactory.Create();
        using var replies = http;
        for (var i = 0; i < 20; i++) http.Queue404();
        var followed = new StoredCharacter(42, "Pilot", "refresh", [TradingOrderService.OrdersScope], now);
        var alt = followed with { CharacterId = 43, Name = "Trading Alt", GrantId = Guid.NewGuid() };
        using var replay = new ReplayEngine(now, new ComputerConfig { Character = followed.Name, TradingAlts = [alt.CharacterId] }, esi,
            configure: b =>
            {
                b.AddWebUi();
                b.Services.AddSingleton(new SsoOptions { ClientId = "haul-test", TokenFile = b.Configuration["EveSso:TokenFile"] });
            });
        foreach (var pilot in new[] { followed, alt })
        {
            replay.Get<TokenStore>().Upsert(pilot);
            replay.Get<EveSsoService>().SeedAccessToken(pilot.CharacterId, "test", TimeSpan.FromMinutes(20));
        }
        await WithViewAsync(replay.Services, async (window, view) =>
        {
            window.ShowPage("Trading");
            var picker = Assert.Single(Descendants(view).OfType<ComboBox>(), c => c.AccessibleName == "Trading character");
            await WaitForEnabled(picker);
            Click("Opportunities");
            Click("Haul");
            Input("Budget ISK").Text = "50";

            picker.SelectedItem = Assert.Single(picker.Items.Cast<object>(), item => item.ToString() == alt.Name);
            await WaitForEnabled(picker);
            Assert.NotEqual("50", Input("Budget ISK").Text);

            Input("Budget ISK").Text = "0";
            await QuoteShows("Enter budget");
            Input("Budget ISK").Text = "1000";
            Input("Cargo m³").Text = "0";
            await QuoteShows("Enter cargo");
            Input("Cargo m³").Text = "100";
            Input("Freight ISK").Text = "-1";
            await QuoteShows("Enter freight");

            TextBox Input(string name) => Assert.Single(Descendants(view).OfType<TextBox>(), t => t.Visible && t.AccessibleName == name);
            Button FindButton(string text) => Assert.Single(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == text);
            void Click(string text) => FindButton(text).PerformClick();

            async Task QuoteShows(string expected)
            {
                var button = FindButton("Quote");
                button.PerformClick();
                await WaitForEnabled(button);
                Assert.Contains(Descendants(view).OfType<Label>(), label => label.Visible && label.Text == expected);
            }

            async Task WaitForEnabled(Control control)
            {
                if (control.Enabled) return;
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Enabled(object? _, EventArgs args)
                {
                    if (control.Enabled) ready.TrySetResult();
                }
                control.EnabledChanged += Enabled;
                try { await ready.Task.WaitAsync(stop); }
                finally { control.EnabledChanged -= Enabled; }
            }
        });
    });

    [Fact]
    public Task AutomaticClipboardAnalysisRejectsAReplacementAfterValidation() => RunOnSta(_ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var board = replay.Get<BoardComputer>();
        board.UseDemoData();
        board.Configure(c => c.ClipboardIntel = true);
        replay.Pilot.SetWho(new(1, "Demo Pilot", "", [], replay.Time.GetUtcNow()));
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(ReplayEngine.Tama, radius: 1);
        var scope = new ScanMemory.Scope(1, ReplayEngine.Tama);

        uint sequence = 41;
        int reads = 0;
        Action? replaceCopy = null;
        using var clipboard = new ClipboardIntel(replay.Services, () =>
        {
            var replace = replaceCopy;
            replaceCopy = null;
            replace?.Invoke();
            return sequence;
        }, () =>
        {
            reads++;
            return "ABC-123\tCosmic Signature\tWormhole\tUnstable Wormhole\t100.0%\t4.32 AU";
        });
        // A background copy can update provenance without triggering its own analysis.
        replaceCopy = () => clipboard.OnClipboard(++sequence, "EVE - Demo Pilot", foregroundOwnsCopy: false);

        clipboard.OnClipboard(sequence, "EVE - Demo Pilot", foregroundOwnsCopy: true);
        Assert.Equal(0, reads);
        Assert.Empty(board.Scans.Results(scope));

        clipboard.OnClipboard(sequence, "EVE - Demo Pilot", foregroundOwnsCopy: true);
        Assert.Equal(1, reads);
        Assert.Equal("Probe", Assert.Single(board.Scans.Results(scope)).Kind);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FailedLogoutKeepsCharacterSettingsUntilRemovalSucceeds() => RunOnSta(async stop =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var pilot = new StoredCharacter(42, "Pilot", "refresh", [], DateTimeOffset.UtcNow);
        var store = replay.Get<TokenStore>();
        store.Upsert(pilot);
        var board = replay.Get<BoardComputer>();
        board.Configure(c => { c.Character = pilot.Name; c.TradingAlts.Add(pilot.CharacterId); });
        await WithViewAsync(replay.Services, async (window, _) =>
        {
            using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = await Record.ExceptionAsync(() => window.RemoveCharacterAsync(pilot));
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            }

            var roster = replay.Get<CharacterRoster>();
            Assert.Equal(pilot.CharacterId, Assert.Single(store.Load()).CharacterId);
            Assert.Equal(pilot.CharacterId, Assert.Single(roster.Current!.Characters).CharacterId);
            Assert.Equal(pilot.Name, board.Config.Character);
            Assert.Contains(pilot.CharacterId, board.Config.TradingAlts);

            await window.RemoveCharacterAsync(pilot);
            Assert.Empty(store.Load());
            Assert.Empty(roster.Current!.Characters);
            Assert.Null(board.Config.Character);
            Assert.DoesNotContain(pilot.CharacterId, board.Config.TradingAlts);
        });
    });

    [Fact]
    public Task RemovingAStaleRosterRowClearsCharacterSettings() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var pilot = new StoredCharacter(42, "Pilot", "refresh", [], DateTimeOffset.UtcNow);
        replay.Get<TokenStore>().Upsert(pilot);
        var board = replay.Get<BoardComputer>();
        board.Configure(c => { c.Character = pilot.Name; c.TradingAlts.Add(pilot.CharacterId); });
        await WithViewAsync(replay.Services, async (window, _) =>
        {
            Assert.True(replay.Get<EveSsoService>().Logout(pilot.CharacterId));
            var roster = replay.Get<CharacterRoster>();
            var stale = Assert.Single(roster.Current!.Characters);
            await window.RemoveCharacterAsync(stale);

            Assert.Empty(roster.Current!.Characters);
            Assert.Null(board.Config.Character);
            Assert.DoesNotContain(pilot.CharacterId, board.Config.TradingAlts);
        });
    });

    [Fact]
    public Task RerouteNotificationKeepsStopAvailableAfterSaveFailure() => RunOnSta(_ =>
    {
        using var view = new Panel();
        var attempts = 0;
        using var notification = new RerouteNotification(MainWindow.DemoReroute("auto"), cue =>
        {
            if (++attempts == 1) throw new RouteFeature.StopSaveException(new IOException());
        });
        view.Controls.AddRange(notification.Controls.Cast<Control>().ToArray());
        var stop = Assert.Single(Descendants(view).OfType<Button>(), b => b.Text == "Stop");

        stop.PerformClick();
        Assert.True(stop.Visible);
        Assert.Contains(Descendants(view).OfType<Label>(), label => label.Text == "Stop not saved. Retry.");
        stop.PerformClick();
        Assert.Equal(2, attempts);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true, 1, "1 job ready")]
    [InlineData(true, 3, "3 jobs ready")]
    [InlineData(false, 3, "Jobs ready")]
    public void DeadlineCountRequiresCompleteCoverage(bool complete, int count, string label)
    {
        Assert.Equal(label, MainWindow.DeadlineLabel(new("jobs_ready", Count: count), complete));
    }

    [Theory]
    [InlineData("contract.first")]
    [InlineData("contract.find")]
    public void ContractWatchHasNoBrowserAction(string rule)
    {
        var contract = new Alert(DateTime.UtcNow, 1, "market", "Contract watch", RuleId: rule);
        Assert.Null(MainWindow.AlertActionFor(contract));
        Assert.Null(MainWindow.AlertActionFor(contract with { RuleId = "market.undercut" }));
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
    public void KillAlertHasAnExplicitOpenKillAction()
    {
        const string url = "https://zkillboard.com/kill/123/";
        var kill = new Alert(DateTime.UtcNow, 2, "kill", "Nearby kill", url);

        Assert.Equal(("Open kill", url), MainWindow.AlertActionFor(kill)!.Value);
        Assert.Null(MainWindow.AlertActionFor(kill with { Url = "https://example.com/kill/123/" }));
    }

    [Fact]
    public Task PhoneSettingsTrackListenerReadinessAndAgeWithoutRebuildingCards() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowSetting("Phone");
            Assert.DoesNotContain(Descendants(view).OfType<Label>(), label => label.Text == "Paired devices");
            Assert.Contains(Descendants(view).OfType<Button>(), button => button.Text == "Pair phone");
            window.ShowPairingDemo(paired: true);
            var label = Descendants(view).OfType<Label>().Single(l => l.Text.StartsWith("Last seen", StringComparison.Ordinal));
            var before = label.Text;
            replay.Time.Advance(TimeSpan.FromMinutes(10));
            window.RefreshView();
            Assert.False(label.IsDisposed);
            Assert.NotEqual(before, label.Text);
            Assert.Contains(Descendants(view).OfType<Label>(), l => l.Text == "Sharing on");

            window.ShowPairingDemo(paired: true, unavailable: true);
            Assert.Contains(Descendants(view).OfType<Label>(), l => l.Text == "Unavailable");
            Assert.Equal(2, Descendants(view).OfType<Button>().Count(b => b.Text == "Diagnostics"));
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task AFailedSpeechVoiceSaveRestoresTheLastSuccessfulSelection() => RunOnSta(_ =>
    {
        var folder = Directory.CreateTempSubdirectory("evebc-tray-settings-");
        try
        {
            var path = Path.Combine(folder.FullName, "computer.json");
            using var settings = new SettingsStore(path, watch: false);
            using var picker = MainWindow.SpeechVoicePicker(() => settings.Current.SpeechVoice, selected =>
            {
                try { settings.Update(config => config.SpeechVoice = selected); return true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            });

            Assert.Equal("George", picker.SelectedItem);
            Select("Nicole");
            Assert.Equal("Nicole", settings.Current.SpeechVoice);
            Assert.Equal("Nicole", picker.SelectedItem);

            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Select("System");
            Assert.Equal("Nicole", settings.Current.SpeechVoice);
            Assert.Equal("Nicole", picker.SelectedItem);

            void Select(string voice)
            {
                picker.SelectedItem = voice;
                typeof(ComboBox).GetMethod("OnSelectionChangeCommitted",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .Invoke(picker, [EventArgs.Empty]);
            }
        }
        finally { folder.Delete(recursive: true); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task PushSetupHasADirectTestAndSavingLeavesTheListenerOff() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowPhoneAlertsSetupDemo();
            var send = Descendants(view).OfType<Button>().Single(b => b.Text == "Send test");
            Assert.True(send.Enabled);
            Assert.DoesNotContain(Descendants(view).OfType<Button>(), b => b.Text == "Preview test");
            Descendants(view).OfType<Button>().Single(b => b.Text == "Save").PerformClick();
            Assert.NotNull(computer.Config.PushUrl);
            Assert.False(computer.Config.WebUi);
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task SignedOutPagesUseTheSameConnectLabel() => RunOnSta(async _ =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        replay.Get<BoardComputer>().UseDemoData();
        await WithViewAsync(replay.Services, (window, view) =>
        {
            window.ShowFirstRunDemo(failed: false);
            ConnectButton();
            window.ShowSetting("Characters");
            ConnectButton();
            window.ShowTradingDemo("signed-out");
            ConnectButton();
            Assert.DoesNotContain(Descendants(view).OfType<Label>(), l => l.Text == "4.28 B");
            window.ShowRouteDemo("public");
            ConnectButton();
            return Task.CompletedTask;

            void ConnectButton() => Assert.Single(Descendants(view).OfType<Button>(), b => b.Text == "Connect EVE" && b.Visible);
        });
    });

    [Fact]
    public void AssistantSetupAndHistoricalActivityHaveDistinctLabels()
    {
        var at = new DateTimeOffset(2026, 11, 30, 9, 56, 0, TimeSpan.Zero);
        Assert.Equal("—", MainWindow.AssistantLastUsed(null));
        Assert.Equal("Awaiting first use", MainWindow.AssistantLastUsed(new("Codex", null)));
        Assert.Equal(EveTime.Stamp(at.UtcDateTime), MainWindow.AssistantLastUsed(new("Codex", at)));
    }

    [Fact]
    public Task RebuildingRouteKeepsTheCheckAndLeavingRouteCancelsIt() => RunOnSta(async stop =>
    {
        using var http = new MockHttpMessageHandler();
        using var replay = OfflineDesktopReplay(http);
        await WithViewAsync(replay.Services, async (window, view) =>
        {
            window.ShowPage("Route");
            var finish = new TaskCompletionSource<RouteService.Preview>(TaskCreationOptions.RunContinuationsAsynchronously);
            var working = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var option = new RouteService.Option([1, 2], [new("Demo origin", 1, false), new("Demo destination", 1, false)], [], false);
            RouteService.Preview Pending() => new(null, new(2, 2, "Demo destination"), option, option, Checking: true);
            var check = window.RunRouteCheckAsync(async (progress, ct) =>
            {
                progress.Report(Pending());
                working.TrySetResult(ct);
                return await finish.Task.WaitAsync(ct);
            });
            var token = await working.Task.WaitAsync(stop);
            await Task.Yield(); // The STA queue receives the progress callback before the worker signals readiness.
            window.ShowPage("Route"); // The same view rebuild used by OnDpiChanged.
            Assert.False(token.IsCancellationRequested);
            Assert.Contains(Descendants(view).OfType<Button>(), b => b.Visible && b.Text == "Checking…" && !b.Enabled);
            Assert.Contains(Descendants(view).OfType<Label>(), l => l.Visible && l.Text == "0/2 systems checked");
            finish.SetResult(Pending() with { Checking = false });
            await check.WaitAsync(stop);
            Assert.Contains(Descendants(view).OfType<Label>(), l => l.Visible && l.Text.Contains("Demo destination", StringComparison.Ordinal));

            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            check = window.RunRouteCheckAsync(async (_, ct) =>
            {
                started.SetResult(ct);
                await Task.Delay(Timeout.Infinite, ct);
                return Pending();
            });
            var next = await started.Task.WaitAsync(stop);
            window.ShowPage("Ship");
            await check.WaitAsync(stop);
            Assert.True(next.IsCancellationRequested);
        });
    });

    [Fact]
    public void PhonePairing_HasALocalLinkWithoutLanAddresses()
    {
        var (here, phone) = MainWindow.PairingLinks(8790, "0427", []);

        Assert.Equal("http://localhost:8790/#pair=0427", here.AbsoluteUri);
        Assert.Empty(phone);
        Assert.False(MainWindow.CanOpen(here.AbsoluteUri));
        Assert.True(MainWindow.CanOpen("https://zkillboard.com/kill/1/"));
        Assert.True(MainWindow.CanOpen(Path.GetTempPath()));
    }

    [Theory]
    [InlineData("http://192.168.1.4:8790", "local network", "LAN")]
    [InlineData("http://100.64.0.10:8790", "Tailscale", "Tailscale")]
    public void PhonePairing_UsesTheAvailableNetwork(string url, string kind, string label)
    {
        var (_, phone) = MainWindow.PairingLinks(8790, "0427", [(url, kind)]);

        Assert.Equal(($"{url}/#pair=0427", label), Assert.Single(phone));
    }

    [Fact]
    public void PhonePairing_ListsTailscaleBeforeLanRegardlessOfDiscoveryOrder()
    {
        var (_, phone) = MainWindow.PairingLinks(8790, "0427",
        [
            ("http://192.168.1.4:8790", "local network"),
            ("http://192.168.1.5:8790", "local network"),
            ("http://100.64.0.10:8790", "Tailscale"),
        ]);

        Assert.Equal([("http://100.64.0.10:8790/#pair=0427", "Tailscale"), ("http://192.168.1.4:8790/#pair=0427", "LAN")], phone);
    }
}
