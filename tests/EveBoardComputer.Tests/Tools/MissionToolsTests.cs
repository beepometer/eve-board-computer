using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class MissionToolsTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(9)]
    public async Task PlanMission_RejectsOutOfRangeLevelsBeforeLookup(int level)
    {
        var result = await MissionTools.PlanMission(null!, "Gone Berserk", level);

        Assert.Equal("Invalid parameter: Mission level must be 1–5.", result);
    }

    private const string Wikitext = """
        {{Missiondetails
        |Level=2
        |EWAR= Corpii Collector (Tracking Disruptor). Starbase Stasis Tower (Web)
        }}
        '''Blitz: Destroy Stasis Tower, every trigger, then final cruiser.'''

        === Single Pocket ===
        {{NPCTableHead|Initial Group, Auto-aggro}}
        {{NPCTableRow|Frigate|4|Corpii Diviner}}
        {{NPCTableRow|Destroyer|1|Corpior Visionary|trigger= Spawns reinforcement 1}}
        {{NPCTableRow|Tower|1|Starbase Stasis Tower|ewar= Web}}
        |}

        {{NPCTableHead|Reinforcement 1, Three Groups}}
        {{NPCTableSeparator|Group 1}}
        {{NPCTableRow|Frigate|2|Corpii Collector|ewar= TD}}
        {{NPCTableRow|Cruiser|1|Corpum Shadow Sage|note= Mission objective}}
        |}
        """;

    [Fact]
    public void WikiTables_BecomeWavesWithTriggersAndEwar()
    {
        var plan = MissionPlan.Parse("The Blockade (Blood Raiders) (Level 2)", Wikitext);
        Assert.Equal(2, plan.Waves.Count);
        Assert.Equal(("Single Pocket", "Initial Group, Auto-aggro"), (plan.Waves[0].Pocket, plan.Waves[0].Title));
        Assert.Equal(new MissionPlan.Row("Frigate", 4, "Corpii Diviner", null, null, null), plan.Waves[0].Rows[0]);
        Assert.Equal("Spawns reinforcement 1", plan.Waves[0].Rows[1].Trigger);
        Assert.Equal("TD", plan.Waves[1].Rows[0].Ewar);
        Assert.Equal("Mission objective", plan.Waves[1].Rows[1].Note);
        Assert.Equal("Destroy Stasis Tower, every trigger, then final cruiser.", plan.Blitz);
        Assert.StartsWith("Corpii Collector", plan.Ewar);
        Assert.Equal("https://wiki.eveuniversity.org/The_Blockade_%28Blood_Raiders%29_%28Level_2%29", plan.Url);
    }

    [Theory]
    [InlineData("?", "Known NPC", true)]
    [InlineData("2", "Missing NPC", true)]
    [InlineData("2", "Known NPC/Missing", true)]
    [InlineData("2", "Known NPC", false)]
    public void MissionSafety_RequiresResolvedCountsAndStats(string count, string name, bool partial)
    {
        var plan = MissionPlan.Parse("Test", $"{{{{NPCTableHead|Wave}}}}\n{{{{NPCTableRow|Frigate|{count}|{name}}}}}");
        var known = new NpcInfo(1, "Known NPC", "Frigate", [5, 0, 0, 0], 0, 0, 0, 0,
            [10, 10, 10], [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]], false, false, false, false, 0);
        var catalog = new NpcCatalog { ByName = { [known.Name] = known } };

        var result = JsonSerializer.SerializeToElement(MissionPlan.AssessWaves(plan, catalog, _ => (100, 50),
            100, [1, 0, 0, 0]), CompactJson.Options);
        var wave = result.GetProperty("waves")[0];
        Assert.Equal(partial, wave.GetProperty("partial").GetBoolean());
        Assert.Equal(!partial, wave.TryGetProperty("verdict", out var verdict));
        Assert.Equal(!partial, result.TryGetProperty("most_likely_trouble", out _));
        if (!partial) Assert.Equal("your repairs hold", verdict.GetString());
        Assert.Single(wave.GetProperty("npcs").EnumerateArray());
    }

    [Fact]
    public void WaveSurvivalUsesItsOwnDamageMix()
    {
        var plan = MissionPlan.Parse("Test", """
            {{NPCTableHead|EM wave}}
            {{NPCTableRow|Cruiser|1|EM Cruiser}}
            {{NPCTableHead|Explosive wave}}
            {{NPCTableRow|Cruiser|1|Explosive Cruiser}}
            """);
        var em = new NpcInfo(1, "EM Cruiser", "Cruiser", [300, 0, 0, 0], 0, 0, 0, 0,
            [1000, 1000, 1000], [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]], false, false, false, false, 0);
        var explosive = em with { TypeId = 2, Name = "Explosive Cruiser", Damage = [0, 0, 0, 100] };
        var catalog = new NpcCatalog { ByName = { [em.Name] = em, [explosive.Name] = explosive } };
        (double Ehp, double Reps) Tank(double[] weights)
        {
            var resonance = weights[0] * 0.1 + weights[3];
            return (1000 / resonance, 50 / resonance);
        }

        var result = JsonSerializer.SerializeToElement(MissionPlan.AssessWaves(plan, catalog, Tank,
            100, [1, 0, 0, 0]), CompactJson.Options);
        var waves = result.GetProperty("waves");
        Assert.Equal("your repairs hold", waves[0].GetProperty("verdict").GetString());
        Assert.StartsWith("dangerous", waves[1].GetProperty("verdict").GetString());
        Assert.Equal(20, waves[1].GetProperty("tank_lasts_s").GetDouble());
        Assert.True(result.GetProperty("your_fit").GetProperty("repairs_ehp_per_s").GetDouble() > 100);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void MissionSummaryStatesWhenRepairsHoldInEveryWave(double dps)
    {
        var plan = MissionPlan.Parse("Test", "{{NPCTableHead|Wave}}\n{{NPCTableRow|Frigate|1|NPC}}");
        var npc = new NpcInfo(1, "NPC", "Frigate", [5, 0, 0, 0], 0, 0, 0, 0,
            [10, 10, 10], [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]], false, false, false, false, 0);
        var catalog = new NpcCatalog { ByName = { [npc.Name] = npc } };

        var result = JsonSerializer.SerializeToElement(MissionPlan.AssessWaves(plan, catalog, _ => (100, 50),
            dps, [1, 0, 0, 0]), CompactJson.Options);

        Assert.Equal("Your repairs hold in every wave.", result.GetProperty("most_likely_trouble").GetString());
    }

    [Theory]
    [InlineData("4", 4, null)]
    [InlineData("2-3", 2, 3)]
    [InlineData("3 - 4", 3, 4)]
    [InlineData("2- 3", 2, 3)]
    [InlineData("0-1", 0, 1)]
    [InlineData("1+", 1, null)]
    [InlineData("3?", 3, null)]
    public void WikiCounts_KeepRanges(string cell, int low, int? high)
        => Assert.Equal<(int, int?)?>((low, high), MissionPlan.ParseCount(cell));

    [Theory]
    [InlineData("?")]
    [InlineData("")]
    [InlineData("few")]
    public void WikiCounts_Unknown_AreNull(string cell) => Assert.Null(MissionPlan.ParseCount(cell));

    [Fact]
    public void RangedCounts_AreKeptAsTheirMiddle()
    {
        // About one row in eight of the wiki's tables gives a range; those rows used to be dropped
        var plan = MissionPlan.Parse("Test (Angel Cartel)", """
            === Pocket ===
            {{NPCTableHead|Group 1}}
            {{NPCTableRow|Frigate|2-3|Gistii Hunter/Ambusher}}
            {{NPCTableRow|Cruiser|1|Gistum Breaker}}
            {{NPCTableRow|Frigate|?|Gistii Rogue}}
            |}
            """);
        var rows = plan.Waves[0].Rows;
        Assert.Equal(3, rows.Count);
        Assert.Null(rows[2].Expected);
        Assert.Equal(((int?)2, (int?)3, (double?)2.5, "2–3"), (rows[0].Count, rows[0].Max, rows[0].Expected, rows[0].CountText));
        var wave = Assert.Single(EveBoardComputer.Services.MissionService.Waves(plan));
        Assert.Equal("2–3 Gistii Hunter/Ambusher, 1 Gistum Breaker, ? Gistii Rogue", wave.Summary);

    }

    [Theory]
    [InlineData("Gist Commander/General/War General", "Gist Commander|Gist General|Gist War General")]
    [InlineData("Gistatis Tribuni/Praefectus", "Gistatis Tribuni|Gistatis Praefectus")]
    [InlineData("Angel Webifier/Viper", "Angel Webifier|Angel Viper")]
    [InlineData("Corpii Diviner", "Corpii Diviner")]
    public void OneOfSeveral_IsExpandedToTheRealNames(string row, string expected)
        => Assert.Equal(expected, string.Join("|", MissionPlan.Variants(row)));

    [Fact]
    public void MissionTrigger_AdvancesOnlyWhenConfirmed()
    {
        var flat = new[] { new[] { 1.0, 1, 1, 1 }, new[] { 1.0, 1, 1, 1 }, new[] { 1.0, 1, 1, 1 } };
        var visionary = new NpcInfo(1, "Corpior Visionary", "Destroyer", [5, 5, 0, 0], 10_000, 3000, 300, 60, [200, 200, 200], flat, false, false, false, false, 0);
        var f = new FightState
        {
            Ship = new FightState.ShipProfile("Confessor", 500, 1000, 900, 30, 0, 5),
            Npcs = n => n == visionary.Name ? visionary : null
        };
        f.SetMission("The Blockade", [new("Initial Group", "Corpior Visionary", "4 Corpii Diviner, 1 Corpior Visionary"), new("Reinforcement 1", "Corpum Shadow Sage", "2 Corpii Collector, 1 Corpum Shadow Sage")]);
        var t0 = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        List<FightState.Call> calls = [];
        for (var i = 0; i < 6; i++)
            calls.AddRange(f.Feed($"[ {t0.AddSeconds(i):yyyy.MM.dd HH:mm:ss} ] (combat) 120 to Corpior Visionary - Small Focused Pulse Laser II - Hits", t0.AddSeconds(i)));
        Assert.DoesNotContain(calls, c => c.Rule == "fight.trigger");
        var first = f.TrackedMission()!;
        Assert.Equal(visionary.Name, first.Next?.Trigger);
        Assert.True(f.AdvanceMission(first.Revision));
        var next = f.TrackedMission()!;
        Assert.Equal("Corpum Shadow Sage", next.Next?.Trigger);
        Assert.False(f.AdvanceMission(first.Revision));
        Assert.False(f.StopMission(first.Revision));
        Assert.True(f.AdvanceMission(next.Revision));
        var complete = f.TrackedMission()!;
        Assert.Null(complete.Next);
        Assert.True(f.StopMission(complete.Revision));
        Assert.Null(f.TrackedMission());
    }
}
