using System.Text.Json;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Sde;

/// <summary>#36: sde-lite in a core part (loaded at start) and a tools part (loaded on first use).</summary>
public sealed class SdeSplitTests
{
    [Fact]
    public void ToolsProperties_StillWorkOnAnObjectBuiltInMemory()
    {
        var sde = new SdeLite
        {
            Missions = { [1] = new SdeMission("The Blockade", "kill", null, null, null, null, null, null, null, null, null, null) },
            Agents = [new SdeAgent(3, "Agent", 1000035, 60003760, 4, 22, 2, false)]
        };

        Assert.True(sde.ToolsLoaded);
        Assert.Equal("The Blockade", sde.Missions[1].Name);
        Assert.Same(sde.Tools.Agents, sde.Agents);
    }

    [Fact]
    public void CoreCache_DoesNotCarryTheToolsPart()
    {
        var sde = new SdeLite { Version = SdeLite.CurrentVersion, Types = { [587] = new SdeType("Rifter", 25, true, 27289) } };
        sde.TypeMaterials[587] = [new SdeMaterial(34, 100)];

        var json = JsonSerializer.Serialize(sde);
        Assert.Contains("Rifter", json);
        Assert.DoesNotContain("TypeMaterials", json);
        Assert.DoesNotContain("Missions", json);
        Assert.DoesNotContain("ToolsLoaded", json);

        var back = JsonSerializer.Deserialize<SdeLite>(json)!;
        Assert.False(back.ToolsLoaded);
        Assert.Equal("Rifter", back.Types[587].Name);
    }

    [Fact]
    public void ToolsPart_IsLoadedOnceOnFirstRead_EvenFromManyThreads()
    {
        var sde = new SdeLite();
        var loads = 0;
        sde.LoadToolsWith(() =>
        {
            Interlocked.Increment(ref loads);
            Thread.Sleep(50);
            return new SdeToolsPart { PortionSizes = { [34] = 100 } };
        });
        _ = sde.Types.Count; // core reads never load it
        Assert.Equal(0, loads);
        Assert.False(sde.ToolsLoaded);

        Parallel.For(0, 16, _ => Assert.Equal(100, sde.PortionSizes[34]));

        Assert.Equal(1, loads);
        Assert.True(sde.ToolsLoaded);
    }

    [Fact]
    public void ToolsPart_ThatFailsToLoad_IsTriedAgain()
    {
        var sde = new SdeLite();
        var tries = 0;
        sde.LoadToolsWith(() => ++tries == 1 ? throw new IOException("locked") : new SdeToolsPart());
        Assert.Throws<IOException>(() => sde.Missions);
        Assert.Empty(sde.Missions);
        Assert.Equal(2, tries);
    }

    [SdeFact]
    public async Task RealCache_LoadsTheCoreFirst_AndTheToolsPartOnFirstUse()
    {
        var folder = Path.GetDirectoryName(TestData.SdeZip)!;
        await new SdeService(new SdeOptions { Path = folder }, NullLogger<SdeService>.Instance).GetAsync(); // builds the cache if needed
        Assert.True(File.Exists(Path.Combine(folder, "sde-core.json.gz")));
        Assert.NotEmpty(Directory.EnumerateFiles(folder, "sde-tools-*.json.gz"));

        var sde = await new SdeService(new SdeOptions { Path = folder }, NullLogger<SdeService>.Instance).GetAsync();
        Assert.Equal(SdeLite.CurrentVersion, sde.Version);
        Assert.NotNull(sde.Source);
        Assert.False(sde.ToolsLoaded);
        Assert.True(sde.Systems.Count > 5000);
        Assert.True(sde.Types.Count > 10000);
        Assert.False(sde.ToolsLoaded);

        Assert.True(sde.Missions.Count > 1000);
        Assert.True(sde.ToolsLoaded);
        Assert.Equal(sde.Source, sde.Tools.Source);
        Assert.True(sde.Agents.Count > 1000);
        Assert.NotEmpty(sde.TypeMaterials);
        Assert.NotEmpty(sde.ManufacturedBy);
    }
}
