using System.Net;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services.Abyss;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class AbyssEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("abyss-evidence-");
    private ComputerOptions Options => new() { DataPath = _temp.FullName };
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const long Pilot = 90000001, Other = 90000002, Hull = 34317, Abyss = 32000001;
    private const string Id = "0123456789abcdef01234567";

    public void Dispose() => _temp.Delete(recursive: true);

    private static SdeLite Map()
    {
        var map = new SdeLite { Build = 3754864 };
        map.Systems[1] = new("Normal", 0.5, 1, 2);
        map.Systems[Abyss] = new("AD001", -0.99, 12000001, 22000001);
        map.Types[Hull] = new("Confessor", 1305, true, null);
        map.Types[47763] = new("Calm Firestorm Filament", 1979, true, null);
        map.Types[670] = new("Capsule", 29, true, null);
        map.Types[48234] = new("Ephialtes Lancer", 1982, false, null);
        map.Types[48238] = new("Ephialtes Dissipator", 1982, false, null);
        map.Types[56347] = new("Elite Lucifer Dramiel", 1982, false, null);
        map.TypeLists[233] = new("Destroyers", [], [1305]);
        map.Index();
        return map;
    }

    private static string Log(int second, string text, string category = "notify") =>
        $"[ {Start.AddSeconds(second):yyyy.MM.dd HH:mm:ss} ] ({category}) {text}";

    private static AbyssLoadout Loadout => new("fixture", Hull, 3754864, "destroyer", "defense", [], [], []);

    [Fact]
    public void SampleFlushUpdatesOnlyItsRunAndRehydratesHistoricalReports()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        var firstSample = new AbyssReportSample(Start.AddSeconds(5), ShieldPct: 60);
        history.Observe(Pilot, "a", [Log(0, "You entered Abyssal Deadspace"),
            Log(30, "You successfully exited the Abyssal Deadspace")], map, Abyss, Start.AddSeconds(30));
        history.AppendReportSamples(Pilot, Start, [firstSample]);
        var oldPath = Assert.Single(Directory.GetFiles(Path.Combine(_temp.FullName, $"abyss-runs-{Pilot}"), "*.json"));
        File.SetLastWriteTimeUtc(oldPath, Start);
        var historical = File.ReadAllText(oldPath);

        var next = Start.AddSeconds(60);
        history.Observe(Pilot, "a", [Log(60, "You entered Abyssal Deadspace"),
            Log(90, "You successfully exited the Abyssal Deadspace")], map, Abyss, Start.AddSeconds(90));
        var sample = new AbyssReportSample(next.AddSeconds(5), ShieldPct: 75);
        history.AppendReportSamples(Pilot, next, [sample]);

        Assert.Equal(Start, File.GetLastWriteTimeUtc(oldPath));
        Assert.Equal(historical, File.ReadAllText(oldPath));
        var currentPath = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(oldPath)!, "*.json"), path => path != oldPath);
        using var stored = JsonDocument.Parse(File.ReadAllText(currentPath));
        Assert.Equal(1, stored.RootElement.GetProperty("ReportSamples").GetArrayLength());
        Assert.False(stored.RootElement.GetProperty("Report").TryGetProperty("Samples", out _));
        var runs = new AbyssHistory(Options).Runs(Pilot);
        Assert.Collection(runs, run => Assert.Equal(firstSample, Assert.Single(run.Report!.Samples)),
            run => Assert.Equal(sample, Assert.Single(run.Report!.Samples)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedHistoryReadPreservesFilesAndRetriesAfterRecovery(bool losses)
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.Observe(Pilot, "a", [Log(0, "You entered Abyssal Deadspace"),
            Log(30, "You successfully exited the Abyssal Deadspace")], map, Abyss, Start.AddSeconds(30));
        history.ObserveKill(Mail(1, Abyss, 48234), map, Pilot);
        var path = losses ? Path.Combine(_temp.FullName, "abyss-losses.json") :
            Assert.Single(Directory.GetFiles(Path.Combine(_temp.FullName, $"abyss-runs-{Pilot}"), "*.json"));
        var saved = File.ReadAllText(path);
        File.WriteAllText(path, "{");

        var restarted = new AbyssHistory(Options);
        void Observe()
        {
            if (losses) restarted.ObserveKill(Mail(2, Abyss, 48234), map, Pilot);
            else restarted.Observe(Pilot, "b", [Log(60, "You entered Abyssal Deadspace")], map, Abyss, Start.AddSeconds(60));
        }

        Assert.Throws<IOException>(Observe);
        Assert.Equal("{", File.ReadAllText(path));
        File.WriteAllText(path, saved);
        Observe();

        if (losses) Assert.Equal([1L, 2L], restarted.Losses("destroyer", Hull).Select(loss => loss.KillId).Order());
        else Assert.Equal([Start, Start.AddSeconds(60)], restarted.Runs(Pilot).Select(run => run.Start));
    }

    [Theory]
    [InlineData(0, "You entered Abyssal Deadspace")]
    [InlineData(4, "You entered Abyssal Deadspace")]
    [InlineData(0, "Jumping from Normal to AD001")]
    public void LateEntryRebasesInferredRunAndKeepsRoomEvidence(int second, string notice)
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        var inferred = Start.AddSeconds(4);
        history.TrackPosition(Pilot, map, Abyss, inferred);
        history.SaveFit(Pilot, inferred, Loadout);
        history.Observe(Pilot, "a", [Log(5, "10 from Ephialtes Lancer - Hits", "combat"),
            Log(15, "You jumped through the Transfer Conduit"), Log(16, "20 from Ephialtes Dissipator - Hits", "combat")],
            map, Abyss, Start.AddSeconds(16));
        var sample = new AbyssReportSample(Start.AddSeconds(17), ShieldPct: 60);
        history.AppendReportSamples(Pilot, inferred, [sample]);

        history.Observe(Pilot, "a", [Log(second, notice)], map, Abyss, Start.AddSeconds(18));
        var run = Assert.Single(new AbyssHistory(Options).Runs(Pilot));
        var entry = Start.AddSeconds(second);
        Assert.True(run.EntryMarked);
        Assert.Equal(entry, run.Start);
        Assert.Equal(Start.AddSeconds(16), run.LastEvidence);
        Assert.Equal(Loadout.Key, run.Fit?.Key);
        Assert.Equal(sample, Assert.Single(run.ReportSamples!));
        Assert.Collection(run.Rooms, first => Assert.Equal((1, entry, "entry_log", 10L),
                (first.Index, first.Start, first.StartSource, first.DamageTaken)),
            secondRoom => Assert.Equal((2, Start.AddSeconds(15), "transfer_log", 20L),
                (secondRoom.Index, secondRoom.Start, secondRoom.StartSource, secondRoom.DamageTaken)));
    }

    [Fact]
    public void LateEntryRecordsHitsBeforeInferredStartInSameBatch()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.TrackPosition(Pilot, map, Abyss, Start.AddSeconds(4));

        history.Observe(Pilot, "a", [Log(0, "You entered Abyssal Deadspace"),
            Log(2, "10 from Ephialtes Lancer - Hits", "combat")], map, Abyss, Start.AddSeconds(5));

        var run = Assert.Single(history.Runs(Pilot));
        var room = Assert.Single(run.Rooms);
        Assert.Equal((1, Start, 10L), (room.Index, room.Start, room.DamageTaken));
        Assert.Equal(1, room.MinimumCounts["Ephialtes Lancer"]);
        Assert.Equal(Start.AddSeconds(2), Assert.Single(run.ReportEvents!).At);
    }

    [Fact]
    public void PocketKillmailResolvesEntryWithoutAPocketPositionFix()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.Observe(Pilot, "a", [Log(0, "You entered Abyssal Deadspace")], map, 1, Start);
        Assert.Null(Assert.Single(history.Runs(Pilot)).SystemId);

        var kill = Mail(1, Abyss, 48234);
        history.ObserveKill(kill, map, Pilot);

        var run = Assert.Single(new AbyssHistory(Options).Runs(Pilot));
        Assert.Equal(("lost", Abyss, kill.Esi!.KillmailTime, kill.KillmailId),
            (run.Outcome, run.SystemId, run.End, run.LossKillmailId));
        Assert.Equal("killmail", run.Report!.Clock.EndSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PocketKillmailPrefersKnownSystemAndDoesNotGuessBetweenUnknownRuns(bool knownSystem)
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.Observe(Pilot, "a", [Log(0, "You entered Abyssal Deadspace")], map, 1, Start);
        history.MarkIdle(Pilot, Start.AddMinutes(20));
        var next = Start.AddSeconds(1201);
        history.Observe(Pilot, "a", [Log(1201, "You entered Abyssal Deadspace")], map, knownSystem ? Abyss : 1, next);
        var mail = new Killmail
        {
            KillmailId = 1, KillmailTime = next.AddSeconds(10), SolarSystemId = Abyss,
            Victim = new() { CharacterId = Pilot, ShipTypeId = Hull }
        };

        history.ObserveKill(mail, map, Pilot);

        Assert.Collection(history.Runs(Pilot), first => Assert.Null(first.LossKillmailId),
            second => Assert.Equal(knownSystem ? 1L : (long?)null, second.LossKillmailId));
    }

    [Fact]
    public void PositionExitBoundsEveryBackfilledHitInTheBatch()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.Observe(Pilot, "a", [Log(0, "Jumping from Normal to AD001")], map, Abyss, Start);
        var exit = Start.AddSeconds(120);
        history.TrackPosition(Pilot, map, 1, exit);

        history.Observe(Pilot, "a", [Log(119, "30 from Ephialtes Lancer - Hits", "combat"),
            Log(125, "90 from Ephialtes Lancer - Hits", "combat")], map, 1, Start.AddSeconds(126));
        var run = Assert.Single(history.Runs(Pilot));
        Assert.Equal(("position_exit", exit, Start.AddSeconds(119)), (run.ReportEndSource, run.End, run.LastEvidence));
        Assert.Equal(30, Assert.Single(run.Rooms).DamageTaken);
        Assert.Equal(30, run.Report!.Combat.LoggedDamageTaken);

        history.Observe(Pilot, "a", [Log(127, "You successfully exited the Abyssal Deadspace")], map, 1, Start.AddSeconds(127));
        run = Assert.Single(history.Runs(Pilot));
        Assert.Equal(("completed", Start.AddSeconds(127), 30L), (run.Outcome, run.End, run.Report!.Combat.LoggedDamageTaken));
    }

    [Fact]
    public void FollowedLogKeepsEntryRoomBoundariesHitTotalsAndUnknownMultiplicity()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.RememberFollowed(Pilot);
        var time = history.Observe(Pilot, "a", [
            Log(0, "Switched to Defense Mode"),
            Log(1, "You activated an Agitated Firestorm Filament for fleet entry"),
            Log(2, "Jumping from Normal to AD001"),
            Log(3, "20 from Ephialtes Lancer - Hits", "combat"),
            Log(3, "20 from Ephialtes Lancer - Hits", "combat"),
            Log(120, "You jumped through the Transfer Conduit")
        ], map, Abyss, Start.AddSeconds(120));
        Assert.Equal(Start.AddSeconds(2), time);
        history.SaveFit(Pilot, time!.Value, Loadout);
        history.SampleHp(Pilot, Start.AddSeconds(121), null, .72, null);
        history.SampleHp(Pilot, Start.AddSeconds(122), null, .79, null);

        // A restarted engine keeps the same run even when the log rotates.
        history = new AbyssHistory(Options);
        Assert.Equal(Pilot, history.FollowedPilot());
        history.Observe(Pilot, "b", [Log(124, "30 from Ephialtes Dissipator - Hits", "combat"),
            Log(240, "You jumped through the Transfer Conduit"),
            Log(320, "You successfully exited the Abyssal Deadspace")], map, 1, Start.AddSeconds(320));
        var run = Assert.Single(history.Runs(Pilot));
        Assert.Equal("completed", run.Outcome);
        Assert.Equal((2, "firestorm"), (run.Tier, run.Weather));
        Assert.True(run.FleetActivation);
        Assert.Null(run.Entrants);
        Assert.Null(run.Solo);
        Assert.Equal(3, run.Rooms.Count);
        Assert.Equal(1, run.Rooms[0].MinimumCounts["Ephialtes Lancer"]);
        Assert.Equal(40, run.Rooms[0].DamageTaken);
        Assert.Equal(Start.AddSeconds(120), run.Rooms[0].End);
        Assert.Null(run.Rooms[1].MinHullPct);
        Assert.Equal(72, run.Rooms[1].MinArmorPct);
        Assert.Equal("pilot_anchor", run.Rooms[1].HpSource);
        Assert.Empty(history.Runs(Other));
        Assert.Null(history.LastRun(Other));
        var last = Assert.IsType<AbyssRunReview>(history.LastRun(Pilot));
        Assert.Equal("completed", last.Outcome);
        Assert.Equal(318, last.ElapsedS);
        Assert.Equal([118d, 120d, 80d], last.Rooms.Select(r => r.ElapsedS!.Value));
        var missingConduits = AbyssRunReview.From(run with { Rooms = [run.Rooms[0] with { End = run.End }] });
        Assert.Equal(318, missingConduits.ElapsedS);
        Assert.Null(Assert.Single(missingConduits.Rooms).ElapsedS);
        var unmarked = AbyssRunReview.From(run with { EntryMarked = false, Outcome = "unfinished",
            Rooms = [run.Rooms[0] with { Index = 0 }, run.Rooms[1]] });
        Assert.Equal("end_unobserved", unmarked.Outcome);
        Assert.Null(unmarked.ElapsedS);
        Assert.Null(unmarked.Rooms[0].Room);
        Assert.All(unmarked.Rooms, room => Assert.Null(room.ElapsedS));

        var local = AbyssHistory.Summarize([run], 2, "firestorm", Loadout, AbyssData.Family);
        Assert.Equal(0, local.Comparable);
        Assert.Equal(1, local.OccupancyUnknown);
        Assert.Equal(1, local.Outcomes["completed"]);
        Assert.Equal(1, local.FirstRoomTypes["sleepers"]);
        Assert.Equal(0, AbyssHistory.Summarize([run], 2, "firestorm", Loadout with { Key = "changed" },
            AbyssData.Family).Comparable);
    }

    [Fact]
    public void KillmailRecordsNpcParticipantsAndMatchesAnActualUnfinishedEntry()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.Observe(Pilot, "a", [Log(1, "You activated an Agitated Firestorm Filament for solo entry"),
            Log(2, "Jumping from Normal to AD001")], map, Abyss, Start.AddSeconds(2));
        history.ObserveKill(Mail(1, 1, 48234), map, Pilot); // outside Abyss
        history.ObserveKill(Mail(2, Abyss, 48234, hull: 670), map, Pilot); // pod
        history.ObserveKill(Mail(3, Abyss, 47465), map, Other); // environmental, not NPC participant evidence
        var kill = Mail(4, Abyss, 48234, secondNpc: 48238);
        history.ObserveKill(kill, map, Pilot);
        history.ObserveKill(kill, map, Pilot);
        var loss = Assert.Single(history.Losses("destroyer", Hull));
        Assert.Equal(new long[] { 48234, 48238 }, loss.Npcs);
        Assert.Equal("CCP / zKillboard", loss.Source);
        var run = Assert.Single(history.Runs(Pilot));
        Assert.Equal("lost", run.Outcome);
        Assert.Equal(0, Assert.Single(run.Rooms).MinHullPct);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, null)]
    [InlineData(2, null)]
    public void PilotKillmailEnrichesAnExistingLossFromFilamentCargoDelta(int remaining, int? tier)
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.TrackPosition(Pilot, map, Abyss, Start);
        history.SaveFit(Pilot, Start, Loadout with { Cargo = new() { [47763] = 2 } });
        history.ObserveKill(Mail(4, Abyss, 48234), map, Pilot);
        var mail = new Killmail
        {
            KillmailId = 4, KillmailTime = Start.AddSeconds(60), SolarSystemId = Abyss, Attackers = [new() { ShipTypeId = 48234 }],
            Victim = new()
            {
                CharacterId = Pilot, ShipTypeId = Hull,
                Items = [new() { Flag = 5, ItemTypeId = 47763, QuantityDestroyed = remaining }]
            }
        };
        history.ObserveKill(mail, map, Pilot);
        var repaired = Assert.Single(history.Runs(Pilot));
        Assert.Equal(("lost", 4L, tier, tier is null ? null : "firestorm"),
            (repaired.Outcome, repaired.LossKillmailId, repaired.Tier, repaired.Weather));
        Assert.Equal(tier is null ? null : "cargo_delta", repaired.FilamentSource);
        Assert.False(repaired.EntryMarked);
        Assert.Null(repaired.Mode);
        Assert.Null(repaired.Fit!.Mode);
    }

    [Theory]
    [InlineData("Exotic")]
    [InlineData("Dark")]
    public void ActivationLabelsAPositionEntryEvenWhenTheLogArrivesAfterTheFirstHit(string weather)
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        var observed = Start.AddSeconds(4);
        history.Observe(Pilot, "a", [Log(5, "20 from Ephialtes Lancer - Hits", "combat")],
            map, Abyss, Start.AddSeconds(6), observed);
        history.Observe(Pilot, "a", [Log(2, $"You activated a Calm {weather} Filament")],
            map, Abyss, Start.AddSeconds(7), observed);

        var run = Assert.Single(history.Runs(Pilot));
        Assert.Equal((1, weather.ToLowerInvariant(), "activation_log"), (run.Tier, run.Weather, run.FilamentSource));
        Assert.False(run.EntryMarked);
        Assert.Equal(observed, run.Start);
        Assert.Equal(20, Assert.Single(run.Rooms).DamageTaken);
    }

    [Theory]
    [InlineData(true, 1198, false, "destroyed", "killmail")]
    [InlineData(false, 1198, false, null, null)]
    [InlineData(true, 1200, false, "timer_expired", "entry_clock")]
    [InlineData(false, 1200, false, "timer_expired", "observed_clock_lower_bound")]
    [InlineData(false, 1200, true, "destroyed", "killmail_final_blow")]
    public void LossClockDoesNotRoundUpOrOverrideAKnownFinisher(bool entryMarked, int seconds, bool finalBlow,
        string? cause, string? evidence)
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        if (entryMarked)
            history.Observe(Pilot, "a", [Log(0, "Jumping from Normal to AD001")], map, Abyss, Start);
        else
            history.TrackPosition(Pilot, map, Abyss, Start);
        history.ObserveKill(new Killmail
        {
            KillmailId = 4, KillmailTime = Start.AddSeconds(seconds), SolarSystemId = Abyss,
            Attackers = finalBlow ? [new() { ShipTypeId = 48234, FinalBlow = true }] : [],
            Victim = new() { CharacterId = Pilot, ShipTypeId = Hull }
        }, map, Pilot);
        Assert.Equal((cause, evidence), (history.LastRun(Pilot)!.LossCause, history.LastRun(Pilot)!.LossCauseEvidence));
    }

    [Fact]
    public void ResumingCombatWithKnownNpcsOrMeetingANewNpcMidFightDoesNotSplitTheRoom()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.Observe(Pilot, "a", [Log(0, "Jumping from Normal to AD001"),
            Log(1, "10 from Ephialtes Lancer - Hits", "combat"),
            Log(65, "10 from Ephialtes Lancer - Hits", "combat"),
            Log(80, "10 from Ephialtes Lancer - Hits", "combat"),
            Log(81, "10 from Ephialtes Dissipator - Hits", "combat")], map, Abyss, Start.AddSeconds(81));
        var room = Assert.Single(Assert.Single(history.Runs(Pilot)).Rooms);
        Assert.Equal(40, room.DamageTaken);
        Assert.Equal(2, room.MinimumCounts.Count);
    }

    [Fact]
    public void PendingSplitKeepsDamageAndHpSamplesAcrossAnEngineRestart()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.Observe(Pilot, "a", [Log(0, "Jumping from Normal to AD001"),
            Log(1, "10 from Ephialtes Lancer - Hits", "combat"),
            Log(65, "20 from Ephialtes Lancer - Hits", "combat")], map, Abyss, Start.AddSeconds(65));
        history.SampleHp(Pilot, Start.AddSeconds(65), null, .75, null);

        history = new AbyssHistory(Options);
        history.Observe(Pilot, "a", [Log(66, "30 from Ephialtes Dissipator - Hits", "combat")], map, Abyss, Start.AddSeconds(66));
        var rooms = Assert.Single(history.Runs(Pilot)).Rooms;
        Assert.Collection(rooms,
            r => Assert.Equal((10L, (double?)null), (r.DamageTaken, r.MinArmorPct)),
            r => Assert.Equal((50L, (double?)75, Start.AddSeconds(65)), (r.DamageTaken, r.MinArmorPct, r.Start)));
    }

    private static LiveKill Mail(long id, long system, long npc, long hull = Hull, long? secondNpc = null)
    {
        var attackers = new List<ZkillAttacker> { new() { ShipTypeId = npc } };
        if (secondNpc.HasValue) attackers.Add(new() { ShipTypeId = secondNpc });
        return new() { KillmailId = id, Esi = new()
        {
            KillmailTime = Start.AddSeconds(60), SolarSystemId = system, Attackers = attackers,
            Victim = new() { ShipTypeId = hull, CharacterId = Pilot }
        } };
    }

    [Fact]
    public void HistoryReportsRecordedOutcomesAndConfirmedMatchingSoloStartsSeparately()
    {
        var run = new AbyssLogRun(Start, 2, "firestorm", Abyss, true, true, "defense", "unfinished",
            Start.AddSeconds(20), null, [], Loadout);
        var confirmed = Loadout with { ChargeSnapshotAt = Start.AddSeconds(1) };
        var summary = AbyssHistory.Summarize([run with { Entrants = 1, FleetActivation = true, Fit = confirmed },
            run with { Solo = false, Outcome = "completed" }, run with { Entrants = 2, Mode = null, Outcome = "lost" }],
            2, "firestorm", Loadout, AbyssData.Family);
        Assert.Equal(3, summary.Runs);
        Assert.Equal(1, summary.Comparable);
        Assert.Equal(0, AbyssHistory.Summarize([run with { Entrants = 1 }], 2, "firestorm", Loadout, AbyssData.Family).Comparable);
        Assert.Equal(1, summary.OccupancyUnknown);
        Assert.Equal(1, summary.Outcomes["unfinished"]);
        Assert.Equal(1, summary.Outcomes["completed"]);
        Assert.Equal(1, summary.Outcomes["lost"]);
    }

    [Fact]
    public async Task PublicRosterLookupFiltersAndCachesNormalizedRows()
    {
        using var handler = new PublicHandler();
        using var http = new HttpClient(handler);
        var source = new AbyssTelemetry(http, Options, NullLogger<AbyssTelemetry>.Instance);
        var first = await source.LookupAsync(0, "firestorm", "destroyer", Map(), default);
        var second = await source.LookupAsync(0, "firestorm", "destroyer", Map(), default);
        Assert.Equal("fresh", first.Status);
        Assert.Equal("cached", second.Status);
        Assert.Equal(new[] { "/api/runs/25/1/133121", "/api/run/" + Id, "/api/eve/custom/abyss/stats" }, handler.Paths);
        Assert.True(second.EliteDramiel);
        var room = Assert.Single(Assert.Single(first.Runs).Rooms);
        Assert.Equal(56347, Assert.Single(room.Members).TypeId);
        Assert.DoesNotContain("raw-log-fixture", File.ReadAllText(Directory.GetFiles(
            Path.Combine(_temp.FullName, "abyss-telemetry")).Single()), StringComparison.Ordinal);
        using var invalid = JsonDocument.Parse(PublicHandler.Detail.Replace("\"testServer\":false", "\"testServer\":true"));
        Assert.Null(AbyssTelemetry.Normalize(invalid.RootElement, Id, 0, "firestorm", "destroyer", Map()));
    }

    private sealed class PublicHandler : HttpMessageHandler
    {
        public const string Detail = """
            {"ID":"0123456789abcdef01234567","tier":0,"weather":"Firestorm","shipTypeName":"Destroyers","testServer":false,
             "success":true,"runStartTime":"2025-01-01T00:00:00Z","runDurationSeconds":120,"weatherStrength":30,
             "rooms":[{"Duration":30,"Spawn":[{"Name":"Elite Lucifer Dramiel","NPC":true,"Count":1}]}],"combat_log":"raw-log-fixture"}
            """;
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var body = path switch
            {
                "/api/runs/25/1/133121" => """
                    {"runs":[{"ID":"0123456789abcdef01234567","tier":0,"weather":"Firestorm","shipTypeName":"Destroyers",
                    "testServer":false,"runDurationSeconds":120}]}
                    """,
                "/api/run/" + Id => Detail,
                "/api/eve/custom/abyss/stats" => """
                    {"tiers":{"tranquil":{"spawns":{"angelCartelExpedition":{"roomsCount":2,"minimumEnemiesPerRoom":1,
                     "maximumEnemiesPerRoom":1,"enemies":{"56347":{"min":1,"max":1,"count":2,"occurrence":2}}}}}}}
                    """,
                _ => throw new InvalidOperationException(path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
