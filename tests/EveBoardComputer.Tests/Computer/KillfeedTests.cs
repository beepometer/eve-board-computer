using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed class KillfeedTests
{
    private static readonly DateTime Start = new(2026, 11, 29, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task RestartReadsTheSavedCursorAndRestoresRecentSightingsWithoutReplayingAlerts()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var before = replay.Killfeed;
        await before.StepAsync(default);
        replay.Time.Advance(TimeSpan.FromMinutes(45));
        replay.Feed.Publish(Kill(1, Start.AddMinutes(44)));
        await before.StepAsync(default);
        replay.Time.Advance(TimeSpan.FromSeconds(6));
        await before.StepAsync(default);
        var saved = before.PhoneCoverage();
        Assert.Equal("live", saved.State);
        Assert.Equal(Start, saved.From);

        replay.Time.Advance(TimeSpan.FromMinutes(1));
        replay.Feed.Publish(Kill(2, Start.AddMinutes(45)));
        replay.Feed.Publish(Kill(3, Start.AddMinutes(46)));
        var after = Restart(replay);
        var seen = new List<long>();
        after.KillSeen += kill => seen.Add(kill.KillmailId);

        Assert.Equal(TimeSpan.Zero, await after.StepAsync(default));
        Assert.Equal(saved with { State = "late" }, after.PhoneCoverage());
        Assert.Equal([2L], seen);
        Assert.Equal([1L, 2L], after.Threats.Recent(Start).Select(kill => kill.KillmailId));
        Assert.Equal(TimeSpan.Zero, await after.StepAsync(default));
        Assert.Equal(TimeSpan.FromSeconds(30), await after.StepAsync(default));
        Assert.Equal([2L, 3L], seen);
        Assert.Equal(new("live", Start, replay.Time.GetUtcNow().UtcDateTime), after.PhoneCoverage());
    }

    [Fact]
    public async Task ExpiredCursorStaysLateUntilResyncAndThenStartsANewWindow()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        await replay.Killfeed.StepAsync(default);
        replay.Feed.Publish(Kill(1, Start));
        replay.Feed.Publish(Kill(2, Start));
        replay.Feed.ExpiredEntries = 1;
        replay.Time.Advance(TimeSpan.FromDays(2));

        var resumed = Restart(replay);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(TimeSpan.FromSeconds(30), await resumed.StepAsync(default));
            Assert.Equal(new("late", Start, Start), resumed.PhoneCoverage());
            replay.Time.Advance(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(TimeSpan.FromSeconds(30), await resumed.StepAsync(default));
        Assert.Equal(new("gap", null, Start), resumed.PhoneCoverage());
        Assert.Equal(0, resumed.KillsSeen);

        replay.Time.Advance(TimeSpan.FromSeconds(30));
        var now = replay.Time.GetUtcNow().UtcDateTime;
        replay.Feed.Publish(Kill(3, now));
        var after = Restart(replay);
        Assert.Equal(TimeSpan.Zero, await after.StepAsync(default));
        Assert.Equal(3, Assert.Single(after.Threats.Recent(Start)).KillmailId);
        Assert.Equal("gap", after.PhoneCoverage().State);
        Assert.Equal(TimeSpan.FromSeconds(30), await after.StepAsync(default));
        Assert.Equal(new("live", now, now), after.PhoneCoverage());
    }

    [Fact]
    public async Task EarlierFrontierPollsDoNotCountAgainstANewlyMissingEntry()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feature = replay.Killfeed;
        for (var i = 0; i < 5; i++)
        {
            await feature.StepAsync(default);
            replay.Time.Advance(TimeSpan.FromSeconds(30));
        }

        replay.Feed.Publish(Kill(1, Start));
        replay.Feed.ExpiredEntries = 1;
        await feature.StepAsync(default);
        Assert.Equal(new("late", Start, Start.AddMinutes(2)), feature.PhoneCoverage());
        replay.Time.Advance(TimeSpan.FromSeconds(30));
        replay.Feed.ExpiredEntries = 0;
        Assert.Equal(TimeSpan.Zero, await feature.StepAsync(default));
        Assert.Equal(1, feature.KillsSeen);
        await feature.StepAsync(default);
        Assert.Equal(new("live", Start, Start.AddMinutes(3)), feature.PhoneCoverage());
    }

    [Fact]
    public async Task DisableAndResumeKeepsTheWindowWhenEveryEntryIsStillAvailable()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feed = replay.Killfeed;
        await feed.StepAsync(default);
        replay.Get<SettingsStore>().Update(c => c.Killfeed = false);
        await feed.StepAsync(default);
        Assert.Equal("off", feed.PhoneCoverage().State);

        replay.Time.Advance(TimeSpan.FromMinutes(2));
        var now = replay.Time.GetUtcNow().UtcDateTime;
        replay.Feed.Publish(Kill(1, now));
        replay.Get<SettingsStore>().Update(c => c.Killfeed = true);
        Assert.Equal(TimeSpan.Zero, await feed.StepAsync(default));
        Assert.Equal(new("late", Start, Start), feed.PhoneCoverage());
        await feed.StepAsync(default);
        Assert.Equal(new("live", Start, now), feed.PhoneCoverage());
    }

    private static LiveKill Kill(long id, DateTime at) => new()
    {
        KillmailId = id,
        Esi = new() { SolarSystemId = ReplayEngine.Tama, KillmailTime = at },
        Zkb = new() { LocationId = ReplayEngine.TamaNourvukaikenGate }
    };

    private static KillfeedFeature Restart(ReplayEngine replay) =>
        new(replay.Feed, replay.Get<SettingsStore>(), replay.Get<AlertBus>(), replay.Pilot,
            NullLogger<KillfeedFeature>.Instance, replay.Time, options: replay.Get<ComputerOptions>());
}
