using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Desktop;

[Collection("Avalonia desktop")]
public sealed class DesktopTradingTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 8, 19, 0, DateTimeKind.Utc);

    [Fact]
    public void NumericSortUsesEngineValuesEvenWhenDisplayedValuesAreEqualOrAbbreviated()
    {
        var (review, history) = TradingSample.Create("performance", Now);
        var original = review.Summary!.Performance;
        var report = original with
        {
            Items =
            [
                original.Items[0] with { Bought = 10, Sold = 2, Net = 1_004_000 },
                original.Items[1] with { Bought = 10, Sold = 100, Net = 1_003_000 },
                original.Items[2] with { Bought = 2, Sold = 40, Net = 900_000 }
            ]
        };
        var state = TradingPerformanceProjection.Build(report, review.Summary.ItemNames, history);

        Assert.Equal([3L, 1L, 2L], state.SortTrades(1, false).Select(r => r.Value.TypeId));
        var net = state.SortTrades(5, true);
        Assert.Equal(["1 M", "1 M", "900,000"], net.Select(r => r.Cells[5].Text));
        Assert.Equal([1L, 2L, 3L], net.Select(r => r.Value.TypeId));
        Assert.Equal([3L, 4L, 2L, 6L, 5L, 1L], state.SortClosed(3, false).Select(r => r.Value.TypeId));
    }

    [Fact]
    public void PerformanceKeepsCoverageAndUnknownValuesInTheLedger()
    {
        var (partial, closed) = TradingSample.Create("partial", Now);
        var (journal, _) = TradingSample.Create("journal", Now);
        var report = partial.Summary!.Performance;
        var state = TradingPerformanceProjection.Build(report, partial.Summary.ItemNames, closed);
        Assert.Equal("Unallocated fees  1.82 M", state.Unallocated);
        Assert.Contains("19,320", state.MissingBasis);
        Assert.Equal("Unmatched lot", state.Trades.Single(r => r.Value.TypeId == 2).Cells[3].Detail);
        Assert.All(state.Trades, r => Assert.Equal("—", r.Cells[5].Text));
        Assert.Equal("Missing fills", TradingPerformanceProjection.Build(report with { FillsCovered = false }, null, null).LedgerState);
        var missingJournal = TradingPerformanceProjection.Build(journal.Summary!.Performance, journal.Summary.ItemNames, null);
        Assert.Equal("Missing journal", missingJournal.LedgerState);
        Assert.All(missingJournal.Trades, r => Assert.Equal("—", r.Cells[4].Text));
        Assert.Equal(6, state.Closed.Length);
    }

    [Theory]
    [InlineData("trading-add-basis", "Vexor", "4", "6,800,000", false)]
    [InlineData("trading-sale-basis", "Mexallon", "19,320", "91.25", true)]
    public Task LotBasisEditorUsesTheOrderOrSaleGap(string sample, string item, string units, string price, bool sale)
        => OnBoard(sample, (window, _) =>
        {
            Assert.Contains(item, Labels(window));
            Assert.Equal(sale, Labels(window).Any(t => t.StartsWith("Sold · ", StringComparison.Ordinal)));
            Assert.Equal(units, Input(window, "Units").Text);
            Assert.Equal(price, Input(window, "ISK per unit").Text);
            var source = Picker(window, "Lot source");
            Assert.Equal("Transfer", source.SelectedItem);
            Assert.True(Button(window, "Save basis").IsEnabled);
            Input(window, "Units").Text = "0";
            Assert.False(Button(window, "Save basis").IsEnabled);
            Click(Button(window, "Back"));
            Assert.Contains("Trading", Labels(window));
        });

    [Fact]
    public void LotBasisInputRequiresAPositiveCoveredQuantityAndAnExplicitSource()
    {
        var gap = TradingSample.Create("partial", Now).Review.Summary!.Performance.BasisGaps.Single();
        Assert.Null(LotBasisInput.Read(gap, "19321", "91.25", TradingLotSource.Transfer));
        Assert.Null(LotBasisInput.Read(gap, "19320", "-1", TradingLotSource.Transfer));
        Assert.Null(LotBasisInput.Read(gap, "19320", "0", null));
        Assert.Equal(new LotBasisInput(19320, 0, TradingLotSource.Manufactured),
            LotBasisInput.Read(gap, "19320", "0", TradingLotSource.Manufactured));
    }

    [Fact]
    public async Task RefreshKeepsPerformanceSelectionAndScrollAfterNumericSorting()
    {
        await OnBoard("trading-performance-scroll", (window, _) =>
        {
            var list = Visible<WholeRowListBox>(window).Single();
            var header = Visible<Button>(window).Single(b => b.Content is TextBlock { Text: "Bought / sold" });
            Click(header);
            var selected = list.Items.OfType<TradePerformanceRow>().Last();
            Assert.Equal(188_000L, selected.Value.Bought);
            list.SelectedItem = selected;
            list.ScrollIntoView(selected);
            window.UpdateLayout();
            var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().Single();
            var offset = scroll.Offset;
            Assert.True(offset.Y > 0);
            Click(Button(window, "Refresh"));
            Assert.Equal(selected.Value.TypeId, Assert.IsType<TradePerformanceRow>(list.SelectedItem).Value.TypeId);
            Assert.Equal(offset, scroll.Offset);
        }, 868, 512);
    }

    [Fact]
    public Task SelectingTheTradingRailAgainKeepsPilotTabAndPeriod() => OnBoard("trading-orders", (window, _) =>
    {
        Picker(window, "Trading character").SelectedItem = "Demo Trader";
        Click(Button(window, "Performance"));
        Click(Button(window, "30 d"));
        var period = Button(window, "30 d");
        Assert.Equal("Demo Trader", Picker(window, "Trading character").SelectedItem);
        Assert.Equal(BoardControls.Selected, period.Background);
        Click(Assert.Single(Visible<Button>(window), b => AutomationProperties.GetName(b)?.StartsWith("Trading, selected", StringComparison.Ordinal) == true));
        window.UpdateLayout();
        Assert.Equal("Demo Trader", Picker(window, "Trading character").SelectedItem);
        Assert.Equal(BoardControls.Selected, Button(window, "30 d").Background);
    });

    [Fact]
    public async Task OrderRecommendationExpiresOnTheFirstTickAfterBookExpiry()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            using var replay = new ReplayEngine(Now, new());
            replay.Get<TokenStore>().Upsert(new StoredCharacter(1, "Pilot", "test", [TradingOrderService.OrdersScope], Now));
            await replay.Get<CharacterRoster>().RefreshAsync(true);
            var window = new Window();
            var trading = new TradingPage(new BoardData(replay.Services, null), _ => { },
                window, _ => { }, _ => { }, CancellationToken.None);
            trading.Refresh();
            var review = TradingSample.Create("review", Now).Review;
            SetOrderReview(trading, review with { Orders = review.Orders.Select(row => row with
            {
                BookUntil = Now.AddSeconds(5)
            }).ToArray() });
            trading.Refresh();
            window.Content = trading.View;
            try
            {
                window.Show();
                Assert.True(CopyPrice().IsEnabled);
                replay.Time.Advance(TimeSpan.FromSeconds(6));
                trading.Refresh();
                Assert.False(CopyPrice().IsEnabled);
            }
            finally { trading.Dispose(); window.Close(); }
            return true;

            Button CopyPrice()
            {
                window.UpdateLayout();
                return Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Copy price"));
            }
        }, CancellationToken.None);
    }

    private static void SetOrderReview(TradingPage page, TradingReview review)
        => typeof(TradingPage).GetField("_review",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(page, review);

    [Fact]
    public Task PilotSwitchInvalidatesPreviousHaulQuoteAndRebuildsVisibleInputs() => OnBoard("trading-haul-plan", (window, _) =>
    {
        HaulTrip? handedOff = null;
        window.HaulRouteRequested += trip => handedOff = trip;
        Assert.Equal("Shortlist · 4 books", Labels(window).Single(t => t.StartsWith("Shortlist", StringComparison.Ordinal)));
        Assert.True(Button(window, "Check route").IsEnabled);
        Click(Button(window, "Check route"));
        var previous = Assert.IsType<HaulTrip>(handedOff);
        Assert.Equal(1, previous.PilotId);
        Assert.Equal(2860, previous.Quote.Units);
        Assert.Equal((TradeHubs.All[0], TradeHubs.All[1]), (previous.Origin, previous.Destination));
        Click(Button(window, "‹ Haul"));
        Click(Button(window, "Review route"));
        Assert.Equal(previous.Quote, handedOff!.Quote);
        Assert.NotNull(handedOff.SavedPlan);

        Click(Button(window, "‹ Haul"));
        var pilot = Picker(window, "Trading character");
        pilot.SelectedItem = "Demo Trader";
        window.UpdateLayout();
        Assert.False(Button(window, "Check route").IsEnabled);
        Assert.DoesNotContain(Visible<ComboBox>(window), p => AutomationProperties.GetName(p) == "Saved haul plans");
        Assert.Contains("No quotes", Labels(window));
        Assert.Equal("0", Input(window, "Freight ISK").Text);
        Assert.False(previous.CanCheckRoute(2, Now));
        Assert.False(previous.CanCheckRoute(null, Now));
    });

    [Fact]
    public Task HaulRouteActionsRequireFollowingTheQuotePilot() => OnBoard("trading-haul", (window, replay) =>
    {
        Click(Button(window, "Check route"));
        Assert.Contains("Executable depth · 2,865 buy / 2,860 sell    ·    Sales tax · Demo Pilot", Labels(window));
        Assert.True(Button(window, "Watch only").IsEnabled);
        Assert.True(Button(window, "Set destination & watch").IsEnabled);

        var computer = replay.Get<BoardComputer>();
        computer.Settings.Freeze(new ComputerConfig { Character = "Demo Trader" });
        window.Navigate("Route");
        Assert.Contains("Follow Demo Pilot", Labels(window));
        Assert.False(Button(window, "Watch only").IsEnabled);
        Assert.False(Button(window, "Set destination & watch").IsEnabled);

        computer.Settings.Freeze(new ComputerConfig { Character = "Demo Pilot" });
        window.Navigate("Route");
        Assert.True(Button(window, "Watch only").IsEnabled);
        Assert.True(Button(window, "Set destination & watch").IsEnabled);
    });

    [Fact]
    public Task ReturningFromHaulKeepsTheQuoteBoundToTheTaxPilot() => OnBoard("trading-haul", (window, replay) =>
    {
        var list = Assert.Single(Visible<WholeRowListBox>(window));
        list.SelectedIndex = 1;
        var trips = new List<HaulTrip>();
        window.HaulRouteRequested += trips.Add;
        Click(Button(window, "Check route"));
        Assert.Equal("Hobgoblin II", Assert.Single(trips).Quote.Item);
        Click(Button(window, "‹ Haul"));
        Assert.Equal(1, Assert.Single(Visible<WholeRowListBox>(window)).SelectedIndex);
        Click(Button(window, "Check route"));
        Assert.Equal(2, trips.Count);
        Assert.Same(trips[0].Quote, trips[1].Quote);
        Assert.Equal(1, trips[1].PilotId);

        replay.Get<BoardComputer>().Settings.Freeze(new ComputerConfig { Character = "Demo Trader" });
        Click(Button(window, "‹ Haul"));
        Assert.Equal("Demo Trader", Picker(window, "Trading character").SelectedItem);
        Assert.Contains("No quotes", Labels(window));
        Assert.False(Button(window, "Check route").IsEnabled);
    });

    [Fact]
    public Task HaulQuoteCanExpireOnRouteAndStaysExpiredOnReturn() => OnBoard("trading-haul", (window, replay) =>
    {
        Click(Button(window, "Check route"));
        Assert.Contains("99.81 M ISK", Labels(window));
        replay.Time.Advance(TimeSpan.FromMinutes(4));
        window.Navigate("Route");
        Assert.Contains("Quote stale", Labels(window));
        Assert.DoesNotContain("99.81 M ISK", Labels(window));
        Click(Button(window, "‹ Haul"));
        Assert.False(Button(window, "Check route").IsEnabled);
        Assert.Equal(0, Assert.Single(Visible<WholeRowListBox>(window)).SelectedIndex);
    });

    [Fact]
    public Task HaulRouteComparesPathsAndShowsTheWatchGoingOffRoute() => OnBoard("trading-haul", (window, _) =>
    {
        Click(Button(window, "Check route"));
        Assert.Contains("34 jumps", Labels(window));
        Click(Button(window, "Shortest"));
        Assert.Contains("Ahbazon / Hykkota gate", Labels(window));
        Assert.Contains("+12 jumps", Labels(window));
        Click(Button(window, "Safer"));
        Assert.DoesNotContain("Ahbazon / Hykkota gate", Labels(window));

        Click(Button(window, "Watch only"));
        Assert.Contains("34 jumps · Watch only", Labels(window));
        Assert.Contains("Perimeter", Labels(window));
        Assert.True(Button(window, "Stop watch").IsEnabled);
        Assert.DoesNotContain(Visible<Button>(window), b => Equals(b.Content, "Check"));
        window.DeviateHaulWatchSample();
        Assert.Contains("Watch only · Off route", Labels(window));
        Assert.True(Button(window, "Check").IsEnabled);
        Assert.DoesNotContain("Perimeter", Labels(window));

        Click(Visible<Button>(window).Single(b => AutomationProperties.GetName(b) == "Route, selected"));
        Assert.NotNull(Input(window, "Origin"));
    });

    [Fact]
    public async Task LiveHaulQuoteValidatesTheVisibleFormAfterAPilotChange()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            var now = DateTime.UtcNow;
            var (esi, http) = TestEsiClientFactory.Create();
            using var replies = http;
            for (var i = 0; i < 30; i++) http.Queue404();
            var followed = new StoredCharacter(42, "Pilot", "refresh", [TradingOrderService.OrdersScope], now);
            var alt = followed with { CharacterId = 43, Name = "Trading Alt", GrantId = Guid.NewGuid() };
            using var replay = new ReplayEngine(now, new ComputerConfig { Character = followed.Name, TradingAlts = [alt.CharacterId] }, esi,
                configure: builder =>
                {
                    builder.AddWebUi();
                    builder.Services.AddSingleton(new SsoOptions { ClientId = "haul-test", TokenFile = builder.Configuration["EveSso:TokenFile"] });
                });
            foreach (var owner in new[] { followed, alt })
            {
                replay.Get<TokenStore>().Upsert(owner);
                replay.Get<EveSsoService>().SeedAccessToken(owner.CharacterId, "test", TimeSpan.FromMinutes(20));
            }
            await replay.Get<CharacterRoster>().RefreshAsync(true);
            var window = new BoardWindow(replay.Services, page: "Trading");
            try
            {
                window.Show();
                Click(Button(window, "Opportunities"));
                Click(Button(window, "Haul"));
                Input(window, "Budget ISK").Text = "50";
                Picker(window, "Trading character").SelectedItem = alt.Name;
                Assert.NotEqual("50", Input(window, "Budget ISK").Text);

                Input(window, "Budget ISK").Text = "0";
                await QuoteShows("Enter budget");
                Input(window, "Budget ISK").Text = "1000";
                Input(window, "Cargo m³").Text = "0";
                await QuoteShows("Enter cargo");
                Input(window, "Cargo m³").Text = "100";
                Input(window, "Freight ISK").Text = "-1";
                await QuoteShows("Enter freight");
            }
            finally { window.Stop(); window.Close(); }

            async Task QuoteShows(string expected)
            {
                Click(Button(window, "Quote"));
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!Labels(window).Contains(expected))
                    await Task.Delay(15, deadline.Token);
                Assert.True(Button(window, "Quote").IsEffectivelyEnabled);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void HaulPlanPrefersExactQuoteAndScopesFallbackToPilotRouteItemAndQuantity()
    {
        var load = new HaulBoardRoute("jita", "amarr", 34, 200);
        var exact = Plan(2, load, Now.AddMinutes(-3));
        var refreshed = Plan(2, load, Now);
        BoardResultView[] plans = [Plan(1, load, Now), Plan(2, load with { To = "rens" }, Now),
            Plan(2, load with { TypeId = 99 }, Now), refreshed, exact];
        Assert.Equal(Now.AddMinutes(-3), load.QuotedAt(exact.Result.Draft.ObjectRef));
        Assert.Same(exact, SavedHaulProjection.Match(plans, 2, load, exact.Result.Draft.ObjectRef));
        Assert.Same(refreshed, SavedHaulProjection.Match(plans, 2, load, "new-quote"));
        Assert.Null(SavedHaulProjection.Match(plans, 3, load, exact.Result.Draft.ObjectRef));
        Assert.Null(SavedHaulProjection.Match(plans, 2, load with { Units = 20 }, "new-quote"));
    }

    [Fact]
    public void SavedPlansAreNewestFirstAndHubDefaultsFollowTheTaxPilot()
    {
        const long id = 90000001;
        var load = new HaulBoardRoute("amarr", "jita", 97545, 294);
        var old = Plan(id, load, Now.AddMinutes(-1));
        var recent = Plan(id, load, Now);
        Assert.Equal([recent, old], SavedHaulProjection.ForPilot([old, Plan(5, load, Now), recent], id));
        Assert.Empty(SavedHaulProjection.ForPilot([old, recent], 5));

        var map = new EveBoardComputer.Sde.SdeLite();
        map.Systems[30002187] = new("Amarr", 1, 10000043, 0);
        var docked = PilotFix.Unknown with { Who = new(id, "Demo Pilot", "refresh", [], Now), SystemId = 30002187, Sde = map, Docked = true };
        Assert.Equal((1, 0), HaulTrip.DefaultHubs(docked, id));
        Assert.Equal((0, 1), HaulTrip.DefaultHubs(docked, 5));
        Assert.Equal((1, 0), HaulTrip.DefaultHubs(docked, 5, new() { StationId = 60008494 }));
    }

    [Theory]
    [InlineData("trading-haul-saved-only", "Stale")]
    [InlineData("trading-haul-below-floor", "Below your floor")]
    public Task SavedPlansShowStateAndSendTheirOwnLoadToRoute(string sample, string state) => OnBoard(sample, (window, _) =>
    {
        HaulTrip? requested = null;
        window.HaulRouteRequested += trip => requested = trip;
        Assert.Contains("Plans", Labels(window));
        Assert.Contains(state, Labels(window));
        Assert.Contains(Labels(window), t => t.StartsWith("Quote ", StringComparison.Ordinal));
        Assert.True(Button(window, "Refresh quote").IsEnabled);
        Assert.DoesNotContain(Labels(window), t => t.StartsWith("Buy the quoted load", StringComparison.Ordinal));
        if (state == "Stale")
        {
            Assert.Contains("No quotes", Labels(window));
            Assert.Contains("Amarr → Jita · 294", Assert.IsType<string>(Picker(window, "Saved haul plans").SelectedItem));
            Assert.Equal("Amarr", Picker(window, "Origin").SelectedItem);
        }
        Click(Button(window, "Review route"));
        var handoff = Assert.IsType<HaulTrip>(requested);
        Assert.Equal(state, handoff.PlanStatus);
        Assert.False(handoff.Fresh(Now));
        Assert.NotNull(handoff.SavedPlan?.HaulRoute);
        Assert.Equal(handoff.SavedPlan!.ObjectRef, handoff.Quote.QuoteId);
        Assert.Equal(handoff.SavedPlan.PilotId, handoff.PilotId);
        Assert.Contains(state, Labels(window));
        Assert.Contains(handoff.Quote.Item, Labels(window));
        Assert.Contains($"{handoff.Origin.Name}  →  {handoff.Destination.Name}", Labels(window));
        Assert.Contains(Labels(window), t => t.StartsWith("Saved quote · ", StringComparison.Ordinal));
        Assert.Contains(handoff.SavedPlan.Conclusion, Labels(window));
        Assert.True(Button(window, "Watch only").IsEnabled);
    });

    [Fact]
    public void StaleBooksHidePricesAndDisableHaulButKeepContractIdentityUntilExpiry()
    {
        var owner = BoardSample.Pilots(Now)[0];
        var quote = TradingOpportunitySample.Hauls(Now)[0];
        var haul = TradingOpportunityProjection.Haul(quote, TradeHubs.All[0], TradeHubs.All[1], owner);
        var staleAt = Now.AddMinutes(3);
        Assert.True(haul.Trip!.CanCheckRoute(owner.CharacterId, Now));
        Assert.False(haul.Trip.CanCheckRoute(owner.CharacterId, staleAt));
        Assert.All(haul.Cells(staleAt).Skip(1), c => Assert.Equal("—", c.Text));
        Assert.StartsWith("Stale", haul.Cells(staleAt)[0].Secondary);
        var match = TradingOpportunitySample.Match(Now);
        var contract = Assert.Single(TradingOpportunityProjection.Match(match, Now).Rows);
        Assert.True(contract.CanOpenContract(match.PilotId, Now));
        Assert.False(contract.CanOpenContract(null, Now));
        Assert.Equal("Imperial Navy Heat Sink", contract.Cells(staleAt)[0].Text);
        Assert.False(contract.CanOpenContract(match.PilotId, match.Expires));
        Assert.StartsWith("Expired", contract.Cells(match.Expires)[5].Secondary);
    }

    [Fact]
    public Task ContractMatchUsesTheMatchedPilotAndExposesASingleOpenAction() => OnBoard("trading-contract-match", (window, _) =>
    {
        Assert.Equal("Demo Trader", Picker(window, "Trading character").SelectedItem);
        Assert.Contains("Imperial Navy Heat Sink", Labels(window));
        Assert.True(Button(window, "Open contract in EVE").IsEnabled);
        Click(Button(window, "Open contract in EVE"));
        Assert.DoesNotContain(Visible<Button>(window), b => b.Content is string s && s.StartsWith("Confirm open", StringComparison.Ordinal));
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChangingTradingSelectionCancelsThePendingEveOpen(bool contract, bool change)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var now = DateTime.UtcNow;
            var (esi, requests) = TestEsiClientFactory.Create();
            using var replies = requests;
            var owner = new StoredCharacter(42, "Pilot", "refresh", [TradingOrderService.OrdersScope, ActionTools.OpenWindowScope], now);
            var alt = new StoredCharacter(43, "Alt", "alt-refresh", [TradingOrderService.OrdersScope], now);
            var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var tokenHandler = new MockHttpMessageHandler();
            using var tokenHttp = new HttpClient(tokenHandler);
            static string Encode(string value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var claims = System.Text.Json.JsonSerializer.Serialize(new
            {
                iss = "login.eveonline.com", aud = "test", sub = "CHARACTER:EVE:42", name = owner.Name, scp = owner.Scopes
            });
            tokenHandler.QueueJsonResponse(new
            {
                access_token = $"{Encode("{\"alg\":\"RS256\"}")}.{Encode(claims)}.sig",
                refresh_token = "rotated", expires_in = 1200
            });
            tokenHandler.BeforeResponse = async (_, ct) =>
            {
                refreshStarted.TrySetResult();
                await releaseRefresh.Task.WaitAsync(ct);
            };
            using var replay = new ReplayEngine(now, new ComputerConfig { Character = owner.Name, TradingAlts = [43] }, esi,
                configure: b =>
                {
                    b.Services.AddSingleton(new SsoOptions { ClientId = "test", TokenFile = b.Configuration["EveSso:TokenFile"] });
                    b.Services.AddSingleton(sp => new EveSsoService(sp.GetRequiredService<SsoOptions>(),
                        sp.GetRequiredService<TokenStore>(), tokenHttp, NullLogger<EveSsoService>.Instance));
                });
            replay.Get<TokenStore>().Upsert(owner);
            replay.Get<TokenStore>().Upsert(alt);
            replay.Get<EveSsoService>().SeedAccessToken(owner.CharacterId, "test", TimeSpan.FromMinutes(20));
            await replay.Get<CharacterRoster>().RefreshAsync(true);
            var sample = TradingSample.Create("review", now).Review;
            var review = sample with { Orders = sample.Orders.Select(row => row with { PilotId = owner.CharacterId }).ToArray() };
            var window = new Window();
            var commands = new List<Task>();
            string? feedback = null;
            using var stop = new CancellationTokenSource();
            var match = contract ? TradingOpportunitySample.Match(now) with { PilotId = owner.CharacterId } : null;
            bool armed = false;
            var trading = new TradingPage(new BoardData(replay.Services, null), run => { if (armed) commands.Add(run()); },
                window, text => feedback = text, _ => { }, stop.Token, order: contract ? null : (owner.CharacterId, review.Orders[0].OrderId),
                contract: match);
            if (match is not null)
            {
                const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var opportunities = typeof(TradingPage).GetField("_opportunities", hidden)!.GetValue(trading)!;
                var state = opportunities.GetType().GetProperty("State", hidden)!.GetValue(opportunities)!;
                var first = TradingOpportunityProjection.Match(match, now);
                var other = TradingOpportunityProjection.Match(match with { ContractId = match.ContractId + 1 }, now);
                state.GetType().GetField("Result", hidden)!.SetValue(state, new OpportunityResult([.. first.Rows, .. other.Rows]));
                opportunities.GetType().GetMethod("ShowRows", hidden)!.Invoke(opportunities, null);
            }
            else
            {
                trading.Refresh();
                SetOrderReview(trading, review);
                trading.Refresh();
            }
            requests.QueueResponse(System.Net.HttpStatusCode.NoContent);
            window.Content = trading.View;
            try
            {
                window.Show();
                replay.Get<EveSsoService>().SeedAccessToken(owner.CharacterId, "expired", TimeSpan.Zero);
                var title = contract ? "Open contract in EVE" : "Open market in EVE";
                var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, title));
                Assert.True(button.IsEnabled);
                armed = true;
                Click(button);
                await refreshStarted.Task.WaitAsync(deadline.Token);
                var opening = Assert.Single(commands);
                if (change && contract)
                {
                    var rows = Assert.Single(window.GetVisualDescendants().OfType<WholeRowListBox>());
                    Assert.Equal(0, rows.SelectedIndex);
                    rows.SelectedIndex = 1;
                    Assert.Equal(1, rows.SelectedIndex);
                }
                else if (change)
                {
                    var picker = window.GetVisualDescendants().OfType<ComboBox>()
                        .Single(b => AutomationProperties.GetName(b) == "Trading character");
                    Assert.Contains(alt.Name, picker.Items);
                    picker.SelectedItem = alt.Name;
                    Assert.Equal(alt.Name, picker.SelectedItem);
                }
                releaseRefresh.TrySetResult();
                await opening.WaitAsync(deadline.Token);
                if (change)
                    Assert.DoesNotContain(requests.Requests, request => request.Method == HttpMethod.Post);
                else
                    Assert.True(requests.Requests.Any(r => r.Method == HttpMethod.Post),
                        $"{feedback} · {string.Join(" / ", window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text))}");
            }
            finally
            {
                releaseRefresh.TrySetResult();
                stop.Cancel();
                trading.Dispose();
                window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LiveContractOpenSendsOneRequestAndShowsTheEsiErrorInline()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            var now = DateTime.UtcNow;
            var (esi, http) = TestEsiClientFactory.Create();
            using var replies = http;
            for (var i = 0; i < 30; i++) http.Queue404();
            var owner = new StoredCharacter(42, "Pilot", "refresh", [TradingOrderService.OrdersScope, ActionTools.OpenWindowScope], now);
            using var replay = new ReplayEngine(now, new ComputerConfig { Character = owner.Name }, esi,
                configure: builder =>
                {
                    builder.AddWebUi();
                    builder.Services.AddSingleton(new SsoOptions { ClientId = "contract-test", TokenFile = builder.Configuration["EveSso:TokenFile"] });
                    builder.Services.AddSingleton(new SdeService(new() { Path = builder.Configuration["Sde:Path"] },
                        NullLogger<SdeService>.Instance));
                });
            replay.Get<TokenStore>().Upsert(owner);
            replay.Get<EveSsoService>().SeedAccessToken(owner.CharacterId, "test", TimeSpan.FromMinutes(20));
            await replay.Get<CharacterRoster>().RefreshAsync(true);
            var window = new BoardWindow(replay.Services, page: "Trading");
            try
            {
                window.Show();
                var match = TradingOpportunitySample.Match(now) with { PilotId = owner.CharacterId };
                window.OpenTradingContract(match);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!Button(window, "Open contract in EVE").IsEffectivelyEnabled)
                    await Task.Delay(15, deadline.Token);
                Click(Button(window, "Open contract in EVE"));
                while (!Labels(window).Contains("Contract unavailable"))
                    await Task.Delay(15, deadline.Token);
                var request = Assert.Single(http.Requests, r => r.Method == HttpMethod.Post);
                Assert.Contains($"/ui/openwindow/contract?contract_id={match.ContractId}", request.RequestUri!.PathAndQuery);
                Assert.True(Button(window, "Open contract in EVE").IsEffectivelyEnabled);
            }
            finally { window.Stop(); window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("trading-orders", "Station", "Large Skill Injector", "Undercut")]
    [InlineData("trading-unchecked", "Station", "Scourge Heavy Missile", "Unchecked")]
    [InlineData("trading-ownership", "Station", "Scourge Heavy Missile", "Ownership unknown")]
    [InlineData("trading-all", "Station / pilot", "Nanite Repair Paste", "Outbid")]
    public Task OrdersKeepPilotContextAndUnknownCoverage(string sample, string station, string item, string status)
        => OnBoard(sample, (window, _) =>
        {
            Assert.Contains(station, Labels(window));
            var order = Assert.IsType<OrderProjection>(Visible<WholeRowListBox>(window).Single().SelectedItem);
            Assert.Equal(item, order.Order.Item);
            Assert.Equal(status, order.Cells[2].Top);
            if (status is "Unchecked" or "Ownership unknown")
                Assert.Equal("", order.Cells[5].Top);
            if (status == "Unchecked") Assert.Equal("28 · 4/day", order.Facts[1]);
            if (status == "Ownership unknown") Assert.Equal("—", order.Facts[1]);
            if (station == "Station") Assert.Null(order.Cells[1].Bottom);
            else Assert.Equal("Demo Trader", order.Cells[1].Bottom);
        });

    [Fact]
    public Task SignedOutTradingUsesConnectEveAndLeavesWalletBlank() => OnBoard("trading-signed-out", (window, _) =>
    {
        Assert.True(Button(window, "Connect EVE").IsEnabled);
        Assert.DoesNotContain("4.28 B", Labels(window));
    });

    [Theory]
    [InlineData(false, "All trading characters", "Large Skill Injector")]
    [InlineData(true, "Demo Trader", "Nanite Repair Paste")]
    public Task ShipOrderDrillDownOpensTheRightPilotAndOrder(bool single, string pilot, string item)
        => OnBoard(single ? "ship-single-order" : "ship-quiet", (window, _) =>
        {
            Click(Visible<Button>(window).Single(b => AutomationProperties.GetName(b) == "Orders"));
            window.UpdateLayout();
            Assert.Equal(pilot, Picker(window, "Trading character").SelectedItem);
            Assert.Equal(item, Assert.IsType<OrderProjection>(Visible<WholeRowListBox>(window).Single().SelectedItem).Order.Item);
        }, page: "Ship");

    [Fact]
    public Task OrderDrillDownLocatesTheRequestedPilotAndOrder() => OnBoard("ship-quiet", (window, _) =>
    {
        window.OpenTradingOrder(2, 6);
        window.UpdateLayout();
        Assert.Equal("Demo Trader", Picker(window, "Trading character").SelectedItem);
        var selected = Assert.IsType<OrderProjection>(Visible<WholeRowListBox>(window).Single().SelectedItem);
        Assert.Equal((2L, 6L), selected.Key);
    }, page: "Ship");

    [Fact]
    public Task MissingLinkedOrderLeavesOtherOrdersUnselected() => OnBoard("ship-quiet", (window, _) =>
    {
        window.OpenTradingOrder(2, 777);
        window.UpdateLayout();
        Assert.Equal("Demo Trader", Picker(window, "Trading character").SelectedItem);
        var orders = Visible<WholeRowListBox>(window).Single();
        Assert.NotEmpty(orders.Items);
        Assert.Null(orders.SelectedItem);
        Assert.Contains("Order unavailable", Labels(window));
        Assert.DoesNotContain(Visible<Button>(window), b => Equals(b.Content, "Open market in EVE"));
    }, page: "Ship");

    [Theory]
    [InlineData("scans-ask", "Scans", "Copy question about these scans", "Explain what changed", true)]
    [InlineData("fights-ask", "Fights", "Copy question for a debrief", "action=fight_share", true)]
    [InlineData("trading-orders-ask", "Trading", "Copy question about relisting", "EVE order 1 for pilot 1", false)]
    [InlineData("trading-haul-plan", "Trading", "Copy question about this haul", "Plan the haul for pilot 1", false)]
    public Task QuestionActionsCopyAndPreviewAcrossPages(string sample, string page, string name, string expected, bool previewMenu)
        => OnBoard(sample, async (window, _) =>
        {
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("before");
            var button = Visible<Button>(window).Single(b => AutomationProperties.GetName(b) == name);
            Click(button);
            Assert.Contains(expected, await clipboard.TryGetTextAsync());
            var options = Visible<Button>(window).Single(b => AutomationProperties.GetName(b) == "Question options");
            Click(options);
            if (previewMenu)
            {
                var menu = Assert.IsType<ContextMenu>(options.ContextMenu);
                Assert.True(menu.IsOpen);
                var preview = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
                Assert.Equal("Preview question", preview.Header);
                preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
            }
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            try
            {
                Assert.Equal("Question", dialog.Title);
                Assert.Contains(expected, dialog.GetVisualDescendants().OfType<TextBox>().Single().Text);
            }
            finally { dialog.Close(); }
        }, page: page);

    [Fact]
    public Task TradingUsesTheShellColumnAtDefaultAndWideSizes() => OnBoard("trading-all", (window, _) =>
    {
        foreach (var width in new[] { 888, 1044 })
        {
            window.Width = width;
            window.UpdateLayout();
            var table = Visible<WholeRowListBox>(window).Single();
            Assert.Equal(BoardControls.PageWidth, table.Bounds.Width);
            var review = Visible<Button>(window).Single(b => AutomationProperties.GetName(b) == "Trading, selected, 2 to review");
            Assert.NotNull(review);
        }
    });

    private static BoardResultView Plan(long pilotId, HaulBoardRoute load, DateTime at) =>
        new(new(Guid.NewGuid(), "Codex", at, new(AssistantBoard.HaulPlan, pilotId, load.QuoteId(at, at),
            "Plan", ["quote"], at, "quote", HaulRoute: load)), "current");

    private static T[] Visible<T>(BoardWindow window) where T : Control
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible).ToArray();
    }
    private static string[] Labels(BoardWindow window) => Visible<TextBlock>(window).Select(t => t.Text ?? "").ToArray();
    private static Button Button(BoardWindow window, string label) => Visible<Button>(window).Single(b => Equals(b.Content, label));
    [Fact]
    public Task OrderReceiptFollowsTheSelection() => OnBoard("trading-order-receipt", (window, _) =>
    {
        const string receipt = "Demo order · Reviewed by Codex";
        Assert.Contains(receipt, Labels(window));
        var orders = Visible<WholeRowListBox>(window).Single();
        orders.SelectedIndex = 1;
        Assert.DoesNotContain(receipt, Labels(window));
    });

    private static ComboBox Picker(BoardWindow window, string label) => Visible<ComboBox>(window).Single(c => AutomationProperties.GetName(c) == label);
    private static TextBox Input(BoardWindow window, string label) => Visible<TextBox>(window).Single(c => AutomationProperties.GetName(c) == label);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));

    private static Task OnBoard(string sample, Action<BoardWindow, ReplayEngine> test, int width = 888, int height = 608,
        string page = "Trading") =>
        OnBoard(sample, (window, replay) => { test(window, replay); return Task.CompletedTask; }, width, height, page);

    private static async Task OnBoard(string sample, Func<BoardWindow, ReplayEngine, Task> test, int width = 888, int height = 608,
        string page = "Trading")
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            using var replay = new ReplayEngine(Now, new());
            replay.Get<BoardComputer>().UseDemoData();
            var window = new BoardWindow(replay.Services, sample, page) { Width = width, Height = height };
            try
            {
                window.Show();
                window.UpdateLayout();
                await test(window, replay);
            }
            finally { window.Stop(); window.Close(); }
            return true;
        }, CancellationToken.None);
    }
}
