using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EveBoardComputer.Tests.Computer;

public sealed class AssistantBoardTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc);
    private static readonly HaulBoardRoute Route = new("jita", "amarr", 34, 10);

    private static BoardResultDraft Plan() => new("haul_plan", 1, Route.QuoteId(Now, Now),
        "Only haul at the stated floor.", ["quote:1"], Now, "first", Now.AddMinutes(5), Route, 120, 1_000);

    [Fact]
    public void QuoteSigningRetriesAfterTheKeyFileIsUnavailable()
    {
        using var folder = new FakeSde();
        var options = new ComputerOptions { DataPath = folder.Folder };
        var ids = new HaulQuoteIds(options);
        var keyPath = Path.Combine(options.Folder, "haul-quote-key.json");
        Directory.CreateDirectory(keyPath);
        var error = Record.Exception(() => ids.Issue(Route, Now, Now));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());

        Directory.Delete(keyPath);
        var id = ids.Issue(Route, Now, Now);
        Assert.True(new HaulQuoteIds(options).Verify(Route, id, Now, Now));
    }

    [Fact]
    public async Task SavePersistsAndConcurrentRetriesReturnOneId()
    {
        using var replay = new ReplayEngine(Now, new());
        var board = replay.Get<AssistantBoard>();
        var quoteIds = replay.Get<HaulQuoteIds>();
        var plan = Plan() with { ObjectRef = quoteIds.Issue(Route, Now, Now) };
        var previous = board.Revision;
        var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => board.Save(plan, "Codex"))));
        Assert.Single(ids.Distinct());
        Assert.Equal(previous + 1, board.Revision);
        var readBack = new AssistantBoard(replay.Get<ComputerOptions>(), replay.Get<MarketService>(), replay.Time,
            new HaulQuoteIds(replay.Get<ComputerOptions>()));
        var saved = Assert.Single(readBack.Results(1, "haul_plan", plan.ObjectRef));
        Assert.Equal(ids[0], saved.Result.Id);
        Assert.Equal("Codex", saved.Result.Actor);
        Assert.Equal("checking", saved.State);
        Assert.Empty(readBack.Results(2));
        Assert.Throws<ArgumentException>(() => board.Save(plan with { FloorPrice = 121 }, "Codex"));
        Assert.Equal(120m, Assert.Single(readBack.Results(1)).Result.Draft.FloorPrice);
        replay.Time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("stale", Assert.Single(readBack.Results(1)).State);
    }

    [Fact]
    public void DedupeTreatsNormalizedIdenticalEvidenceAsARetryAndRejectsChangedTerms()
    {
        using var replay = new ReplayEngine(Now, new());
        var board = replay.Get<AssistantBoard>();
        var plan = Plan() with
        {
            ObjectRef = replay.Get<HaulQuoteIds>().Issue(Route, Now, Now),
            EvidenceRefs = ["quote", "route"]
        };
        var id = board.Save(plan, "Codex");
        Assert.Equal(id, board.Save(plan with { Conclusion = "  " + plan.Conclusion, EvidenceRefs = [" route ", "quote", "quote"] }, "Codex"));
        Assert.Throws<ArgumentException>(() => board.Save(plan with { MaxSpend = 990 }, "Codex"));
        Assert.Throws<ArgumentException>(() => board.Save(plan with { EvidenceRefs = ["quote", "other"] }, "Codex"));
        Assert.Single(board.Results(1));
    }

    [Fact]
    public void SaveRejectsFabricatedQuoteIdsFutureBooksAndMismatchedEvidence()
    {
        using var replay = new ReplayEngine(Now, new());
        var board = replay.Get<AssistantBoard>();
        var ids = replay.Get<HaulQuoteIds>();
        var earlier = Now.AddMinutes(-1);
        var plan = Plan() with { ObjectRef = ids.Issue(Route, earlier, Now), EvidenceAt = earlier };
        Assert.Throws<ArgumentException>(() => board.Save(plan with { ObjectRef = Route.QuoteId(earlier, Now) }, "Codex"));
        Assert.Throws<ArgumentException>(() => board.Save(plan with { ObjectRef = ids.Issue(Route, earlier, Now.AddSeconds(1)) }, "Codex"));
        Assert.Throws<ArgumentException>(() => board.Save(plan with { EvidenceAt = Now }, "Codex"));
        Assert.Throws<ArgumentException>(() => board.Save(plan with { ObjectRef = plan.ObjectRef[..^1] + "Z" }, "Codex"));
        Assert.NotEqual(Guid.Empty, board.Save(plan, "Codex"));
    }

    [Fact]
    public async Task RefreshIssuesNewQuoteAndBoundEvidenceForExecutableLoad()
    {
        using var folder = new FakeSde();
        var options = new ComputerOptions { DataPath = folder.Folder };
        var ids = new HaulQuoteIds(options);
        var old = ids.Issue(Route, Now, Now);
        var (esi, http) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        http.QueueJsonResponse(new[] { new { order_id = 1, location_id = 60003760, volume_remain = 10, price = 100, is_buy_order = false } },
            expiresIn: TimeSpan.FromMinutes(3));
        http.QueueJsonResponse(new[] { new { order_id = 2, location_id = 60008494, volume_remain = 10, price = 120, is_buy_order = true } },
            expiresIn: TimeSpan.FromMinutes(3));

        using var response = JsonDocument.Parse(await WorldTools.HaulPlanner(null!, market, null!, null!, ids, quoteId: old));
        var result = response.RootElement;
        var refreshed = result.GetProperty("quote_id").GetString();
        var evidence = result.GetProperty("evidence_at").GetDateTimeOffset();
        Assert.Equal(old, result.GetProperty("previous_quote_id").GetString());
        Assert.NotEqual(old, refreshed);
        Assert.NotNull(refreshed);
        Assert.True(ids.Verify(Route, refreshed, evidence, DateTimeOffset.UtcNow));
        var board = new AssistantBoard(options, market, TimeProvider.System, ids);
        var route = result.GetProperty("haul_route").Deserialize<HaulBoardRoute>();
        Assert.Equal(Route, route);
        Assert.NotEqual(Guid.Empty, board.Save(Plan() with
        {
            ObjectRef = refreshed,
            EvidenceAt = evidence,
            ExpiresAt = evidence.AddMinutes(5),
            HaulRoute = route
        }, "Codex"));
    }

    [Fact]
    public async Task RefreshDistinguishesMissingOrdersFromUnavailableBooks()
    {
        using var folder = new FakeSde();
        var ids = new HaulQuoteIds(new ComputerOptions { DataPath = folder.Folder });
        var old = ids.Issue(Route, Now, Now);
        var (esi, http) = TestEsiClientFactory.Create();
        http.QueueJsonResponse(Array.Empty<object>(), expiresIn: TimeSpan.FromMinutes(3)).Queue500();

        var result = JsonSerializer.SerializeToElement(await HaulPlanning.RefreshHaulQuoteAsync(new MarketService(esi), ids, old, default),
            CompactJson.Options);

        Assert.Equal("empty", result.GetProperty("origin_coverage").GetString());
        Assert.Equal("unavailable", result.GetProperty("destination_coverage").GetString());
        foreach (var field in new[] { "quote_id", "evidence_at", "cost", "gross_proceeds" })
            Assert.False(result.TryGetProperty(field, out _), field);
    }

    [Theory]
    [InlineData(null, 1000)]
    [InlineData(120, null)]
    [InlineData(0, 1000)]
    [InlineData(120, -1)]
    public void HaulRequiresBothThresholds(int? floor, int? spend)
    {
        var draft = Plan() with { FloorPrice = floor, MaxSpend = spend };
        Assert.Throws<ArgumentException>(() => AssistantBoard.Validate(draft, Now));
        var book = new MarketQuotes.Quote([], [], "complete", Now, Now.AddMinutes(1));
        Assert.Equal(("stale", (DateTimeOffset?)null), AssistantBoard.Evaluate(draft, book, book, Now));
    }

    [Fact]
    public void ExactCapAndFloorUseDecimalIsk()
    {
        var draft = Plan() with { HaulRoute = Route with { Units = 3 }, FloorPrice = 10.30m, MaxSpend = 30.90m };
        var order = new MarketOrder { Price = 10.30, VolumeRemain = 3 };
        var buy = new MarketQuotes.Quote([order], [], "complete", Now, Now.AddMinutes(1));
        var sell = new MarketQuotes.Quote([], [order], "complete", Now, Now.AddMinutes(1));

        Assert.Equal((null, (DateTimeOffset?)Now.AddMinutes(1)), AssistantBoard.Evaluate(draft, buy, sell, Now));
        Assert.Equal("stale", AssistantBoard.Evaluate(draft with { MaxSpend = 30.89m }, buy, sell, Now).Invalidation);
        Assert.Equal("below_floor", AssistantBoard.Evaluate(draft with { FloorPrice = 10.31m }, buy, sell, Now).Invalidation);
    }

    [Fact]
    public void BidExpiresBeforeTheBookAndStopsCoveringTheHaul()
    {
        var expires = Now.AddMinutes(2);
        var origin = new MarketQuotes.Quote([new() { Price = 100, VolumeRemain = 10 }], [],
            "complete", Now, Now.AddMinutes(4));
        var destination = new MarketQuotes.Quote([], [
            new() { Price = 120, VolumeRemain = 10, Issued = expires.AddDays(-1), Duration = 1 }
        ], "complete", Now, Now.AddMinutes(4));
        var draft = Plan();

        Assert.Equal((null, (DateTimeOffset?)expires), AssistantBoard.Evaluate(draft, origin, destination, Now));
        Assert.True(destination.Fresh(expires));
        var fill = destination.InstantSell(10, now: expires);
        Assert.Equal(0, fill.Quantity);
        Assert.Equal("empty", destination.BuyStatus(10, fill, expires));
        Assert.Equal("stale", AssistantBoard.Evaluate(draft, origin, destination, expires).Invalidation);
    }

    [Fact]
    public void AHighBidCannotOffsetAnotherUnitBelowTheFloor()
    {
        var draft = Plan() with { HaulRoute = Route with { Units = 2 }, FloorPrice = 100m, MaxSpend = 100m };
        var origin = new MarketQuotes.Quote([new() { Price = 25, VolumeRemain = 2 }], [], "complete", Now, Now.AddMinutes(1));
        var destination = origin with
        {
            Bids = [new() { Price = 150, VolumeRemain = 1 }, new() { Price = 50, VolumeRemain = 1 }]
        };

        Assert.Equal("below_floor", AssistantBoard.Evaluate(draft, origin, destination, Now).Invalidation);
        destination.Bids[1].Price = 100;
        Assert.Null(AssistantBoard.Evaluate(draft, origin, destination, Now).Invalidation);
    }

    [Fact]
    public void EvaluateRequiresFreshCompleteDepthAndChecksFullLoadThresholds()
    {
        MarketQuotes.Quote Origin(double ask) => new([new MarketOrder { Price = ask, VolumeRemain = 10 }], [],
            "complete", Now, Now.AddMinutes(2));
        MarketQuotes.Quote Destination(double bid, int depth = 10) => new([], [new MarketOrder { Price = bid, VolumeRemain = depth }],
            "complete", Now, Now.AddMinutes(3));

        var draft = Plan();
        Assert.Equal(((string?)null, (DateTimeOffset?)Now.AddMinutes(2)), AssistantBoard.Evaluate(draft, Origin(100), Destination(120), Now));
        Assert.Equal("below_floor", AssistantBoard.Evaluate(draft, Origin(100), Destination(119), Now).Invalidation);
        Assert.Equal("stale", AssistantBoard.Evaluate(draft, Origin(101), Destination(130), Now).Invalidation);
        Assert.Equal("stale", AssistantBoard.Evaluate(draft, Origin(100), Destination(130, 2), Now).Invalidation);
        Assert.Equal((null, null), AssistantBoard.Evaluate(draft, Origin(100), Destination(119) with { Coverage = "partial" }, Now));
        Assert.Equal((null, null), AssistantBoard.Evaluate(draft, Origin(100), Destination(119), Now.AddMinutes(2)));
        Assert.Equal("stale", AssistantBoard.Evaluate(draft, Origin(100), Destination(130), Now.AddMinutes(5)).Invalidation);
    }

    [Fact]
    public void ConfigReceiptsRecordOnlyChangedFieldsAndNoValues()
    {
        using var folder = new FakeSde();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["Computer:DataPath"] = folder.Folder;
        builder.AddEveCore().AddBoardComputerEngine("desktop", exitIfPassive: false);
        builder.Services.AddSingleton(new SettingsStore(null));
        using var services = builder.Services.BuildServiceProvider();
        var computer = services.GetRequiredService<BoardComputer>();
        computer.Settings.Update(c => c.PushUrl = "https://ntfy.sh/private");
        var receipt = Assert.Single(computer.Receipts!.For(null, "setting"));
        Assert.Equal("PushUrl", receipt.ObjectId);
        Assert.Equal("You", receipt.Actor);
        Assert.DoesNotContain("private", receipt.Text);
    }

    [Theory]
    [InlineData("You")]
    [InlineData("Board Computer")]
    public async Task AssistantNamedAfterAManualOrEngineActorStillArmsARuleAsAnAssistant(string clientName)
    {
        using var folder = new FakeSde();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["Computer:DataPath"] = folder.Folder;
        builder.AddEveCore().AddBoardComputerEngine("desktop", exitIfPassive: false);
        builder.Services.AddSingleton(new SettingsStore(null));
        using var services = builder.Services.BuildServiceProvider();
        var computer = services.GetRequiredService<BoardComputer>();
        var receipts = computer.Receipts!;
        var pilot = new EveBoardComputer.Auth.StoredCharacter(42, "Pilot", "refresh", [], Now);
        services.GetRequiredService<PilotTracker>().SetWho(pilot);
        computer.Settings.Update(config => config.Watchers = true);
        Assert.Null(receipts.ContractWatch());
        var actor = AssistantActivity.Actor(clientName);

        await new LocalBoardComputerView(computer).ConfigureAsync(new JsonObject { ["ContractWatch"] = "Vexor" }, default, actor);
        var receipt = Assert.IsType<WriteReceipt>(receipts.LatestAssistant(42, "setting", "ContractWatch"));
        Assert.Equal((clientName, WriteSource.Assistant), (receipt.Actor, receipt.Source));
        Assert.Contains("Assistant", receipt.Text);
        Assert.Equal("Vexor", receipts.ContractWatch()?.SettingValue);

        computer.Settings.Update(config => config.ContractWatch = "Confessor");
        Assert.Equal(WriteSource.Manual, receipts.ContractWatch()?.Source);
        await new LocalBoardComputerView(computer).ConfigureAsync(new JsonObject { ["ContractWatch"] = "none" }, default, actor);
        Assert.Null(computer.Config.ContractWatch);
    }

    [Fact]
    public void ConfiguredClientsRemainVisibleBeforeTheirFirstCall()
    {
        using var folder = new FakeSde();
        var options = new ComputerOptions { DataPath = folder.Folder };
        var activity = new AssistantActivity(options, NullLogger<AssistantActivity>.Instance);
        activity.SetUp("Codex");
        Assert.Null(Assert.Single(activity.Clients()).LastUsed);
        activity.Used(AssistantActivity.Actor("codex"));
        activity.SetUp("Codex");
        var restarted = new AssistantActivity(options, NullLogger<AssistantActivity>.Instance);
        Assert.Equal("Codex", Assert.Single(restarted.Clients()).Name);
        Assert.NotNull(Assert.Single(restarted.Clients()).LastUsed);
        Assert.Equal("Assistant", AssistantActivity.Actor(null));
    }
}
