using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Sde;

public class SkillMathTests
{
    [Theory]
    [InlineData(1, 1, 250)]
    [InlineData(1, 2, 1415)]
    [InlineData(1, 3, 8000)]
    [InlineData(1, 4, 45255)]
    [InlineData(1, 5, 256000)]
    [InlineData(3, 5, 768000)]
    [InlineData(8, 5, 2048000)]
    public void SpForLevel_MatchesGameTable(int rank, int level, long expected)
        => Assert.Equal(expected, SkillPlanner.SpForLevel(rank, level));

    [Fact]
    public void SpPerMinute_AlphaIsHalf()
    {
        var attrs = new TrainingAttributes(17, 17, 17, 26, 23);
        var skill = new SdeSkill(1, 167, 168); // perception / willpower
        Assert.Equal(37.5, SkillPlanner.SpPerMinute(attrs, skill, alpha: false));
        Assert.Equal(18.75, SkillPlanner.SpPerMinute(attrs, skill, alpha: true));
    }

    [Fact]
    public void Plan_OrdersPrerequisitesAndMarksOmegaOnly()
    {
        var sde = new SdeLite
        {
            Types = { [1] = new("Base", 0, true, null), [2] = new("Advanced", 0, true, null), [100] = new("Ship", 0, true, null) },
            Skills = { [1] = new(1, 167, 168), [2] = new(2, 167, 168) },
            Requirements = { [2] = [new SdeReq(1, 3)], [100] = [new SdeReq(2, 2)] },
            AlphaCaps = { [1] = 4 } // skill 2 is Omega-only
        };
        sde.Index();
        var planner = new SkillPlanner(sde);
        var me = new SkillLevels(new() { [1] = 1 }, new() { [1] = 1 }, new() { [1] = 250 });

        var needed = planner.RequiredSkills(100);
        var steps = planner.Plan(needed, me, new TrainingAttributes(17, 17, 17, 20, 20));

        Assert.Equal(["Base 2", "Base 3", "Advanced 1", "Advanced 2"], steps.Select(s => $"{s.Skill} {s.Level}"));
        Assert.Equal(1415 - 250, steps[0].Sp);
        Assert.False(steps[0].OmegaOnly);
        Assert.True(steps[2].OmegaOnly);
        Assert.Null(steps[2].AlphaMinutes);
    }

    [Fact]
    public void MissingFor_SeparatesCappedFromUntrained()
    {
        var sde = new SdeLite
        {
            Types = { [10] = new("Destroyer Skill", 0, true, null), [200] = new("T3D", 0, true, null) },
            Skills = { [10] = new(3, 167, 168) },
            Requirements = { [200] = [new SdeReq(10, 1)] }
        };
        var planner = new SkillPlanner(sde);
        var alphaVet = new SkillLevels(new() { [10] = 5 }, new() { [10] = 0 }, new() { [10] = 768000 });

        var missing = Assert.Single(planner.MissingFor(200, alphaVet));
        Assert.Equal(5, missing.Trained);
        Assert.Equal(0, missing.Active);
    }

    [Theory]
    [InlineData("Drones 5", "Drones", 5)]
    [InlineData("Amarr Cruiser IV", "Amarr Cruiser", 4)]
    [InlineData("Heavy Pulse Laser II", "Heavy Pulse Laser", 2)]
    [InlineData("Gnosis", "Gnosis", null)]
    public void SplitLevel_ReadsTrailingLevel(string raw, string text, int? level)
        => Assert.Equal((text, level), StrategyTools.SplitLevel(raw));
}

/// <summary>Checks against the real SDE when it is installed (skipped otherwise).</summary>
public class RealSdeTests
{
    private static readonly string Zip = TestData.SdeZip;
    private static readonly Lazy<SdeLite?> Data = new(() =>
    {
        if (!File.Exists(Zip)) return null;
        var d = SdeService.BuildFromZip(Zip, CancellationToken.None);
        d.Index();
        return d;
    });

    [Fact]
    public void RealSde_KnownFacts()
    {
        var sde = Data.Value;
        if (sde is null) return; // SDE not installed on this machine

        var planner = new SkillPlanner(sde);
        Assert.Equal("Connections", sde.Types[3359].Name);
        Assert.Equal("Diplomacy", sde.Types[3357].Name);
        Assert.Contains("Security", sde.Divisions.Values);
        Assert.Contains("Distribution", sde.Divisions.Values);
        Assert.Contains("Mining", sde.Divisions.Values);

        var confessor = planner.FindType("Confessor")!.Value.Id;
        Assert.Contains(planner.RequiredSkills(confessor).Keys, s => sde.Types[s].Name == "Amarr Tactical Destroyer");
        Assert.Equal(0, planner.AlphaCap(sde.TypeByName["Amarr Tactical Destroyer"]));
        Assert.True(planner.AlphaCap(sde.TypeByName["Amarr Destroyer"]) >= 1);

        // Amarr is 9 jumps from Jita on the safe route? It is 11 on the shortest (any-sec) route ESI gives.
        var amarr = sde.SystemByName["Amarr"];
        var jita = sde.SystemByName["Jita"];
        var any = Galaxy.Distances(sde, amarr, 50, highSecOnly: false);
        var safe = Galaxy.Distances(sde, amarr, 60, highSecOnly: true);
        Assert.Equal(11, any[jita]);
        Assert.True(safe[jita] >= any[jita]);
        Assert.True(sde.Agents.Count > 5000);
    }

    [Fact]
    public void RealSde_EveryGateLeadsWhereTheGateMapSays()
    {
        var sde = Data.Value;
        if (sde is null) return;

        Assert.True(sde.GateDestinations.Count > 10000);
        var jita = sde.SystemByName["Jita"];
        var perimeter = sde.SystemByName["Perimeter"];
        // Jita's gates lead to exactly its neighbours, and each gate is named after where it leads
        var jitaGates = new SdeTables(new SdeService(new SdeOptions { Path = Path.GetDirectoryName(Zip) },
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SdeService>.Instance))
            .Find("mapSolarSystems", jita)!.Value;
        var gateIds = SdeTables.Longs(jitaGates, "stargateIDs");
        Assert.Equal(sde.Gates[jita].Order(), gateIds.Select(g => sde.GateDestinations[g]).Distinct().Order());
        Assert.Contains("the Perimeter gate", gateIds.Select(sde.GateName));
        Assert.Contains(perimeter, sde.Gates[jita]);
        // Every gate leads to a known system, so every gate has a name
        Assert.All(sde.GateDestinations.Values, to => Assert.True(sde.Systems.ContainsKey(to)));
    }
}
