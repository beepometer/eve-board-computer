using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using System.Net;
using System.Text.Json;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed class KillfeedTests
{
    [Fact]
    public async Task ARunningR2z2ReaderRejoinsTheHeadAfterItsFrontierAgesOut()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feed = replay.Killfeed;
        await feed.StepAsync(default);
        replay.Feed.Publish(Kill(1, Start.AddSeconds(1)));
        replay.Time.Advance(TimeSpan.FromHours(2));
        var resumed = replay.Time.GetUtcNow().UtcDateTime;
        replay.Feed.Publish(Kill(2, resumed.AddSeconds(-1)));

        await feed.StepAsync(default);
        Assert.Equal("Live", feed.Diagnostics().R2z2.State);
        Assert.Equal(0, feed.KillsSeen);
        Assert.False(feed.CoversWatchedRoute([ReplayEngine.Tama], resumed.AddMinutes(-45), resumed.AddSeconds(-45)));

        replay.Time.Advance(TimeSpan.FromSeconds(1));
        replay.Feed.Publish(Kill(3, replay.Time.GetUtcNow().UtcDateTime));
        await feed.StepAsync(default);
        Assert.Equal(3, Assert.Single(feed.Threats.Recent(resumed)).KillmailId);
    }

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
        await before.FlushCheckpointAsync();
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
        await replay.Killfeed.FlushCheckpointAsync();
        replay.Feed.Publish(Kill(1, Start));
        replay.Feed.Publish(Kill(2, Start));
        replay.Feed.ExpiredEntries = 1;
        replay.Time.Advance(TimeSpan.FromMinutes(30));

        var resumed = Restart(replay);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(TimeSpan.FromSeconds(30), await resumed.StepAsync(default));
            Assert.Equal(new("Catching up", Start, new(0, null)), resumed.Diagnostics().R2z2);
            replay.Time.Advance(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(TimeSpan.FromSeconds(30), await resumed.StepAsync(default));
        Assert.Equal(new("Catching up", Start, new(0, null)), resumed.Diagnostics().R2z2);
        Assert.Equal(0, resumed.KillsSeen);

        await resumed.FlushCheckpointAsync();
        replay.Time.Advance(TimeSpan.FromSeconds(30));
        var now = replay.Time.GetUtcNow().UtcDateTime;
        replay.Feed.Publish(Kill(3, now));
        var after = Restart(replay);
        Assert.Equal(TimeSpan.Zero, await after.StepAsync(default));
        Assert.Equal(3, Assert.Single(after.Threats.Recent(Start)).KillmailId);
        Assert.Equal(Start, after.CoveredThrough(ReplayEngine.Tama, Start));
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
        Assert.Equal(new("Catching up", Start.AddMinutes(2), new(0, null)), feature.Diagnostics().R2z2);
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
        Assert.Equal(new("Catching up", Start, new(1, null)), feed.Diagnostics().R2z2);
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
        const long routeArea = 20000020, detourArea = 20000022, nearbyArea = 20000180, decoyArea = 20000021;
        const long decoy = ReplayEngine.Kedama, neighbour = ReplayEngine.Nourvukaiken, unrequested = ReplayEngine.Sujarento;
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        var map = ReplayEngine.Sde();
        map.Systems[decoy] = map.Systems[decoy] with { ConstellationId = decoyArea };
        map.Systems[detour] = map.Systems[detour] with { ConstellationId = detourArea };
        map.Index();
        replay.Pilot.SetSde(map);
        replay.Pilot.MoveTo(nearby, 0);
        var feed = replay.Killfeed;
        feed.BackfillRouteSystems = () => [route, detour, neighbour];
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
        replay.History.Kills = area => area == detourArea ? null : area == nearbyArea
            ? [Kill(100, Start.AddSeconds(90)), Kill(101, Start.AddMinutes(2))] : [];
        for (var i = 0; i < 4; i++) await feed.StepBackfillAsync(default);
        Assert.True(feed.Covers([route, nearby, neighbour, decoy, unrequested], Start, caughtUp));
        Assert.False(feed.Covers([detour], Start, caughtUp));
        Assert.All(replay.History.Requests, request => Assert.Equal((Start, recovered), (request.From, request.Through)));
        Assert.Equal([routeArea, decoyArea, detourArea, nearbyArea],
            replay.History.Requests.Select(request => request.Constellation).Order());
        Assert.Equal([100L, 101L], feed.Threats.Recent(Start).Select(kill => kill.KillmailId));

        await feed.FlushCheckpointAsync();
        var restarted = Restart(replay);
        restarted.BackfillRouteSystems = () => [route, detour];
        replay.History.Kills = _ => [];
        await restarted.StepEveKillAsync(default);
        Assert.Equal(3, replay.EveKill.LastCursor);
        await restarted.StepBackfillAsync(default);
        Assert.True(restarted.Covers([route, detour, nearby], Start, caughtUp));
        Assert.Equal((detourArea, Start, recovered), replay.History.Requests.Last());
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

    [Fact]
    public async Task ACurrentHeadDoesNotCreditDelayedKillsWithoutAKillTimeWatermark()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Feed.HasWatermark = replay.EveKill.HasWatermark = false;
        var feed = replay.Killfeed;
        await feed.StepAsync(default);
        await feed.StepEveKillAsync(default);
        replay.Time.Advance(TimeSpan.FromMinutes(2));
        await feed.StepAsync(default);
        await feed.StepEveKillAsync(default);

        Assert.Equal("Live", feed.Diagnostics().R2z2.State);
        Assert.Equal("Live", feed.Diagnostics().EveKill.State);
        Assert.Null(feed.CoveredThrough(ReplayEngine.Tama, Start));
        replay.EveKill.Publish(Kill(42, Start.AddMinutes(1)));
        await feed.StepEveKillAsync(default);
        Assert.Equal(1, feed.KillsSeen);
        Assert.False(feed.Covers([ReplayEngine.Tama], Start, Start.AddMinutes(1)));

        replay.Time.Advance(TimeSpan.FromMinutes(6));
        replay.History.Kills = _ => [Kill(42, Start.AddMinutes(1))];
        await feed.StepBackfillAsync(default);
        Assert.Equal(Start.AddMinutes(2), feed.CoveredThrough(ReplayEngine.Tama, Start));
    }

    [Fact]
    public async Task A404BehindTheHeadDoesNotExtendTheVerifiedWindowBeforeOrAfterSkip()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feed = replay.Killfeed;
        await feed.StepAsync(default);
        replay.Time.Advance(TimeSpan.FromSeconds(30));
        replay.Feed.Publish(Kill(42, Start));
        replay.Feed.ExpiredEntries = 1;
        await feed.StepAsync(default);
        Assert.Equal("Catching up", feed.Diagnostics().R2z2.State);
        Assert.Equal(Start, feed.CoveredThrough(ReplayEngine.Tama, Start));
        Assert.Equal(Start, feed.RouteCoveredThrough(ReplayEngine.Tama, Start));

        for (var i = 0; i < 6; i++)
        {
            replay.Time.Advance(TimeSpan.FromSeconds(30));
            await feed.StepAsync(default);
        }
        Assert.Equal(Start, feed.CoveredThrough(ReplayEngine.Tama, Start));
        var gapEnd = Start.AddMinutes(3);
        replay.Time.Advance(TimeSpan.FromMinutes(5));
        replay.History.Kills = _ => [Kill(42, Start)];
        await feed.StepBackfillAsync(default);
        Assert.Equal((20000180L, Start, gapEnd), replay.History.Requests[0]);
        Assert.True(feed.Covers([ReplayEngine.Tama], Start, gapEnd, requireLiveSource: false));
    }

    [Fact]
    public async Task EveKillProcessesValidRowsAfterMalformedRowsWithASequence()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var http = new MockHttpMessageHandler();
        http.QueueJsonResponse(new { latest = 1, data = Array.Empty<object>() });
        using var rows = JsonDocument.Parse("""
            {"latest":4,"data":[{"seq":2,"killmail_id":21,"data":"bad"},
              {"seq":3,"killmail_id":"bad"}, null,
              {"seq":4,"killmail_id":42,"data":{"killmail_id":42,"killmail_time":"2026-11-29T22:00:00Z",
              "solar_system_id":30002813,"attackers":[]}}]}
            """);
        http.QueueJsonResponse(rows.RootElement);
        http.QueueJsonResponse(new { latest = 4, data = Array.Empty<object>() });
        using var client = new HttpClient(http);
        var transport = new EveKillFeed(client, replay.Time);
        var feed = new KillfeedFeature(replay.Feed, replay.Get<SettingsStore>(), replay.Get<AlertBus>(), replay.Pilot,
            NullLogger<KillfeedFeature>.Instance, replay.Time, eveKill: transport);
        var ids = new List<long>();
        feed.KillSeen += kill => ids.Add(kill.KillmailId);
        await feed.StepEveKillAsync(default);
        await feed.StepEveKillAsync(default);
        await feed.StepEveKillAsync(default);
        Assert.Equal([42], ids);
        Assert.Contains("after=4", http.LastRequest.RequestUri!.Query);
        Assert.Null(feed.CoveredThrough(ReplayEngine.Tama, Start));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AQuietFeedKeepsKillTimeUnknownAndAnOlderKillStillArrives(bool eveKill, bool outage)
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Feed.HasWatermark = replay.EveKill.HasWatermark = false;
        replay.Feed.HeadBatchSize = 51;
        var feed = replay.Killfeed;
        var ids = new List<long>();
        feed.KillSeen += kill => ids.Add(kill.KillmailId);

        await DrainLiveAsync();
        Assert.Null(feed.RouteCoveredThrough(ReplayEngine.Tama, Start));
        var first = Start.AddSeconds(12);
        replay.Time.SetUtcNow(first);
        Publish(Kill(11, Start.AddSeconds(9)));
        await DrainLiveAsync();
        Assert.Equal(first, feed.RouteCoveredThrough(ReplayEngine.Tama, Start));
        var idle = Start.AddSeconds(24);
        replay.Time.SetUtcNow(idle);
        await DrainLiveAsync();
        Assert.Equal(eveKill ? idle : first, feed.RouteCoveredThrough(ReplayEngine.Tama, Start));
        Assert.Null(feed.CoveredThrough(ReplayEngine.Tama, Start));

        var delayed = Start.AddMinutes(2);
        if (!outage)
            for (var at = Start.AddSeconds(30); at < delayed; at = at.AddSeconds(6))
            {
                replay.Time.SetUtcNow(at);
                await DrainLiveAsync();
            }

        replay.Time.SetUtcNow(delayed);
        var oldKill = Start.AddSeconds(5);
        Publish(Kill(12, oldKill));
        await DrainLiveAsync();

        Assert.Equal([11, 12], ids);
        Assert.Contains(feed.Threats.Recent(Start), kill => kill.KillmailId == 12 && kill.Time == oldKill && kill.Received == delayed);
        Assert.Null(feed.CoveredThrough(ReplayEngine.Tama, Start));
        var beforeOutage = eveKill ? idle : first;
        Assert.Equal(outage ? beforeOutage : delayed, feed.RouteCoveredThrough(ReplayEngine.Tama, Start));
        Assert.Equal(!outage, feed.CoversRoute([ReplayEngine.Tama], Start, delayed));
        Assert.Equal(delayed, feed.RouteCoveredThrough(ReplayEngine.Tama, delayed));

        void Publish(LiveKill kill)
        {
            if (eveKill) replay.EveKill.Publish(kill);
            else replay.Feed.Publish(kill);
        }

        async Task DrainLiveAsync()
        {
            if (eveKill) await feed.StepEveKillAsync(default);
            else while (await feed.StepAsync(default) == TimeSpan.Zero) { }
        }
    }

    [Fact]
    public async Task APaginatedOrSkippedSequenceCannotCreditUnreadRowsAndHistoryRepairsTheGap()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        const long system = ReplayEngine.Tama;
        replay.Pilot.MoveTo(system, 5);
        replay.EveKill.HasWatermark = false;
        replay.EveKill.PageLimit = 1;
        var feed = replay.Killfeed;
        await feed.StepEveKillAsync(default);
        var first = Start.AddSeconds(6);
        replay.Time.SetUtcNow(first);
        replay.EveKill.Publish(Kill(1, Start));
        await feed.StepEveKillAsync(default);
        Assert.Equal(first, feed.RouteCoveredThrough(system, Start));

        replay.Time.SetUtcNow(Start.AddSeconds(9));
        replay.EveKill.ObservationLag = TimeSpan.FromMinutes(1);
        await feed.StepEveKillAsync(default);
        Assert.Equal(first, feed.RouteCoveredThrough(system, Start));
        replay.EveKill.ObservationLag = TimeSpan.Zero;

        replay.Time.SetUtcNow(Start.AddSeconds(12));
        replay.EveKill.Publish(Kill(2, Start.AddSeconds(6)));
        replay.EveKill.Publish(Kill(3, Start.AddSeconds(7)));
        Assert.Equal(TimeSpan.FromSeconds(1), await feed.StepEveKillAsync(default));
        Assert.Equal(first, feed.RouteCoveredThrough(system, Start));

        var drained = Start.AddSeconds(13);
        replay.Time.SetUtcNow(drained);
        await feed.StepEveKillAsync(default);
        Assert.Equal(drained, feed.RouteCoveredThrough(system, Start));

        replay.Time.SetUtcNow(Start.AddSeconds(20));
        var missed = Kill(4, Start.AddSeconds(14));
        replay.EveKill.Publish(missed);
        replay.EveKill.ExpiredEntries = 4;
        await feed.StepEveKillAsync(default);

        var resumed = Start.AddSeconds(26);
        replay.Time.SetUtcNow(resumed);
        replay.EveKill.Publish(Kill(5, Start.AddSeconds(18)));
        await feed.StepEveKillAsync(default);
        Assert.Equal(drained, feed.RouteCoveredThrough(system, Start));
        Assert.Equal(resumed, feed.RouteCoveredThrough(system, resumed));
        Assert.False(feed.CoversRoute([system], Start, resumed));

        replay.Time.SetUtcNow(Start.AddMinutes(7));
        replay.History.Kills = _ => [missed];
        await feed.StepBackfillAsync(default);
        Assert.True(feed.CoversRoute([system], Start, resumed, requireLiveSource: false));
        Assert.Contains(feed.Threats.Recent(Start), kill => kill.KillmailId == 4);
    }

    [Fact]
    public async Task QuietHeadPollsDoNotRewriteTheCheckpoint()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Feed.HasWatermark = false;
        await replay.Killfeed.StepAsync(default);
        await replay.Killfeed.FlushCheckpointAsync();
        var path = Path.Combine(replay.Get<ComputerOptions>().Folder, "killfeed-checkpoint.json");
        var stamp = File.GetLastWriteTimeUtc(path).AddMinutes(-10);
        File.SetLastWriteTimeUtc(path, stamp);
        stamp = File.GetLastWriteTimeUtc(path);
        replay.Time.Advance(TimeSpan.FromMinutes(1));
        await replay.Killfeed.StepAsync(default);
        await replay.Killfeed.FlushCheckpointAsync();
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task ReturningCampersAreRecognisedAtTheirGateAfterRestart()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feed = replay.Killfeed;
        await feed.StepAsync(default);
        for (var i = 1; i <= 2; i++)
        {
            var mail = Traveller(i, Start.AddMinutes(i));
            replay.Time.SetUtcNow(mail.Esi!.KillmailTime);
            replay.Feed.Publish(mail);
            await feed.StepAsync(default);
        }
        await feed.FlushCheckpointAsync();
        replay.Time.Advance(TimeSpan.FromDays(2));
        var later = replay.Time.GetUtcNow().UtcDateTime;
        var resumed = Restart(replay);
        await resumed.StepAsync(default);
        Assert.Empty(resumed.Threats.Camps(later));
        resumed.ProcessKill(Traveller(3, later));
        Assert.Contains("known campers", Assert.Single(resumed.Threats.Camps(later)).Reasons);
        var manual = KillfeedFeature.RouteField(replay.Get<HazardPriorStore>(), later);
        var recorded = Assert.Single(resumed.Threats.Recent(later)) with { KnownCampers = false };
        Assert.Contains("known campers", Assert.Single(manual.Camps([recorded], later)).Reasons);
        Assert.Equal(2, resumed.Threats.Checkpoint(later).History.Hours.Single(h => h.At == Start).Pilots);

        var other = Traveller(4, later);
        other.Zkb!.LocationId = 50000009;
        replay.Pilot.Now.Sde!.GateDestinations[50000009] = ReplayEngine.Kedama;
        resumed.ProcessKill(other);
        var gates = resumed.Threats.Camps(later).ToDictionary(c => c.GateId);
        Assert.DoesNotContain("known campers", gates[50000009].Reasons);
        Assert.True(gates[ReplayEngine.TamaNourvukaikenGate].Probability > gates[50000009].Probability);

        var stranger = Traveller(5, later.AddHours(2));
        stranger.Esi!.Attackers = [new() { CharacterId = 777 }];
        replay.Time.SetUtcNow(stranger.Esi.KillmailTime);
        resumed.ProcessKill(stranger);
        Assert.DoesNotContain("known campers", Assert.Single(resumed.Threats.Camps(stranger.Esi.KillmailTime)).Reasons);
        var expired = later.AddDays(6);
        replay.Time.SetUtcNow(expired);
        resumed.ProcessKill(Traveller(6, expired));
        Assert.DoesNotContain("known campers", Assert.Single(resumed.Threats.Camps(expired)).Reasons);

        static LiveKill Traveller(long id, DateTime at)
        {
            var mail = Kill(id, at);
            mail.Esi!.Victim = new() { CharacterId = 100 + id, ShipTypeId = 670 };
            mail.Esi.Attackers = [new() { CharacterId = 91 }, new() { CharacterId = 92 }];
            return mail;
        }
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
