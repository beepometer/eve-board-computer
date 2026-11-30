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
        var saved = before.Diagnostics().R2z2;
        Assert.Equal("Live", saved.State);
        Assert.Equal(saved.Through, before.CoveredThrough(ReplayEngine.Tama, Start));

        replay.Time.Advance(TimeSpan.FromMinutes(1));
        replay.Feed.Publish(Kill(2, Start.AddMinutes(45)));
        replay.Feed.Publish(Kill(3, Start.AddMinutes(46)));
        var after = Restart(replay);
        var seen = new List<long>();
        after.KillSeen += kill => seen.Add(kill.KillmailId);

        Assert.Equal(TimeSpan.Zero, await after.StepAsync(default));
        Assert.Equal(saved with { State = "Catching up" }, after.Diagnostics().R2z2);
        Assert.Equal([2L], seen);
        Assert.Equal([1L, 2L], after.Threats.Recent(Start).Select(kill => kill.KillmailId));
        Assert.Equal(TimeSpan.Zero, await after.StepAsync(default));
        Assert.Equal(TimeSpan.FromSeconds(30), await after.StepAsync(default));
        Assert.Equal([2L, 3L], seen);
        Assert.Equal(replay.Time.GetUtcNow().UtcDateTime, after.CoveredThrough(ReplayEngine.Tama, Start));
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
            Assert.Equal(new("Catching up", Start), resumed.Diagnostics().R2z2);
            replay.Time.Advance(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(TimeSpan.FromSeconds(30), await resumed.StepAsync(default));
        Assert.Equal(new("Catching up", Start), resumed.Diagnostics().R2z2);
        Assert.Equal(0, resumed.KillsSeen);

        replay.Time.Advance(TimeSpan.FromSeconds(30));
        var now = replay.Time.GetUtcNow().UtcDateTime;
        replay.Feed.Publish(Kill(3, now));
        var after = Restart(replay);
        Assert.Equal(TimeSpan.Zero, await after.StepAsync(default));
        Assert.Equal(3, Assert.Single(after.Threats.Recent(Start)).KillmailId);
        Assert.Null(after.CoveredThrough(ReplayEngine.Tama, Start));
        Assert.Equal(TimeSpan.FromSeconds(30), await after.StepAsync(default));
        Assert.Equal(now, after.CoveredThrough(ReplayEngine.Tama, now.AddSeconds(-30)));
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
        Assert.Equal(new("Catching up", Start.AddMinutes(2)), feature.Diagnostics().R2z2);
        replay.Time.Advance(TimeSpan.FromSeconds(30));
        replay.Feed.ExpiredEntries = 0;
        Assert.Equal(TimeSpan.Zero, await feature.StepAsync(default));
        Assert.Equal(1, feature.KillsSeen);
        await feature.StepAsync(default);
        Assert.Equal(Start.AddMinutes(3), feature.CoveredThrough(ReplayEngine.Tama, Start));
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
        Assert.Equal("Off", feed.Diagnostics().R2z2.State);

        replay.Time.Advance(TimeSpan.FromMinutes(2));
        var now = replay.Time.GetUtcNow().UtcDateTime;
        replay.Feed.Publish(Kill(1, now));
        replay.Get<SettingsStore>().Update(c => c.Killfeed = true);
        Assert.Equal(TimeSpan.Zero, await feed.StepAsync(default));
        Assert.Equal(new("Catching up", Start), feed.Diagnostics().R2z2);
        await feed.StepAsync(default);
        Assert.Equal(now, feed.CoveredThrough(ReplayEngine.Tama, Start));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneSourceCanCarryContinuousCoverageWithoutBackfill(bool r2z2Down)
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feed = replay.Killfeed;
        await feed.StepAsync(default);
        await feed.StepEveKillAsync(default);
        replay.Feed.BackingOff = r2z2Down;
        replay.EveKill.BackingOff = !r2z2Down;
        var now = Start.AddMinutes(15);
        replay.Time.SetUtcNow(now);
        await feed.StepAsync(default);
        await feed.StepEveKillAsync(default);
        await feed.StepBackfillAsync(default);

        Assert.True(feed.Covers([ReplayEngine.Tama, ReplayEngine.Jita], Start, now));
        Assert.Empty(replay.History.Requests);
    }

    [Fact]
    public async Task MissedWindowBackfillsRouteDetourAndNearbySystemsIndependently()
    {
        const long route = ReplayEngine.Jita, detour = ReplayEngine.Okkamon, nearby = ReplayEngine.Tama;
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(nearby, 1);
        var feed = replay.Killfeed;
        feed.BackfillRouteSystems = () => [route, detour];
        await feed.StepAsync(default);
        await feed.StepEveKillAsync(default);
        replay.Feed.BackingOff = replay.EveKill.BackingOff = true;
        replay.Time.SetUtcNow(Start.AddMinutes(1));
        await feed.StepAsync(default);
        await feed.StepEveKillAsync(default);
        Assert.False(feed.Covers([nearby], Start, Start.AddMinutes(1)));

        // R2Z2 has an unreadable entry and EVE-KILL has lost a sequence.
        replay.Feed.BackingOff = replay.EveKill.BackingOff = false;
        replay.Feed.Publish(new LiveKill { KillmailId = 99 });
        replay.EveKill.Publish(Kill(100, Start.AddSeconds(90)));
        replay.EveKill.Publish(Kill(101, Start.AddMinutes(2)));
        replay.EveKill.ExpiredEntries = 1;
        var recovered = Start.AddMinutes(3);
        replay.Time.SetUtcNow(recovered);
        await feed.StepAsync(default);
        await feed.StepAsync(default);
        await feed.StepEveKillAsync(default);
        Assert.False(feed.Covers([route, detour, nearby], Start, recovered));
        await feed.StepBackfillAsync(default);
        Assert.Empty(replay.History.Requests);

        var caughtUp = recovered.AddMinutes(5);
        replay.Time.SetUtcNow(caughtUp);
        await feed.StepEveKillAsync(default);
        replay.History.Kills = system => system == detour ? null : system == nearby
            ? [Kill(100, Start.AddSeconds(90)), Kill(101, Start.AddMinutes(2))] : [];
        await feed.StepBackfillAsync(default);
        Assert.True(feed.Covers([route], Start, caughtUp));
        Assert.False(feed.Covers([detour, nearby], Start, caughtUp));
        await feed.StepBackfillAsync(default);
        await feed.StepBackfillAsync(default);
        Assert.True(feed.Covers([route, nearby], Start, caughtUp));
        Assert.False(feed.Covers([detour], Start, caughtUp));
        Assert.All(replay.History.Requests, request => Assert.Equal((Start, recovered), (request.From, request.Through)));
        Assert.Equal([route, detour, nearby], replay.History.Requests.Select(request => request.System));
        Assert.Equal([100L, 101L], feed.Threats.Recent(Start).Select(kill => kill.KillmailId));

        var restarted = Restart(replay);
        restarted.BackfillRouteSystems = () => [route, detour];
        replay.History.Kills = _ => [];
        await restarted.StepEveKillAsync(default);
        Assert.Equal(3, replay.EveKill.LastCursor);
        await restarted.StepBackfillAsync(default);
        Assert.True(restarted.Covers([route, detour, nearby], Start, caughtUp));
        Assert.Equal((detour, Start, recovered), replay.History.Requests.Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateAcrossSourcesKeepsEarliestObservationAndCombinesGateEvidence(bool hasPosition)
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feed = replay.Killfeed;
        var seen = new List<long>();
        feed.KillSeen += kill => seen.Add(kill.KillmailId);
        await feed.StepAsync(default);
        await feed.StepEveKillAsync(default);
        var first = Kill(42, Start);
        first.Zkb = null;
        if (hasPosition)
            first.Esi!.Victim = new() { Position = new(100_010_000, 200_000_000, 300_000_000) };
        replay.EveKill.Publish(first);
        replay.Feed.Publish(Kill(42, Start));
        replay.Time.SetUtcNow(Start.AddSeconds(6));
        await feed.StepEveKillAsync(default);
        Assert.Equal(hasPosition ? (long?)ReplayEngine.TamaNourvukaikenGate : null,
            Assert.Single(feed.Threats.Recent(Start)).GateId);
        replay.Time.SetUtcNow(Start.AddSeconds(12));
        await feed.StepAsync(default);

        var evidence = Assert.Single(feed.Threats.Recent(Start));
        Assert.Equal(ReplayEngine.TamaNourvukaikenGate, evidence.GateId);
        Assert.Equal(Start.AddSeconds(6), evidence.Received);
        Assert.Equal([42L], seen);
        Assert.Equal(1, feed.KillsSeen);
    }

    private static LiveKill Kill(long id, DateTime at) => new()
    {
        KillmailId = id,
        Esi = new() { SolarSystemId = ReplayEngine.Tama, KillmailTime = at },
        Zkb = new() { LocationId = ReplayEngine.TamaNourvukaikenGate }
    };

    private static KillfeedFeature Restart(ReplayEngine replay) =>
        new(replay.Feed, replay.Get<SettingsStore>(), replay.Get<AlertBus>(), replay.Pilot,
            NullLogger<KillfeedFeature>.Instance, replay.Time, options: replay.Get<ComputerOptions>(), eveKill: replay.EveKill, history: replay.History);
}
