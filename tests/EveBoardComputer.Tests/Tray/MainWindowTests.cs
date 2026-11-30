using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

public sealed class MainWindowTests
{
    [Fact]
    public async Task ShipShowsTheNamedHullFromEsiWhenThePilotStartsOffline()
    {
        var now = DateTime.UtcNow;
        var (esi, http) = TestEsiClientFactory.Create();
        http.QueueJsonResponse(new { ship_type_id = 34317, ship_item_id = 1, ship_name = "Deas Mumhain" },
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

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var engineReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEngine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = replay.Get<SettingsStore>().Ownership.RunAsync($"ship-test-{Guid.NewGuid():N}",
            TimeSpan.FromSeconds(5), () => { }, _ =>
            {
                engineReady.SetResult();
                return stopEngine.Task;
            }, timeout.Token);
        try
        {
            await engineReady.Task.WaitAsync(timeout.Token);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ui = new Thread(() =>
            {
                try
                {
                    using var window = new MainWindow(replay.Services)
                    {
                        ShowInTaskbar = false,
                        StartPosition = FormStartPosition.Manual,
                        Location = new System.Drawing.Point(-20_000, -20_000)
                    };
                    window.Shown += async (_, _) =>
                    {
                        try
                        {
                            var label = Descendants(window).OfType<Label>().Single(l => l.AccessibleName == "Ship");
                            const string ship = "Confessor · Deas Mumhain";
                            var lastKnown = $"{ship} · Last known";
                            await Until(() => label.Text == lastKnown, timeout.Token);
                            Assert.EndsWith("/characters/42/ship", Assert.Single(http.Requests).RequestUri!.AbsolutePath);
                            replay.Pilot.SetOnline(true);
                            await Until(() => label.Text == ship, timeout.Token);
                            replay.Time.Advance(TimeSpan.FromSeconds(31));
                            await Until(() => label.Text == lastKnown, timeout.Token);
                            Assert.Equal(2, http.Requests.Count);
                            finished.SetResult();
                        }
                        catch (Exception ex) { finished.TrySetException(ex); }
                        finally { window.Close(); }
                    };
                    Application.Run(window);
                }
                catch (Exception ex) { finished.TrySetException(ex); }
            }) { IsBackground = true };
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            await finished.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            stopEngine.TrySetResult();
            await engine;
        }
    }

    [Fact]
    public async Task DesktopRailKeepsMissionAndAlertDetailsInTheirDestinations()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                using var replay = new ReplayEngine(DateTime.UtcNow, new ComputerConfig(), configure: b => b.AddWebUi());
                var computer = replay.Get<BoardComputer>();
                computer.UseDemoData();
                using var window = new MainWindow(replay.Services)
                {
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Location = new System.Drawing.Point(-20_000, -20_000)
                };
                window.Show();
                var rail = window.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToArray();
                Assert.Equal(["Ship", "Route", "Scans", "Fights", "Trading", "Timers", "Settings"], rail.Select(b => b.Text));
                AssertSelected("Ship");
                Assert.DoesNotContain(Labels(), l => l.Text is "Static data" or "Combat logs");

                window.ShowPrepDemo("flight");
                Children(window).OfType<Button>().Single(b => b.Text == "Mission").PerformClick();
                AssertSelected("Route");
                Assert.Contains(Labels(), l => l.Text == "Mission");
                Assert.Contains(Children(window).OfType<Button>(), b => b.Text == "Mark triggered");

                rail.Single(b => b.Name == "Timers").PerformClick();
                AssertSelected("Timers");
                Assert.Contains(Labels(), l => l.Text == "Deadlines");
                Children(window).OfType<CheckBox>().Single(b => b.Text == "History").Checked = true;
                Assert.DoesNotContain(Labels(), l => l.Text == "Deadlines");
                window.OpenEvent(computer.Recent(1).Single());
                AssertSelected("Timers");
                Assert.Contains(Labels(), l => l.Text == "Scram attempt");

                window.ShowLossDemo();
                AssertSelected("Fights");
                var encounters = Children(window).OfType<DataGridView>().Single();
                Assert.Equal("Vexor", encounters.SelectedRows[0].Cells[2].Value);
                Assert.Contains(Labels(), l => l.Text == "Ship lost");
                encounters.Rows[0].Selected = true;
                Assert.Contains(Labels(), l => l.Text == "Logged damage");
                Assert.DoesNotContain(Labels(), l => l.Text == "Debrief");
                window.DemoAssistant = MainWindow.AssistantDemo.Connected;
                window.OpenFights();
                Assert.Contains(Children(window).OfType<Button>(), b => b.Visible && b.AccessibleName == "Ask for a debrief");
                window.DemoAssistant = MainWindow.AssistantDemo.Saved;
                window.OpenFights();
                Assert.Contains(Labels(), l => l.Text.StartsWith("Claude · ", StringComparison.Ordinal));
                Assert.DoesNotContain(Children(window).OfType<Button>(), b => b.Visible && b.AccessibleName == "Ask for a debrief");

                window.ShowConnectedDemo(quiet: true);
                Assert.Contains(Labels(), l => l.Text == "Vexor · Saved to fittings by Claude");
                window.DemoAssistant = MainWindow.AssistantDemo.None;

                window.OpenEvent(new(DateTime.UtcNow, 1, "market", "Outbid", RuleId: "market.outbid",
                    Payload: JsonSerializer.SerializeToElement(new { pilot_id = 2, order_id = 6 })));
                AssertSelected("Trading");

                window.ShowOpportunityDemo("haul");
                Children(window).OfType<Button>().Single(b => b.Name == "opportunity-action").PerformClick();
                AssertSelected("Route");
                Assert.Contains(Children(window).OfType<Button>(), b => b.Name == "haul-watch" && b.Visible && b.Enabled);
                rail.Single(b => b.Name == "Route").PerformClick();
                Assert.Contains(Children(window).OfType<TextBox>(), b => b.Visible && b.AccessibleName == "Origin");

                window.DemoAssistant = MainWindow.AssistantDemo.Saved;
                window.ShowOpportunityDemo("haul", withoutQuotes: true);
                Assert.Contains(Labels(), l => l.Text == "Plans");
                Assert.Contains(Labels(), l => l.Text == "No quotes");
                Assert.Contains(Labels(), l => l.Text.StartsWith("Quote ", StringComparison.Ordinal));
                Assert.Contains(Labels(), l => l.Text == "Stale");
                var plans = Assert.Single(Children(window).OfType<ComboBox>(), c => c.AccessibleName == "Saved haul plans");
                Assert.Contains("Amarr → Jita · 294", plans.Text);
                Assert.Contains(Children(window).OfType<ComboBox>(), c => c.AccessibleName == "Origin" && c.Text == "Amarr");
                Assert.Single(Children(window).OfType<Button>(), b => b.Visible && b.Name == "haul-plan-route").PerformClick();
                AssertSelected("Route");

                window.DemoAssistant = MainWindow.AssistantDemo.BelowFloor;
                window.ShowOpportunityDemo("haul");
                Assert.Contains(Labels(), l => l.Text == "Below your floor");
                var conclusion = Assert.Single(Labels(), l => l.Text.StartsWith("Buy the quoted load", StringComparison.Ordinal));
                Assert.True(conclusion.Bounds.Bottom <= conclusion.Parent!.ClientSize.Height);
                Assert.Single(Children(window).OfType<Button>(), b => b.Visible && b.Name == "haul-plan-route").PerformClick();
                AssertSelected("Route");
                finished.SetResult();

                IEnumerable<Label> Labels() => Children(window).OfType<Label>().Where(l => l.Visible);
                void AssertSelected(string destination) =>
                    Assert.Equal($"{destination}, selected", Assert.Single(rail, b => b.AccessibleName!.EndsWith(", selected")).AccessibleName);
            }
            catch (Exception ex) { finished.TrySetException(ex); }
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));

        static IEnumerable<Control> Children(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                yield return child;
                foreach (var descendant in Children(child)) yield return descendant;
            }
        }
    }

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
        var now = new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero);
        var load = new HaulBoardRoute("amarr", "jita", 97545, 294);
        var old = Plan(now.AddMinutes(-1), 96812838);
        var recent = Plan(now, 96812838);
        Assert.Equal([recent, old], MainWindow.SavedHaulPlans([old, Plan(now, 5), recent], 96812838));
        Assert.Empty(MainWindow.SavedHaulPlans([old, recent], 5));

        var map = new EveBoardComputer.Sde.SdeLite();
        map.Systems[30002187] = new("Amarr", 1, 10000043, 0);
        var pilot = new EveBoardComputer.Auth.StoredCharacter(96812838, "Gorak", "refresh", [], now);
        var docked = PilotFix.Unknown with { Who = pilot, SystemId = 30002187, Sde = map, Docked = true };
        Assert.Equal((1, 0), MainWindow.DefaultHaulHubs(docked, pilot.CharacterId));
        Assert.Equal((0, 1), MainWindow.DefaultHaulHubs(docked, 5));
        Assert.Equal((1, 0), MainWindow.DefaultHaulHubs(docked, 5, new() { StationId = 60008494 }));

        BoardResultView Plan(DateTimeOffset savedAt, long pilotId) =>
            new(new(Guid.NewGuid(), "Codex", savedAt, new(AssistantBoard.HaulPlan, pilotId, "quote", "Plan",
                ["quote"], savedAt, savedAt.ToString(), HaulRoute: load)), "stale");
    }

    [Fact]
    public void RouteCoverageLabelsTheOldestCheckAcrossDifferentSystemWindows()
    {
        var oldest = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var now = oldest.AddMinutes(4);
        var option = new RouteService.Option([1, 2], [new("Alpha", .9, true, oldest), new("Bravo", .8, true, now)], [], true);

        Assert.Equal("Oldest check · 4 min ago", MainWindow.RouteCoverageLabel(option, now));
        Assert.Equal("Oldest check · just now", MainWindow.RouteCoverageLabel(option, oldest));
        Assert.Equal("Partial · oldest check 4 min ago", MainWindow.RouteCoverageLabel(option with { Complete = false }, now));
    }

    [Fact]
    public Task LeavingRouteDuringARecheckPreservesOnlyTheCompletedPreview()
        => CheckRouteReentry(fails: false);

    [Fact]
    public Task FailedRouteRecheckClearsTheCompletedPreviewAndConfirmation()
        => CheckRouteReentry(fails: true);

    private static async Task CheckRouteReentry(bool fails)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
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
                using var window = new MainWindow(replay.Services)
                {
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Location = new System.Drawing.Point(-20_000, -20_000)
                };
                window.Shown += async (_, _) =>
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        window.ShowPage("Route");
                        Input("Origin").Text = "Tama";
                        Input("Destination").Text = ReplayEngine.Kedama.ToString();
                        FindButton("Check").PerformClick();
                        await Until(() => TextIs("0 observed gate kills"), timeout.Token);

                        if (fails)
                        {
                            FindButton("Set destination & watch").PerformClick();
                            Assert.True(TextIs("Replace waypoints"));

                            // The same destination ID no longer exists in the current map.
                            var map = ReplayEngine.Sde();
                            map.Systems.Remove(ReplayEngine.Kedama);
                            map.Index();
                            replay.Pilot.SetSde(map);
                            FindButton("Check").PerformClick();
                            await Until(() => TextIs("Enter a system or NPC station."), timeout.Token);
                        }
                        else
                        {
                            handler.Block = true;
                            clock.UtcNow = now.AddMinutes(6);
                            FindButton("Check").PerformClick();
                            await Until(() => TextIs("Kills · 0/2 systems checked"), timeout.Token);
                            await handler.Started.Task.WaitAsync(timeout.Token);
                        }

                        window.ShowPage("Ship");
                        window.ShowPage("Route");
                        Assert.Equal(!fails, TextIs("0 observed gate kills"));
                        Assert.False(TextIs("Replace waypoints"));
                        Assert.DoesNotContain(ControlsOf<Label>(), label => label.Text.Contains("systems checked"));
                        Assert.True(FindButton("Check").Enabled);
                        if (fails)
                            Assert.DoesNotContain(ControlsOf<Button>(), button => button.Text is "Watch only" or "Replace & watch" or "Set destination & watch");
                        else
                            await handler.Cancelled.Task.WaitAsync(timeout.Token);
                        finished.TrySetResult();
                    }
                    catch (Exception ex) { finished.TrySetException(ex); }
                    finally { window.Close(); }
                };
                Application.Run(window);

                TextBox Input(string name) => ControlsOf<TextBox>().Single(input => input.AccessibleName == name);
                Button FindButton(string text) => ControlsOf<Button>().Single(button => button.Text == text);
                bool TextIs(string text) => ControlsOf<Label>().Any(label => label.Visible && label.Text == text);
                IEnumerable<T> ControlsOf<T>() where T : Control => Descendants(window).OfType<T>();
            }
            catch (Exception ex) { finished.TrySetException(ex); }
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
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

    private static async Task Until(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(20, ct);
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
    public void UnreleasedNotesUseCurrentNavigation()
    {
        var changelog = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md"));
        var unreleased = changelog.Split("## Unreleased", 2)[1].Split("\n## ", 2)[0];
        Assert.Contains("Timers holds deadlines, order exceptions, and contract matches", unreleased);
        Assert.Contains("Route → Mission", unreleased);
        Assert.Contains("Fights lists encounters", unreleased);
        Assert.DoesNotContain("Alerts holds", unreleased);
        Assert.DoesNotContain("Contracts holds", unreleased);
        Assert.DoesNotContain("tank estimate", unreleased);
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
