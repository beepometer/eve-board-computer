using Avalonia;
using System.Globalization;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using EveBoardComputer.Computer;
using EveBoardComputer.Auth;
using Microsoft.Extensions.DependencyInjection;
using EveBoardComputer.Desktop;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.Desktop;

[Collection("Avalonia desktop")]
public sealed class FlightBoardTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 8, 19, 0, DateTimeKind.Utc);
    private const string Probe = "ABC-123\tCosmic Signature\tWormhole\tUnstable Wormhole\t100.0%\t4.32 AU";

    [Theory]
    [InlineData("Test Pilot\r\nSome Pilot\r\nA'kira Ten-Sho\r\nX.Y. Zed", "Local")]
    [InlineData("11176\tCrow\tCrow\t1,234 km\n12011\tVagabond\tVagabond\t4.2 AU\n29984\tTengu\tTengu\t-", "DScan")]
    [InlineData(Probe + "\nDEF-456\tCosmic Signature\t\t\t0.0%\t12.1 AU", "Probe")]
    [InlineData("[Confessor, T2 Pulse]\nSmall Focused Pulse Laser II", "None")]
    [InlineData("just one name", "None")]
    [InlineData("100\tStiletto\tStiletto\t... AU", "None")]
    [InlineData("100\tStiletto\tStiletto\t1.2 AU\nAn unrelated line", "None")]
    [InlineData("Not a probe\tCosmic Signature\tWormhole\tWormhole\t100%\t4 AU", "None")]
    [InlineData("Some sentence with punctuation, like this! And more?\nAnother line here, also long enough to be prose.", "None")]
    [InlineData("https://zkillboard.com/kill/1/\nhttps://zkillboard.com/kill/2/", "None")]
    [InlineData("", "None")]
    public void ExplicitClipboardAnalysisRecognizesOnlyEveCopies(string text, string expected)
        => Assert.Equal(expected, ScanAnalyzer.Classify(text).ToString());

    [Fact]
    public void ClipboardHullCountsShowFiveTypesAndTheRemainingShips()
    {
        var sde = new EveBoardComputer.Sde.SdeLite();
        sde.Groups[1] = new("Frigate", 6);
        sde.Groups[2] = new("Scanner Probe", 90);
        sde.Types[10] = new("Combat Scanner Probe", 2, true, 1);
        for (var i = 1; i <= 7; i++) sde.Types[i] = new($"Hull {i}", 1, true, 1);
        sde.Index();
        var rows = Enumerable.Range(1, 7).Select(i => $"Contact {i}\tHull {i}\t-")
            .Concat(["1\tSecond contact\tLocalized hull\t-", "999\tThird contact\tHull 1\t-",
                "10\tProbe\tHull 2\t-", "Unknown\tUnclassified\t-"]);

        Assert.Equal(["3 × Hull 1", "1 × Hull 2", "1 × Hull 3", "1 × Hull 4", "1 × Hull 5", "2 other identified ships"],
            ScanAnalyzer.DScanShipLines(string.Join("\n", rows), sde));
    }

    [Fact]
    public async Task ExplicitClipboardReadRejectsAPilotChangeAndStoresOnlyTheFollowedPilotsCopy()
    {
        using var replay = new ReplayEngine(Now, new());
        var board = replay.Get<BoardComputer>();
        board.UseDemoData();
        var pilot = BoardSample.Pilots(Now)[0];
        replay.Pilot.SetWho(pilot);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(ReplayEngine.Tama, radius: 1);
        var scope = new ScanMemory.Scope(pilot.CharacterId, ReplayEngine.Tama);
        var analyzer = new ScanAnalyzer(new BoardData(replay.Services, null));

        var clipboard = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = analyzer.AnalyzeAsync(() => clipboard.Task, () => { }, CancellationToken.None);
        replay.Pilot.SetWho(BoardSample.Pilots(Now)[1]);
        clipboard.SetResult(Probe);
        Assert.Equal("Copy from the followed pilot in this system", await pending);
        Assert.Empty(board.Scans.Results(scope));

        replay.Pilot.SetWho(pilot);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(ReplayEngine.Tama, radius: 1);
        Assert.Null(await analyzer.AnalyzeAsync(() => Task.FromResult<string?>(Probe), () => { }, CancellationToken.None));
        var scan = Assert.Single(board.Scans.Results(scope));
        Assert.Equal("Probe", scan.Kind);
        Assert.Equal("Demo Pilot", scan.Pilot);
        Assert.Equal("1 copied", scan.Summary);

        using var stop = new CancellationTokenSource();
        var cancelledRead = new TaskCompletionSource<string?>();
        var cancelled = analyzer.AnalyzeAsync(() => cancelledRead.Task, () => { }, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(scan, Assert.Single(board.Scans.Results(scope)));
    }

    [Fact]
    public void LateScanIntelCannotReplaceAnotherCapture()
    {
        var memory = new ScanMemory();
        var scope = new ScanMemory.Scope(1, ReplayEngine.Tama);
        var first = new ScanMemory.ScanResult("D-scan", Now, "Tama", null, false, ["Checking intel…"]);
        var second = new ScanMemory.ScanResult("D-scan", Now, "Tama", null, false, ["Checking intel…"]);
        memory.RecordResult(scope, first);
        memory.RecordResult(scope, second);
        memory.CompleteResult(scope, first with { Summary = "Older capture" });
        Assert.Equal(second, Assert.Single(memory.Results(scope)));
        memory.CompleteResult(scope, second with { Summary = "8 ships" });
        Assert.Equal("8 ships", Assert.Single(memory.Results(scope)).Summary);
    }

    [Fact]
    public Task ScanCardsShowEvidenceAndOfferCopyAndPreviewWithoutAWatchAdapter() =>
        OnBoard("scans-ask", "Scans", (_, window) =>
        {
            var card = Assert.Single(window.GetVisualDescendants().OfType<Border>(), b => b.Name == "scan-D-scan");
            Assert.Contains(Labels(card), label => label.EndsWith("8 ships", StringComparison.Ordinal));
            Assert.Contains("Combat scanner probes", Labels(card));
            Assert.Contains("Added · Stiletto", Labels(card));
            Assert.Contains(Labels(card), label => label.Contains("5 × Svipul", StringComparison.Ordinal));
            Assert.Equal("Copy question about these scans", AutomationProperties.GetName(Button(card, "Copy question")));
            Assert.Contains(card.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "Question options");
            Assert.DoesNotContain(card.GetVisualDescendants().OfType<Button>(), b => b.Content is "Ask" or "Preview");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<CheckBox>(), c => Equals(c.Content, "Watch EVE clipboard"));
            var scan = BoardSample.Scans(Now).Single(s => s.Kind == "D-scan");
            var question = ScansPage.Question(scan);
            Assert.Contains("Explain what changed", question);
            Assert.Contains(scan.Previous!.Id.ToString(), question);
            var preview = QuestionActions.Preview(window, window.Run, question);
            try
            {
                preview.Show();
                Assert.Equal("Question", preview.Title);
                Assert.True(Button(preview, "Copy question").IsDefault);
                Assert.Equal(question, preview.GetVisualDescendants().OfType<TextBox>().Single().Text);
            }
            finally { preview.Close(); }
        });

    [Fact]
    public Task FightHistoryReservesThreeRowsAndKeepsTheGraphAligned() =>
        OnBoard("fights-scroll", "Fights", (_, window) =>
        {
            var list = Encounters(window);
            Assert.Equal(5, list.Items.Count);
            Assert.Equal(3 * EncounterRow.RowHeight, list.Bounds.Height);
            var graph = Assert.Single(window.GetVisualDescendants().OfType<DamageGraph>());
            Assert.Equal("Logged damage by seconds since first contact", AutomationProperties.GetName(graph));
            Assert.Equal(Avalonia.Automation.Peers.AutomationControlType.Image, AutomationProperties.GetControlTypeOverride(graph));
            Assert.Equal(list.Bounds.Width - 32, graph.Bounds.Width);
            var last = list.Items.OfType<EncounterRow>().Last();
            list.SelectedItem = last;
            list.ScrollIntoView(last);
            window.UpdateLayout();
            Assert.Equal("Siseide", ((EncounterRow)list.SelectedItem!).System);
            Assert.Contains(Labels(window), t => t.StartsWith("Killmail only", StringComparison.Ordinal));
            Assert.True(list.ContainerFromItem(last)!.IsHitTestVisible);
        });

    [Fact]
    public void PartialReviewKeepsSecondsAndUnknownDamageTotals()
    {
        var fight = BoardSample.Fights(Now).Single(f => f.Id == "fight-partial");
        var projection = FightProjection.Build(fight);
        Assert.Contains(EveTime.PreciseStamp(Now.AddMinutes(-36)), projection.Source);
        Assert.Equal(["+5s", "+13s", "+18s", "+43s"], projection.Timeline.Select(row => row.Time));
        Assert.Contains(projection.Timeline, row => row.Text == "Log gap");
        var damage = DamageProjection.From(fight, fight.Evidence!);
        Assert.Equal("In", damage.Incoming);
        Assert.Equal("Out", damage.Outgoing);
    }

    [Fact]
    public Task HistoryLossSelectsTheFightAndChangingRowsKeepsTheTimelineInTheViewport() =>
        OnBoard("timers-history", "Timers", (_, window) =>
        {
            Click(EventButton(window, "Vexor lost in Auga."));
            window.UpdateLayout();
            Assert.Equal("Fights, selected", Rail(window, "Fights"));
            var list = Encounters(window);
            Assert.Equal(3, list.Items.Count);
            var selected = Assert.IsType<EncounterRow>(list.SelectedItem);
            Assert.Equal("Vexor", selected.Ship);
            Assert.Equal("Ship lost", selected.Outcome);
            Assert.Contains(Labels(window), l => l.StartsWith("Killmail only", StringComparison.Ordinal));
            Assert.DoesNotContain("EVE Board Computer", Labels(window));
            Assert.True(Button(window, "zKillboard").IsEnabled);
            list.SelectedIndex = 0;
            window.UpdateLayout();
            Assert.Contains("Logged damage", Labels(window));
            Assert.DoesNotContain("Debrief", Labels(window));
            var moment = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Under fire · Hostile Pilot · Svipul");
            Assert.InRange((moment.TranslatePoint(default, window)?.Y ?? 0) + moment.Bounds.Height, 1, window.ClientSize.Height);
        });

    [Theory]
    [InlineData("fights-ask", false)]
    [InlineData("fights-debrief", true)]
    public Task FightShowsOnlyTheAvailableDebriefAction(string sample, bool saved) => OnBoard(sample, "Fights", (_, window) =>
    {
        Assert.Contains("Debrief", Labels(window));
        Assert.Equal(saved, Labels(window).Any(l => l.StartsWith("Claude · ", StringComparison.Ordinal)));
        Assert.Equal(!saved, window.GetVisualDescendants().OfType<Button>()
            .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Copy question for a debrief"));
    });

    [Fact]
    public Task TimerCoverageSortsAcrossPilotsAndRecoveryRestoresChecks() =>
        OnBoard("timers-limited-access", "Timers", (computer, window) =>
        {
            Assert.Equal("Timers, selected, 7 to review", Rail(window, "Timers"));
            Assert.Equal("Trading, 2 to review", Rail(window, "Trading"));
            var named = window.GetVisualDescendants().OfType<Control>().Select(AutomationProperties.GetName).OfType<string>().ToArray();
            Assert.Equal("War starts, Demo Trader · #1472 · Dec 4, 08:36 UTC, in 17m", named.First(n => n.Contains(" UTC", StringComparison.Ordinal)));
            Assert.Contains(named, n => n.StartsWith("2 extractors idle, Demo Pilot · Siseide III", StringComparison.Ordinal));
            Assert.Contains("PI, Permission required", named);
            computer.Configure(c => { c.Enabled = false; c.Watchers = false; });
            window.Navigate("Timers");
            window.UpdateLayout();
            Assert.Equal("Timers, selected", Rail(window, "Timers"));
            Assert.DoesNotContain("Order exceptions", Labels(window));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Data access"));
            Click(Button(window, "Resume board"));
            Assert.True(computer.Config.Enabled);
            Assert.False(computer.Config.Watchers);
            Assert.DoesNotContain("Order exceptions", Labels(window));
            Click(Button(window, "Enable checks"));
            Assert.True(computer.Config.Watchers);
            Assert.Contains("War starts", Labels(window));
            Click(Button(window, "Data access"));
            window.UpdateLayout();
            Assert.Equal("Settings, selected", Rail(window, "Settings"));
            Assert.Contains("Demo Scout", Labels(window));
        });

    [Fact]
    public Task ShipDeadlineAndFightCardsOpenTheirSourcePages() =>
        OnBoard("ship-quiet", "Ship", (computer, window) =>
        {
            Assert.Equal("Ship, selected", Rail(window, "Ship"));
            Assert.Equal("Timers, 3 to review", Rail(window, "Timers"));
            Click(window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Fight"));
            window.UpdateLayout();
            var encounter = Assert.IsType<EncounterRow>(Encounters(window).SelectedItem);
            Assert.Equal(("Confessor", "Amamake", "Jumped out"), (encounter.Ship, encounter.System, encounter.Outcome));

            window.Navigate("Ship");
            window.UpdateLayout();
            Click(window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Deadlines"));
            window.UpdateLayout();
            Assert.Contains("War starts", Labels(window));
            computer.Configure(c => c.Watchers = false);
            window.Navigate("Ship");
            window.UpdateLayout();
            Assert.Equal("Trading", Rail(window, "Trading"));
            Assert.DoesNotContain("Deadlines", Labels(window));
            Assert.DoesNotContain("Orders", Labels(window));
            Assert.Contains("Fight", Labels(window));
        });

    [Fact]
    public Task TimersHistoryShowsAnEventAndReturnsToHistory() =>
        OnBoard("timers", "Timers", (computer, window) =>
        {
            Assert.Equal("Timers, selected, 3 to review", Rail(window, "Timers"));
            Assert.Contains("Deadlines", Labels(window));
            var toggle = window.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, "History"));
            toggle.IsChecked = true;
            Assert.DoesNotContain("Deadlines", Labels(window));
            window.OpenEvent(computer.Recent(1)[0]);
            Assert.Contains("Scrambled", Labels(window));
            Assert.Contains("Hostile Pilot · Demo Ship", Labels(window));
            Assert.Equal("Timers, selected, 3 to review", Rail(window, "Timers"));
            Click(Button(window, "‹ Timers"));
            Assert.True(window.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, "History")).IsChecked);
        });

    [Theory]
    [InlineData(1, 1, "Large Skill Injector")]
    [InlineData(2, 6, "Nanite Repair Paste")]
    public Task TimerOrdersSelectTheExactPilotAndOrderFromRowsOrAlerts(int pilot, int order, string item) =>
        OnBoard("timers", "Timers", (_, window) =>
        {
            Click(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == $"inbox-order-{pilot}-{order}"));
            Verify();
            window.OpenEvent(new(Now, 1, "market", "Outbid", RuleId: "market.outbid",
                Payload: JsonSerializer.SerializeToElement(new { pilot_id = pilot, order_id = order })));
            Verify();

            void Verify()
            {
                window.UpdateLayout();
                Assert.Equal("Trading, selected, 2 to review", Rail(window, "Trading"));
                var list = window.GetVisualDescendants().OfType<WholeRowListBox>().Single();
                var selected = Assert.IsType<OrderProjection>(list.SelectedItem);
                Assert.Equal(((long)pilot, (long)order), selected.Key);
                Assert.Equal(item, selected.Order.Item);
                Assert.True(list.ContainerFromItem(selected)?.IsHitTestVisible == true);
            }
        });

    [Fact]
    public Task ContractOpensInOneStepAndShowsPartialAndExpiredStates() => OnBoard("timers-inbox", "Timers", (computer, window) =>
    {
        Click(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "inbox-contract-1-710001"));
        Click(Button(window, "Open contract in EVE"));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Content is string text && text.StartsWith("Confirm open", StringComparison.Ordinal));
        Click(Button(window, "‹ Timers"));
        Click(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "inbox-contract-2-710002"));
        window.UpdateLayout();
        var fields = window.GetVisualDescendants().OfType<TextBlock>().ToArray();
        var warning = fields.Single(t => t.Text == "Valuation incomplete");
        var buyout = fields.Single(t => t.Text == "Buyout");
        Assert.Equal(buyout.TranslatePoint(default, window)?.X, warning.TranslatePoint(default, window)?.X);
        Assert.Contains(Labels(window), l => l.EndsWith(" · Unpriced", StringComparison.Ordinal));
        window.OpenSampleState("timers-contract-expired");
        Assert.Contains("Expired", Labels(window));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Open contract in EVE"));
    });

    [Fact]
    public void ContractProjectionUsesADecimalPointInGermanCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var match = BoardSample.Contract(Now);
            var opened = ContractProjection.Build(match, "Demo Pilot", Now);
            Assert.Equal("High-sec pickup · 1.0 sec · 9 jumps", opened.Pickup);
            Assert.True(opened.CanOpen);
            Assert.False(ContractProjection.Build(match, "Demo Pilot", match.Expires).CanOpen);
            Assert.False(ContractProjection.Build(match, null, Now).CanOpen);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [InlineData(true, 1, "1 job ready")]
    [InlineData(true, 3, "3 jobs ready")]
    [InlineData(false, 3, "Jobs ready")]
    public void TimerDeadlineCountRequiresCompleteCoverage(bool complete, int count, string label)
    {
        WatchersFeature.PilotDeadlines[] deadlines = [new(1, "Pilot", [new("Industry", Now, Now,
            complete ? "ready" : "partial", [new("jobs_ready", Count: count)])])];
        var state = TimersProjection.Build(Now, true, true, true, true, deadlines, [], []);
        Assert.Equal(label, state.Deadlines[0].Title);
    }

    [Theory]
    [InlineData("contract.first")]
    [InlineData("contract.find")]
    [InlineData("market.undercut")]
    public void WatchAndOrderAlertsHaveNoBrowserAction(string rule) =>
        Assert.Null(TimerEventProjection.Build(new(Now, 1, "market", "Alert", "https://zkillboard.com/kill/123/", RuleId: rule)).KillLink);

    [Fact]
    public void KillEventLinksOnlyToZKillboard()
    {
        const string url = "https://zkillboard.com/kill/123/";
        var alert = new Alert(Now, 2, "kill", "Nearby kill", url);
        Assert.Equal(url, TimerEventProjection.Build(alert).KillLink!.AbsoluteUri);
        Assert.Null(TimerEventProjection.Build(alert with { Url = "https://example.com/kill/123/" }).KillLink);
    }

    [Fact]
    public Task ShipWarningOpensItsEvent() => OnBoard("ship", "Ship", (_, window) =>
    {
        Click(Button(window, "Details"));
        window.UpdateLayout();
        Assert.Contains("Timers, selected", Rail(window, "Timers"));
        Assert.Contains("Likely gate camp", Labels(window));
        Assert.Contains("Event", Labels(window));
    });

    [Fact]
    public async Task ShipShowsLastKnownNamedHullAfterAnOfflineReadOrFailedRecheck()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            var (esi, http) = TestEsiClientFactory.Create();
            http.QueueJsonResponse(new { ship_type_id = 34317, ship_item_id = 1, ship_name = "Demo Ship" },
                expiresIn: TimeSpan.FromMinutes(-1));
            http.Queue404();
            using var replay = new ReplayEngine(Now, new(), esi, configure: builder =>
            {
                builder.AddWebUi();
                builder.Services.AddSingleton(new SsoOptions { ClientId = "ship-test", TokenFile = builder.Configuration["EveSso:TokenFile"] });
            });
            var pilot = new StoredCharacter(42, "Pilot", "refresh", ["esi-location.read_ship_type.v1"], Now);
            replay.Get<TokenStore>().Upsert(pilot);
            replay.Get<EveSsoService>().SeedAccessToken(42, "test", TimeSpan.FromMinutes(20));
            var map = ReplayEngine.Sde();
            map.Types[34317] = new("Confessor", 0, true, null);
            replay.Pilot.SetSde(map);
            replay.Pilot.SetWho(pilot);
            var data = new BoardData(replay.Services, null);
            await data.Roster.RefreshAsync(true);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var engine = replay.Get<SettingsStore>().Ownership.RunAsync($"ship-test-{Guid.NewGuid():N}", TimeSpan.Zero,
                () => { }, _ => { ready.SetResult(); return quit.Task; }, CancellationToken.None);
            try
            {
                Assert.Same(ready.Task, await Task.WhenAny(ready.Task, engine).WaitAsync(TimeSpan.FromSeconds(10)));
                Task reading = Task.CompletedTask;
                var page = new ShipPage(data, _ => { }, _ => { }, (_, _, _) => { }, (_, _) => { }, _ => { },
                    read => reading = read(), _ => { }, default);
                var view = new Window { Content = page.View };
                try
                {
                    view.Show();
                    await Check("Confessor · Demo Ship · Last known");
                    replay.Pilot.SetOnline(true);
                    await Check("Confessor · Demo Ship");
                    replay.Time.Advance(TimeSpan.FromSeconds(31));
                    await Check("Confessor · Demo Ship · Last known");
                    Assert.Equal(2, http.Requests.Count);
                }
                finally { view.Close(); }

                async Task Check(string expected)
                {
                    page.Refresh();
                    await reading;
                    page.Refresh();
                    view.UpdateLayout();
                    Assert.Contains(expected, Labels(view));
                }
            }
            finally { quit.TrySetResult(); await engine; }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("ship-docked-confessor", "Docked")]
    [InlineData("ship-quiet", "In space")]
    [InlineData("ship-muted", "Muted until")]
    public Task QuietShipShowsPositionAndMute(string sample, string expected) => OnBoard(sample, "Ship", (_, window) =>
    {
        window.UpdateLayout();
        Assert.Contains(Labels(window), text => text.StartsWith(expected, StringComparison.Ordinal));
        Assert.DoesNotContain("No active alerts", Labels(window));
    });

    [Fact]
    public Task RerouteStopNamesItsActionOnShip() => OnBoard("ship-reroute-auto", "Ship", (_, window) =>
        Assert.Equal("Stop auto reroute", AutomationProperties.GetName(Button(window, "Stop"))));

    [Theory]
    [InlineData("evidence")]
    [InlineData("security")]
    public Task DeclinedReroutePlacesTheReasonImmediatelyBelowTheTitle(string sample) => OnBoard("ship", "Ship", (_, _) =>
    {
        var cue = BoardSample.Reroute(sample);
        var notice = BoardNotice.From(cue);
        var body = (StackPanel)notice.Card(() => { }, () => { }).Child!;
        Assert.Equal(cue.Title, ((TextBlock)((Grid)body.Children[0]).Children[0]).Text);
        Assert.Equal(cue.Reason, ((TextBlock)body.Children[1]).Text);
        Assert.StartsWith(cue.Place, ((TextBlock)body.Children[2]).Text);
        Assert.StartsWith(cue.Reason + "\n", notice.NativeBody);
    });

    [Theory]
    [InlineData("ship-quiet", "Ship")]
    [InlineData("first-run", "Setup")]
    public Task ShipAndSetupUseTheCenteredCardColumn(string sample, string label) => OnBoard(sample, "Ship", (_, window) =>
    {
        double? initial = null;
        foreach (var width in new[] { 888, 1188 })
        {
            var shell = (Grid)window.Content!;
            var viewport = new Size(width, 608);
            shell.Measure(viewport);
            shell.Arrange(new Rect(viewport));
            var card = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text == label)
                .SelectMany(t => t.GetVisualAncestors().OfType<Border>()).First(b => b.Bounds.Width == BoardControls.PageWidth);
            var left = card.TranslatePoint(default, window)!.Value.X;
            if (initial.HasValue) Assert.Equal(initial.Value + 150, left);
            initial = left;
        }
    });

    private static async Task OnBoard(string sample, string page, Action<BoardComputer, BoardWindow> check)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(() =>
        {
            using var replay = new ReplayEngine(Now, new(), configure: b => b.AddWebUi());
            var computer = replay.Get<BoardComputer>();
            computer.UseDemoData();
            var window = new BoardWindow(replay.Services, sample, page);
            try
            {
                window.Show();
                check(computer, window);
            }
            finally { window.Stop(); window.Close(); }
        }, CancellationToken.None);
    }

    private static IEnumerable<string> Labels(Visual root) => root.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible).Select(t => t.Text).OfType<string>();
    private static Button Button(Visual root, string text) => root.GetVisualDescendants().OfType<Button>()
        .Single(b => b.IsEffectivelyVisible && Equals(b.Content, text));
    private static Button EventButton(Visual root, string title) => root.GetVisualDescendants().OfType<Button>()
        .Single(b => AutomationProperties.GetName(b)?.StartsWith(title, StringComparison.Ordinal) == true);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
    private static string? Rail(Visual root, string page) => root.GetVisualDescendants().OfType<Button>()
        .Select(AutomationProperties.GetName).Single(n => n == page || n?.StartsWith(page + ",", StringComparison.Ordinal) == true);
    private static WholeRowListBox Encounters(Visual root) => root.GetVisualDescendants().OfType<WholeRowListBox>()
        .Single(list => AutomationProperties.GetName(list) == "Encounters");
}
