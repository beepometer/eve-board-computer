using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EveBoardComputer.Tests.Desktop;

[Collection("Avalonia desktop")]
public sealed class DesktopRouteTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 9, 54, 0, DateTimeKind.Utc);

    [Fact]
    public async Task RouteSignInFinishesWhenRosterGainsAPilot()
    {
        using var available = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        available.Start();
        var port = ((IPEndPoint)available.LocalEndpoint).Port;
        available.Stop();
        using var http = new HttpClient(new RouteKills());
        using var engine = new ReplayEngine(Now, new(), configure: b =>
        {
            b.Services.Replace(ServiceDescriptor.Singleton(sp =>
            {
                var options = new SsoOptions
                {
                    ClientId = "test-client", CallbackPort = port,
                    TokenFile = sp.GetRequiredService<SsoOptions>().TokenFile
                };
                return new EveSsoService(options, sp.GetRequiredService<TokenStore>(), http,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<EveSsoService>.Instance, null,
                    _ => true);
            }));
        });
        var roster = engine.Get<CharacterRoster>();
        await roster.RefreshAsync(true);
        await OnDesktop(() =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task? command = null;
            string? feedback = null;
            using var route = new RoutePage(new BoardData(engine.Services, null), new RouteDraft(),
                () => { }, run => command = run(), value => feedback = value, stop.Token, null, () => { });
            var button = Assert.Single(route.View.GetLogicalDescendants().OfType<Button>(),
                b => Equals(b.Content, BoardSignIn.ConnectLabel));
            Click(button);
            Until(() => feedback == "CCP sign-in pending", stop.Token);

            var pilot = new StoredCharacter(1, "Route Pilot", "replay", [], Now);
            engine.Get<TokenStore>().Upsert(pilot);
            var refresh = roster.RefreshAsync(true);
            Until(() => refresh.IsCompleted, stop.Token);
            refresh.GetAwaiter().GetResult();
            route.Refresh();

            Until(() => command!.IsCompleted, stop.Token);
            command!.GetAwaiter().GetResult();
            Assert.False(button.IsVisible);
        });
    }

    [Fact]
    public void CoverageUsesOldestCheckAcrossSystemWindows()
    {
        var oldest = Now.AddMinutes(-4);
        var option = new RouteService.Option([1, 2], [new("Alpha", .9, true, oldest), new("Bravo", .8, true, Now)], [], true);
        Assert.Equal("2/2 systems checked · oldest 4 min ago", RouteProjection.Coverage(option, Now));
        Assert.Equal("2/2 systems checked · oldest just now", RouteProjection.Coverage(option, oldest));
        Assert.Equal("1/2 systems checked · oldest 4 min ago", RouteProjection.Coverage(
            option with { Stops = [option.Stops[0], option.Stops[1] with { Checked = false }] }, Now));
    }

    [Fact]
    public void QuietEvidenceBelongsToSaferAndCheckingCannotClaimZeroKills()
    {
        var route = BoardSample.Route("route", Now);
        var safer = RouteProjection.Build(route.Preview!, route.Preference, route.Detour, Now);
        Assert.Equal("0 observed gate kills", safer.Safer.Evidence?.Text);
        Assert.Equal("Gulmorogod · Likely camp", safer.Shortest.Evidence?.Text);
        var shortest = RouteProjection.Build(route.Preview!, Galaxy.RoutePreference.Shortest, false, Now);
        Assert.StartsWith("7 kills · 22 min span", Assert.Single(shortest.Evidence).Evidence);
        var checking = BoardSample.Route("route-checking", Now);
        var pending = RouteProjection.Build(checking.Preview!, checking.Preference, false, Now);
        Assert.Null(pending.Safer.Evidence);
        Assert.Equal("Checking", pending.Stops[^1].Coverage);
    }

    [Theory]
    [InlineData("auto", "Detour set", null, "Avoided Auga / Amamake gate", true)]
    [InlineData("stopped", "Camp ahead", RouteFeature.Stopped, "Auga / Amamake gate", false)]
    [InlineData("evidence", "Camp ahead", RouteFeature.NoSaferRoute, "Osoggur / Amamake gate", false)]
    [InlineData("security", "Camp ahead", RouteFeature.AddsLowSec, "Osoggur / Amamake gate", false)]
    public void RerouteCardPreservesDecisionAndEvidence(string sample, string title, string? reason, string place, bool canStop)
    {
        var notice = BoardSample.Reroute(sample);
        var card = Assert.Single(RerouteCard.Build(canStop ? new(null, notice) : new(notice, null)));
        Assert.Equal((title, reason, place, notice.Detail), (card.Title, card.Reason, card.Place, card.Detail));
        Assert.Equal(canStop, card.StopId.HasValue);
    }

    [Theory]
    [InlineData("proposed", "Proposed", "Arm", "Dismiss", false)]
    [InlineData("armed", "Armed", "Pause", null, true)]
    [InlineData("paused", "Paused", "Resume", null, true)]
    public void AssistantWatchCarriesStateActionsAndMatch(string key, string status, string action, string? second, bool match)
    {
        var demo = BoardSample.Route($"route-assistant-watch-{key}", Now);
        var rule = RouteWatchRule.Build(demo.AssistantWatch!);
        Assert.Equal(status, rule.Status);
        Assert.Equal(new[] { action, second }.OfType<string>(), rule.Actions.Select(a => a.Label));
        Assert.Equal(match, rule.Match is not null);
        Assert.Equal("Demo Pilot → Rens · Codex", rule.Context);
    }

    [Theory]
    [InlineData("off-route", "Watch ended · Docked in Amarr, off route.")]
    [InlineData("unavailable", "Destination set · Watch unavailable · No stargate route")]
    [InlineData("assistant", "2 jumps · Watching")]
    public void WatchStatusExposesUnavailableOffRouteAndAttribution(string sample, string status)
    {
        var view = RouteWatchCard.Build("Demo Pilot", BoardSample.Route($"route-{sample}", Now).Watch, null, true, Now)!;
        Assert.Equal(status, view.State);
        Assert.Equal(sample == "assistant" ? "Set by Codex" : null, view.Attribution);
    }

    [Fact]
    public Task DetourConfirmationUsesItsStopsSecurityAndTheCurrentAutoRerouteSetting() =>
        InSample("route-detour", (window, board) =>
        {
            Assert.True(Button(window, "Watch only").IsEnabled);
            Assert.True(Toggle(window, "Auto reroute").IsChecked);
            var maxDetour = Assert.Single(Visible<NumericUpDown>(window), number =>
                AutomationProperties.GetName(number) == "Max detour extra jumps");
            Assert.Equal(10, maxDetour.Value);
            maxDetour.Value = 15;
            Assert.Equal(15, board.Config.MaxDetourExtraJumps);
            Click(window, "Set destination & watch");

            Assert.Contains("Detour · 7 jumps", Labels(window));
            Assert.Contains("5 low-sec", Labels(window));
            Assert.Contains("Auga", Labels(window));
            Assert.DoesNotContain("Vard", Labels(window));
            Assert.True(Button(window, "Replace via low-sec").IsEnabled);

            board.Settings.Freeze(new ComputerConfig { AutoReroute = false });
            window.Navigate("Route");
            Assert.False(Toggle(window, "Auto reroute").IsChecked);
            var brake = Toggle(window, "Camp brake");
            Assert.True(brake.IsChecked);
            brake.IsChecked = false;
            Assert.False(board.Config.CampBrake);
            window.Navigate("Settings");
            Assert.DoesNotContain(Visible<CheckBox>(window), box => Equals(box.Content, "Auto reroute"));
        });

    [Fact]
    public Task ShipRouteCardUsesRouteHandoffAndMissionStaysInTheRouteDestination() =>
        InSample("ship", (window, _) =>
        {
            Assert.Equal(["Ship", "Route", "Scans", "Fights", "Trading", "Timers", "Settings"],
                Visible<Button>(window).Take(7).Select(AutomationProperties.GetName).Select(name => name!.Split(',')[0]));
            Click(Assert.Single(Visible<Button>(window), b => AutomationProperties.GetName(b) == "Route" && b.Width != 112));
            Assert.Contains("Huola · Demo Pilot", Labels(window));
            Assert.DoesNotContain(Visible<TextBox>(window), box => AutomationProperties.GetName(box) is "Origin" or "Destination");
            Click(window, "Plan route");
            Assert.Equal("Huola", Input(window, "Destination").Text);
            Click(window, "Mission");
            Assert.Contains("Mission", Labels(window));
            Assert.Contains(Visible<Button>(window), b => AutomationProperties.GetName(b) == "Route, selected");
            Click(window, "‹ Route");
            Assert.Contains("Huola · Demo Pilot", Labels(window));
        }, page: "Ship");

    [Fact]
    public Task ShipMissionDrillDownShowsTrackedActionsWithRouteSelected() =>
        InSample("ship-trigger", (window, _) =>
        {
            Click(window, "Mission");
            Assert.Contains(Visible<Button>(window), b => AutomationProperties.GetName(b) == "Route, selected");
            Assert.Contains("Mission", Labels(window));
            Assert.True(Button(window, "Mark triggered").IsEnabled);
            Assert.True(Button(window, "Stop tracking").IsEnabled);
        }, page: "Ship");

    [Fact]
    public Task WatchedRouteLeadsWithRemainingJumpsAndHidesPlannerUntilRequested() =>
        InSample("route-watching", (window, _) =>
        {
            Assert.Contains("2 jumps · Watch only", Labels(window));
            Assert.Contains("01", Labels(window));
            Assert.Contains("02", Labels(window));
            Assert.DoesNotContain(Visible<TextBox>(window), box => AutomationProperties.GetName(box) is "Origin" or "Destination");
            Click(window, "Plan route");
            Assert.Equal("Rens", Input(window, "Destination").Text);
            Click(window, "Hide planner");
            Assert.DoesNotContain(Visible<TextBox>(window), box => AutomationProperties.GetName(box) is "Origin" or "Destination");
        });

    [Fact]
    public Task PublicRouteCanComparePathsAndOffersTheSharedConnectLabel() =>
        InSample("route-public", (window, _) =>
        {
            Assert.True(Button(window, "Connect EVE").IsEnabled);
            Assert.True(Button(window, "Check").IsEnabled);
            Click(window, "Shortest");
            Assert.Contains("Gulmorogod", Labels(window));
            Assert.DoesNotContain(Visible<Button>(window), button => Equals(button.Content, "Watch only"));
            Assert.DoesNotContain(Visible<CheckBox>(window), box => Equals(box.Content, "Auto reroute"));
        });

    [Fact]
    public Task MissionVariantOpensThePreviewAndCanReturnToItsPicker() =>
        InSample("route-mission-variants", (window, _) =>
        {
            var title = BoardSample.Mission().Title;
            Assert.Equal(title, Assert.Single(Visible<ComboBox>(window)).SelectedItem);
            Click(window, "Preview");
            Assert.Contains(title, Labels(window));
            Assert.Contains("Single Pocket · Initial Group", Labels(window));
            Assert.Contains("Pithior Renegade", Labels(window));
            Assert.Contains("Spawns reinforcement 1", Labels(window));
            Assert.True(Button(window, "Track mission").IsEnabled);
            Click(window, "Variants");
            Assert.Equal(title, Assert.Single(Visible<ComboBox>(window)).SelectedItem);
        });

    [Fact]
    public void OpenRouteRetainsHaulQuoteHubsItemQuantityAndPilot()
    {
        var draft = new RouteDraft();
        var quote = new TradingOpportunities.Haul("Tritanium", 34, 500, 5, 1_000, 1_500, 500,
            new(Now.AddMinutes(-1), Now.AddMinutes(5)), 5, 5, QuoteId: "exact quote");
        var haul = new HaulTrip(TradeHubs.All[0], TradeHubs.All[1], quote, 2, "Tax pilot");
        var options = new RouteOptions(CheckOnOpen: true, Haul: haul);
        draft.Open(haul.Origin.Name, haul.Destination.Name, options);
        Assert.True(draft.TakeCheckOnOpen());
        Assert.False(draft.TakeCheckOnOpen());
        Assert.Same(haul, draft.Options.Haul);
        Assert.Same(quote, draft.Options.Haul!.Quote);
        Assert.Equal((haul.Origin.Name, haul.Destination.Name), (draft.Origin, draft.Destination));
    }

    [Fact]
    public Task HaulWatchRequiresFollowingTheQuotePilotAndUsesTheHandedOffHubs() =>
        WithLiveRoute((window, engine, _, stop) =>
        {
            var origin = new TradeHub("origin", "Origin Hub", 1, 60_000_010);
            var destination = new TradeHub("destination", "Destination Hub", 1, 60_000_020);
            var map = ReplayEngine.Sde();
            map.StationSystem[origin.StationId] = ReplayEngine.Tama;
            map.StationSystem[destination.StationId] = ReplayEngine.Kedama;
            engine.Pilot.SetSde(map);

            var quote = new TradingOpportunities.Haul("Tritanium", 34, 500, 5, 1_000, 1_500, 500,
                new(Now.AddMinutes(-1), Now.AddMinutes(5)), 5, 5);
            var haul = new HaulTrip(origin, destination, quote, 2, "Tax pilot");
            window.OpenRoute(origin.Name, destination.Name, new(CheckOnOpen: true, Haul: haul));
            Until(() => Labels(window).Contains("0 observed gate kills"), stop);
            Assert.Contains("Follow Tax pilot", Labels(window));
            Assert.False(Button(window, "Watch only").IsEnabled);
            Assert.False(Button(window, "Set destination & watch").IsEnabled);

            haul = haul with { PilotId = 1, PilotName = "Route Pilot" };
            window.OpenRoute(origin.Name, destination.Name, new(CheckOnOpen: true, Haul: haul));
            Until(() => Labels(window).Contains("0 observed gate kills"), stop);
            Assert.Contains("Origin Hub  →  Destination Hub", Labels(window));
            Assert.True(Button(window, "Watch only").IsEnabled);
            Assert.True(Button(window, "Set destination & watch").IsEnabled);
            Click(window, "Watch only");
            const string blindWatch = "1 jump · Watch only · Not watching · No coverage";
            Until(() => Labels(window).Contains(blindWatch), stop);
            Assert.True(Button(window, "Stop watch").IsEnabled);
            Click(window, "Stop watch");
            Until(() => !Labels(window).Contains(blindWatch), stop);
            Assert.Null(engine.Get<RouteFeature>().View(engine.Pilot.Now));
        });

    [Fact]
    public Task RouteRebuildKeepsRecheckAndLeavingCancelsItWithOnlyCompletedPreviewRetained() =>
        WithLiveRoute((window, engine, kills, stop) =>
        {
            OpenTestRoute(window);
            Until(() => Labels(window).Contains("0 observed gate kills"), stop);
            kills.Block = true;
            engine.Time.Advance(TimeSpan.FromMinutes(6));
            Click(window, "Check");
            Until(() => kills.Started.Task.IsCompleted, stop);
            Until(() => Labels(window).Contains("0/2 systems checked"), stop);
            window.Navigate("Route");
            Assert.False(kills.Cancelled.Task.IsCompleted);
            Assert.False(Button(window, "Checking…").IsEnabled);

            window.Navigate("Ship");
            Until(() => kills.Cancelled.Task.IsCompleted, stop);
            window.Navigate("Route");
            Assert.Contains("0 observed gate kills", Labels(window));
            Assert.DoesNotContain("0/2 systems checked", Labels(window));
            Assert.DoesNotContain("Replace waypoints", Labels(window));
            Assert.True(Button(window, "Check").IsEnabled);
        });

    [Fact]
    public Task FailedRecheckClearsCompletedPreviewAndConfirmation() =>
        WithLiveRoute((window, engine, _, stop) =>
        {
            OpenTestRoute(window);
            Until(() => Labels(window).Contains("0 observed gate kills"), stop);
            Click(window, "Set destination & watch");
            Assert.True(Button(window, "Replace via low-sec").IsEnabled);

            var map = ReplayEngine.Sde();
            map.Systems.Remove(ReplayEngine.Kedama);
            map.Index();
            engine.Pilot.SetSde(map);
            Click(window, "Check");
            Until(() => Labels(window).Contains("Enter a system or NPC station."), stop);
            window.Navigate("Ship");
            window.Navigate("Route");

            Assert.DoesNotContain("0 observed gate kills", Labels(window));
            Assert.DoesNotContain("Replace waypoints", Labels(window));
            Assert.DoesNotContain(Visible<Button>(window), b => Equals(b.Content, "Set destination & watch"));
            Assert.True(Button(window, "Check").IsEnabled);
        });

    [Fact]
    public async Task LatePreviewAfterReplacingTheRouteOrSwitchingPilotsIsRejected()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var draft = new RouteDraft();
        draft.Bind(1);
        var example = BoardSample.Route("route-confirm-detour", Now);
        var selection = new RouteSelection(example.Preview!, example.Preference, example.Detour);
        draft.Result = selection.Preview;
        draft.UseDetour = true;
        draft.Confirmation = selection;
        Assert.True(draft.CanUse(selection, 1, selection.Preference, write: true));
        draft.Result = selection.Preview with { };
        Assert.False(draft.CanUse(selection, 1, selection.Preference, write: true));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<RouteService.Preview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checking = draft.CheckAsync(async (progress, _) =>
        {
            progress.Report(selection.Preview with { Checking = true });
            entered.SetResult();
            return await finish.Task;
        }, () => draft.PilotId == 1, stop.Token, () => { }, _ => { });
        await entered.Task.WaitAsync(stop.Token);
        Assert.False(draft.CanUse(selection, 1, selection.Preference, write: true));
        draft.Open("Jita", "Amarr", new());
        draft.Bind(2);
        finish.SetResult(selection.Preview);
        await checking.WaitAsync(stop.Token);

        Assert.False(draft.Checking);
        Assert.Null(draft.Displayed);
        Assert.Null(draft.Confirmation);
        Assert.False(draft.CanUse(selection, 2, selection.Preference, write: false));
    }

    [Fact]
    public Task QuitWaitsUntilThePreviousWaypointQueueIsRestored() =>
        WithPinnedRoute((window, flight, stop) =>
        {
            var (secondPin, releaseSecondPin) = flight.HoldResponse(request => request.Method == HttpMethod.Post
                && request.RequestUri!.Query.Contains("clear_other_waypoints=false", StringComparison.Ordinal));
            var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hold = flight.Handler.BeforeResponse!;
            flight.Handler.BeforeResponse = async (request, ct) =>
            {
                if (request.Method == HttpMethod.Post && request.RequestUri!.Query.Contains("destination_id=12&", StringComparison.Ordinal))
                {
                    restoring.TrySetResult();
                    await releaseRecovery.Task.WaitAsync(ct);
                }
                else await hold(request, ct);
            };
            flight.Accept(3);
            try
            {
                Click(window, "Replace & watch");
                Until(() => secondPin.IsCompleted, stop);
                var shutdown = window.StopAsync();
                Until(() => restoring.Task.IsCompleted, stop);
                Assert.False(shutdown.IsCompleted);
                Assert.True(window.IsVisible);
                releaseRecovery.TrySetResult();
                Until(() => shutdown.IsCompleted, stop);
                shutdown.GetAwaiter().GetResult();
                Assert.Equal([12L, 15, 14, 12], flight.Writes());
                Assert.Equal(12L, flight.Route.Watch.Current?.Destinations.Last());
                Assert.Equal("Previous waypoints restored", Assert.Single(flight.Engine.Get<WriteReceipts>()
                    .For(flight.Engine.Pilot.Now.Who!.CharacterId, "destination", "14")).Outcome);
            }
            finally
            {
                releaseSecondPin();
                releaseRecovery.TrySetResult();
                Dispatcher.UIThread.RunJobs();
            }
        });

    [Fact]
    public Task StopWatchLeavesAReplacementWatchInPlace() =>
        WithLiveRoute((window, engine, _, stop) =>
        {
            var routes = engine.Get<RouteFeature>();
            routes.Apply(new RouteRequest(ReplayEngine.Kedama, WatchOnly: true));
            window.Navigate("Route");
            var stale = Button(window, "Stop watch");
            routes.Apply(new RouteRequest(ReplayEngine.Okkamon, WatchOnly: true, Actor: "Codex",
                AttributionSource: WriteSource.Assistant));
            var replacement = routes.Watch.Current;
            Assert.NotNull(replacement);
            Click(stale);
            Assert.Same(replacement, routes.Watch.Current);
        });

    [Fact]
    public Task StopWatchRechecksTheWatchAfterWaitingForTheWaypointLock() =>
        WithPinnedRoute((window, flight, stop) =>
        {
            var pilotId = flight.Engine.Pilot.Now.Who!.CharacterId;
            var (entered, release) = flight.HoldResponse(request => request.Method == HttpMethod.Post);
            var stale = Button(window, "Stop watch");
            var setting = flight.Set(13, 13, actor: "Codex", source: WriteSource.Assistant);
            try
            {
                Until(() => entered.IsCompleted, stop);
                Click(stale);
                Assert.False(setting.IsCompleted);
            }
            finally { release(); }
            Until(() => setting.IsCompleted && Labels(window).Contains("Watch changed"), stop);
            setting.GetAwaiter().GetResult();
            Assert.Equal(13L, flight.Route.Watch.Current?.Destinations.Last());
            Assert.Equal([12L, 13], flight.Writes());
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PartialWaypointWriteShowsAcknowledgedPinsAndRequiresReconfirmation(bool restored) =>
        WithPinnedRoute((window, flight, stop) =>
        {
            flight.Handler.QueueResponse(HttpStatusCode.NoContent).QueueResponse(HttpStatusCode.Forbidden)
                .QueueResponse(restored ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden);
            Click(window, "Replace & watch");
            Until(() => flight.Writes().Length == 4 && !Labels(window).Contains("Setting destination…"), stop);
            var labels = Labels(window);
            Assert.Contains(labels, t => t?.Contains($"EVE acknowledged {flight.Writes()[1]}", StringComparison.Ordinal) == true);
            Assert.Contains(labels, t => t?.Contains(restored ? "Previous waypoints restored" : "Waypoints unconfirmed", StringComparison.Ordinal) == true);
            Assert.DoesNotContain("Replace waypoints", labels);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReplacedLoginCannotUseAnExistingWaypointConfirmation(bool refreshRoster) =>
        WithPinnedRoute((window, flight, stop) =>
        {
            var stale = Button(window, "Replace & watch");
            var before = Assert.Single(flight.Engine.Get<TokenStore>().Load());
            var replacement = before with { GrantId = Guid.NewGuid() };
            flight.Engine.Get<TokenStore>().Upsert(replacement);
            flight.Engine.Get<EveSsoService>().SeedAccessToken(replacement.CharacterId, "replacement", TimeSpan.FromHours(1));
            flight.Engine.Pilot.SetWho(replacement);
            flight.Engine.Pilot.SetOnline(true);
            flight.Engine.Pilot.MoveTo(11, 5);
            flight.Accept(2);
            if (refreshRoster)
            {
                var refresh = flight.Engine.Get<CharacterRoster>().RefreshAsync(true);
                Until(() => refresh.IsCompleted, stop);
                refresh.GetAwaiter().GetResult();
                window.Navigate("Route");
                Assert.DoesNotContain("Replace waypoints", Labels(window));
                Assert.True(Button(window, "Set destination & watch").IsEnabled);
            }
            else
            {
                Click(stale);
                Until(() => !Labels(window).Contains("Setting destination…"), stop);
            }
            Assert.Equal([12L], flight.Writes());
        });

    private static async Task WithPinnedRoute(Action<BoardWindow, RerouteTests.Flight, CancellationToken> verify)
    {
        using var flight = new RerouteTests.Flight(shortest: true);
        var engine = flight.Engine;
        engine.Get<BoardComputer>().UseDemoData();
        await engine.Get<CharacterRoster>().RefreshAsync(true);
        await flight.Set(12, 12);
        var pilot = Assert.Single(engine.Get<CharacterRoster>().Current!.Characters);
        await OnDesktop(() =>
        {
            var window = new BoardWindow(engine.Services, page: "Route");
            try
            {
                window.Show();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                window.OpenRoute("11", "14");
                // Stage a checked bypass whose pin sequence differs from the direct route.
                var draft = Assert.IsType<RouteDraft>(typeof(BoardWindow).GetField("_routeDraft",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window));
                var path = new List<long> { 11, 12, 15, 16, 14 };
                var option = new RouteService.Option(path, path.Select(id => new RouteService.Stop(id.ToString(), .5, true, Now)).ToList(), [], true);
                draft.Result = new(pilot.CharacterId, new(14, 14, "14"), option, option);
                window.Navigate("Route");
                Click(window, "Set destination & watch");
                verify(window, flight, stop.Token);
            }
            finally { if (window.IsVisible) { window.Stop(); window.Close(); } }
        });
    }

    [Fact]
    public async Task SwitchingPilotsDuringMissionLookupEnablesTheNewPilot()
    {
        using var handler = new RouteKills { Block = true };
        using var engine = new ReplayEngine(Now, new(), configure: b =>
        {
            b.Services.AddSingleton(sp => new MissionService(new MissionHttp(handler), null!,
                sp.GetRequiredService<SdeService>(), sp.GetRequiredService<CharacterDataService>(), sp));
        });
        var pilot = new StoredCharacter(1, "Alpha", "alpha", [], Now);
        var alt = new StoredCharacter(2, "Bravo", "bravo", [], Now);
        var store = engine.Get<TokenStore>();
        store.Upsert(pilot);
        store.Upsert(alt);
        var computer = engine.Get<BoardComputer>();
        computer.UseDemoData();
        computer.Settings.Freeze(new ComputerConfig { Character = pilot.Name });
        await engine.Get<CharacterRoster>().RefreshAsync(true);

        await OnDesktop(() =>
        {
            var window = new BoardWindow(engine.Services, page: "Mission");
            try
            {
                window.Show();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                Input(window, "Mission name").Text = "The Blockade";
                Until(() => Button(window, "Find").IsEnabled, stop.Token);
                Click(window, "Find");
                Until(() => handler.Started.Task.IsCompleted, stop.Token);
                Assert.False(Input(window, "Mission name").IsEffectivelyEnabled);

                computer.Settings.Freeze(new ComputerConfig { Character = alt.Name });
                window.Navigate("Mission");
                Until(() => handler.Cancelled.Task.IsCompleted, stop.Token);
                Dispatcher.UIThread.RunJobs();
                var draft = Assert.IsType<MissionDraft>(typeof(BoardWindow).GetField("_missionDraft",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window));
                Assert.Equal(alt.CharacterId, draft.PilotId);
                Assert.True(Input(window, "Mission name").IsEffectivelyEnabled);
            }
            finally { window.Stop(); window.Close(); }
        });
    }

    private sealed class MissionHttp(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task InWindowRerouteStopStaysAvailableAndCanRetryAfterSaveFails()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-desktop-stop-");
        try
        {
            using var flight = await RerouteTests.ReroutedFlight(folder.FullName);
            var board = flight.Engine.Get<BoardComputer>();
            board.UseDemoData();
            await flight.Engine.Get<CharacterRoster>().RefreshAsync(true);
            var routeId = flight.RouteId();
            var file = Assert.Single(folder.GetFiles("route-watch-*.json"));
            var failed = Directory.CreateDirectory(file.FullName + ".tmp");
            await OnDesktop(() =>
            {
                var window = new BoardWindow(flight.Engine.Services, page: "Route");
                try
                {
                    window.Show();
                    Click(window, "Stop");
                    Assert.Contains("Stop not saved. Retry.", Labels(window));
                    Assert.True(Button(window, "Stop").IsEnabled);
                    Assert.Equal(routeId, flight.View()?.Change?.StopRouteId);
                    Assert.Contains(Labels(window), label => label?.Contains("Auto reroute off", StringComparison.Ordinal) == true);

                    failed.Delete();
                    Click(window, "Stop");
                    Assert.DoesNotContain("Stop not saved. Retry.", Labels(window));
                    Assert.DoesNotContain(Visible<Button>(window), b => Equals(b.Content, "Stop"));
                    Assert.True(Button(window, "Stop watch").IsEnabled);
                    Assert.Null(flight.View()?.Change?.StopRouteId);
                    Assert.Equal(3, flight.Writes().Length);
                }
                finally { window.Stop(); window.Close(); }
            });
        }
        finally { folder.Delete(recursive: true); }
    }

    private static Task InSample(string sample, Action<BoardWindow, BoardComputer> verify, string page = "Route") =>
        OnDesktop(() =>
        {
            using var engine = new ReplayEngine(Now, new(), configure: b => b.AddWebUi());
            var board = engine.Get<BoardComputer>();
            board.UseDemoData();
            var window = new BoardWindow(engine.Services, sample, page);
            try { window.Show(); verify(window, board); }
            finally { window.Stop(); window.Close(); }
        });

    private static async Task WithLiveRoute(Action<BoardWindow, ReplayEngine, RouteKills, CancellationToken> verify)
    {
        using var kills = new RouteKills();
        using var http = new HttpClient(kills);
        using var engine = new ReplayEngine(Now, new(), configure: b =>
        {
            b.Services.Replace(ServiceDescriptor.Singleton(sp => new ZkillClient(http, sp.GetRequiredService<TimeProvider>())));
        });
        var pilot = new StoredCharacter(1, "Route Pilot", "replay", [], Now);
        engine.Get<TokenStore>().Upsert(pilot);
        engine.Pilot.SetWho(pilot);
        engine.Pilot.SetOnline(true);
        engine.Pilot.MoveTo(ReplayEngine.Tama, 5);
        engine.Get<BoardComputer>().UseDemoData();
        var roster = engine.Get<CharacterRoster>();
        await roster.RefreshAsync(true);
        Assert.Equal(pilot.CharacterId, Assert.Single(roster.Current!.Characters).CharacterId);

        await OnDesktop(() =>
        {
            var window = new BoardWindow(engine.Services, page: "Route");
            try
            {
                window.Show();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                verify(window, engine, kills, stop.Token);
            }
            finally { window.Stop(); window.Close(); }
        });
    }

    private static Task OnDesktop(Action work) => Task.Run(() =>
    {
        // The headless session joins its dispatcher thread when disposed.
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        session.Dispatch(work, CancellationToken.None).GetAwaiter().GetResult();
    });

    private static void OpenTestRoute(BoardWindow window)
        => window.OpenRoute("Tama", ReplayEngine.Kedama.ToString(), new(CheckOnOpen: true));

    private static void Until(Func<bool> ready, CancellationToken stop)
    {
        while (!ready())
        {
            stop.ThrowIfCancellationRequested();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    private static IEnumerable<T> Visible<T>(BoardWindow window) where T : Control
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
    }
    private static string?[] Labels(BoardWindow window) => Visible<TextBlock>(window).Select(label => label.Text).ToArray();
    private static Button Button(BoardWindow window, string name) => Assert.Single(Visible<Button>(window), b => Equals(b.Content, name));
    private static TextBox Input(BoardWindow window, string name) => Assert.Single(Visible<TextBox>(window), b => AutomationProperties.GetName(b) == name);
    private static CheckBox Toggle(BoardWindow window, string name) => Assert.Single(Visible<CheckBox>(window), b => Equals(b.Content, name));
    private static void Click(BoardWindow window, string name) => Click(Button(window, name));
    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
    }

    private sealed class RouteKills : HttpMessageHandler
    {
        internal volatile bool Block;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            if (Block)
            {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, stop); }
                finally { Cancelled.TrySetResult(); }
            }
            return new(HttpStatusCode.OK) { Content = new StringContent("[]") };
        }
    }
}
