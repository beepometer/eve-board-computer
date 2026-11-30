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
    public void FollowedLogKeepsEntryRoomBoundariesHitTotalsAndUnknownMultiplicity()
    {
        var history = new AbyssHistory(Options);
        var map = Map();
        history.RememberFollowed(Pilot);
        var time = history.Observe(Pilot, "a", [
            Log(0, "Switched to Defense Mode"),
            Log(1, "You activated an Agitated Firestorm Filament for solo entry"),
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
        Assert.True(run.Solo);
        Assert.Equal(3, run.Rooms.Count);
        Assert.Equal(1, run.Rooms[0].MinimumCounts["Ephialtes Lancer"]);
        Assert.Equal(40, run.Rooms[0].DamageTaken);
        Assert.Equal(Start.AddSeconds(120), run.Rooms[0].End);
        Assert.Null(run.Rooms[1].MinHullPct);
        Assert.Equal(72, run.Rooms[1].MinArmorPct);
        Assert.Equal("pilot_anchor", run.Rooms[1].HpSource);
        Assert.Empty(history.Runs(Other));

        var local = AbyssHistory.Summarize([run], 2, "firestorm", Loadout, AbyssData.Family);
        Assert.Equal(1, local.Comparable);
        Assert.Equal(.95, local.Upper95!.Value, 8);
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
    public void RiskBoundUsesActualComparableStartsAndCountsUnknownEndsPessimistically()
    {
        Assert.Equal(.13910834, AbyssDecision.UpperLoss95(20, 0), 7);
        Assert.True(AbyssDecision.UpperLoss95(59, 0) < .05);
        Assert.True(AbyssDecision.UpperLoss95(58, 0) > .05);
        Assert.Equal(.237660915, AbyssDecision.UpperLoss95(18, 1), 7);
        Assert.Equal(1, AbyssDecision.UpperLoss95(3, 3));

        var run = new AbyssLogRun(Start, 2, "firestorm", Abyss, true, true, "defense", "unfinished",
            Start.AddSeconds(20), null, [], Loadout);
        var summary = AbyssHistory.Summarize([run, run with { Solo = null }, run with { Mode = null }],
            2, "firestorm", Loadout, AbyssData.Family);
        Assert.Equal(3, summary.Runs);
        Assert.Equal(3, summary.Comparable);
        Assert.Equal(2, summary.UncertainSetup);
        Assert.Equal(1, summary.Unfinished);
        Assert.Equal(1, summary.Upper95);
    }

    [Fact]
    public void HazardTakesPrecedenceAndOnlyPersonalBoundsCanPass()
    {
        var member = new AbyssMember(48234, 1);
        var npc = new AbyssNpc(48234, "Ephialtes Lancer", [0, 0, 100], [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]],
            0, 50, 0, 0, 0, 10000, 10000, [], [], []);
        var encounter = new AbyssEncounter(new("fixture", 2, "sleepers", 1, [member], Label: "Sleeper fixture"), [(npc, member)]);
        var witness = new AbyssSimulation.RoomResult(encounter, "ship_lost", 130, null, 0, 41, 0, [0, 0, 0],
            0, 0, [0, 0, 0, 0], "armor", 0, [], [], 0, 0, 0, 0, 0, 0, 0, 0, [], 40, 130);
        var failed = new AbyssScenario(50, new("ship_lost", 130, [witness], true));
        var tier = new AbyssTier(2, "unknown", "room_coverage", "risky", [], [], [], [failed]);
        var well = new AbyssPersonal(60, 60, 0, 0, .047, 0, 0, new Dictionary<string, int>());
        var danger = AbyssDecision.For(tier, well, .05);
        Assert.Equal("hazard", danger.Verdict);
        Assert.Equal("Sleeper fixture", danger.Room);
        Assert.Equal(40, danger.CapEmpty);
        Assert.Equal(130, danger.ArmorGone);
        var safe = tier with { Scenarios = [new(50, new("cleared", 800, [witness with { Outcome = "cleared", MinBuffer = 1 }], false))] };
        Assert.Equal("pass", AbyssDecision.For(safe, well, .05).Verdict);
        Assert.Equal("limited", AbyssDecision.For(safe, well with { Comparable = 0, Upper95 = null }, .05).Verdict);
        Assert.Equal(400, AbyssDecision.For(safe, well, .05).Margin);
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
