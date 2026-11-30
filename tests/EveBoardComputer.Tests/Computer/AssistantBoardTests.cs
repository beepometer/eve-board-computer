using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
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
    public async Task SavePersistsAndConcurrentRetriesReturnOneId()
    {
        using var replay = new ReplayEngine(Now, new());
        var board = replay.Get<AssistantBoard>();
        var updates = 0;
        board.Changed += () => Interlocked.Increment(ref updates);
        var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => board.Save(Plan(), "Codex"))));
        Assert.Single(ids.Distinct());
        Assert.Equal(1, updates);
        var readBack = new AssistantBoard(replay.Get<ComputerOptions>(), replay.Get<MarketService>(), replay.Time);
        var saved = Assert.Single(readBack.Results(1, "haul_plan", Plan().ObjectRef));
        Assert.Equal(ids[0], saved.Result.Id);
        Assert.Equal("Codex", saved.Result.Actor);
        Assert.Equal("checking", saved.State);
        Assert.Empty(readBack.Results(2));
        Assert.Throws<ArgumentException>(() => board.Save(Plan() with { ObjectRef = Route.QuoteId(Now.AddMinutes(1), Now) }, "Codex"));
        replay.Time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("stale", Assert.Single(readBack.Results(1)).State);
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
        builder.AddEveCore().AddBoardComputerEngine("tray", exitIfPassive: false);
        builder.Services.AddSingleton(new SettingsStore(null));
        using var services = builder.Services.BuildServiceProvider();
        var computer = services.GetRequiredService<BoardComputer>();
        computer.Settings.Update(c => c.PushUrl = "https://ntfy.sh/private");
        var receipt = Assert.Single(computer.Receipts!.For(null, "setting"));
        Assert.Equal("PushUrl", receipt.ObjectId);
        Assert.Equal("You", receipt.Actor);
        Assert.DoesNotContain("private", receipt.Text);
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
