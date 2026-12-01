using System.Reflection;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tests.Services;

public sealed class MissionServiceTests
{
    /// <summary>An engine view that records FightMissionAsync calls (everything else is not used here).</summary>
    public class RecordingView : DispatchProxy
    {
        public List<(string Title, List<FightState.MissionWave>? Waves, long? CharacterId)> Armed { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IBoardComputerView.FightMissionAsync)) throw new NotSupportedException(method?.Name);
            var characterId = (long?)args![3];
            if (characterId is not null && characterId != 1)
                throw new EngineCharacterMismatchException("The board computer follows another pilot.");
            Armed.Add(((string)args[0]!, (List<FightState.MissionWave>?)args[1], characterId));
            return Task.CompletedTask;
        }
    }

    private static MissionService Service(IBoardComputerView? view)
    {
        var services = new ServiceCollection();
        if (view is not null) services.AddSingleton(view);
        return new MissionService(null!, null!, null!, null!, services.BuildServiceProvider());
    }

    [Fact]
    public void Waves_CarryTheTriggerAndWhatSpawns()
    {
        var plan = MissionTools.Parse("The Blockade (Guristas) (Level 4)", """
            == Pocket 1 ==
            {{NPCTableHead|Group 1}}
            {{NPCTableRow|Frigate|3|Pithi Destroyer}}
            {{NPCTableRow|Cruiser|1|Pith Commander/General|trigger=Spawns group 2}}
            """);
        var waves = MissionService.Waves(plan);
        var wave = Assert.Single(waves);
        Assert.Equal("Group 1", wave.Title);
        Assert.Equal("Pocket 1", wave.Pocket);
        Assert.Equal("Spawns group 2", wave.TriggerEffect);
        Assert.Equal("Pith Commander|Pith General", wave.TriggerName);
        Assert.Equal("3 Pithi Destroyer, 1 Pith Commander/General", wave.Summary);
    }

    [Fact]
    public async Task Preview_UsesTheResolvedPageAndRejectsTheWrongLevel()
    {
        const string wikitext = """
            {{Missiondetails
            |Level=4
            |Faction=Guristas
            }}
            === Single Pocket ===
            {{NPCTableHead|Group 1}}
            {{NPCTableRow|Cruiser|1|Pith Commander|trigger=Reinforcements}}
            """;
        using var handler = new MockHttpMessageHandler()
            .QueueJsonResponse(new { parse = new { title = "Mission", wikitext } })
            .QueueJsonResponse(new { parse = new { title = "Mission", wikitext } });
        var service = new MissionService(new Factory(handler), null!, null!, null!, null!);

        var plan = await service.PreviewAsync("Alias", 4, "Guristas", default);
        Assert.Equal("Mission (Guristas) (Level 4)", plan.Title);
        Assert.Equal("https://wiki.eveuniversity.org/Mission", plan.Url);
        Assert.Equal("Pith Commander", FightState.NextTrigger(MissionService.Waves(plan))?.Trigger);
        await Assert.ThrowsAsync<ArgumentException>(() => service.PreviewAsync("Alias", 3, "Guristas", default));
    }

    [Fact]
    public async Task PlanSkipsTheExactIndexAndListsOnlyVerifiedLevelFourVariants()
    {
        const string angel = "The Blockade (Angel Cartel) (Level 4)";
        const string sansha = "The Blockade (Sansha) (Level 4)";
        const string wrong = "The Blockade (Level 3)";
        const string noTables = "The Blockade (Serpentis) (Level 4)";
        string Wave(string faction) => "{{Missiondetails|Level=4|Faction=" + faction + "}}\n" +
            "{{NPCTableHead|Group 1}}\n{{NPCTableRow|Cruiser|1|Demo NPC}}";
        using var handler = new MockHttpMessageHandler()
            .QueueJsonResponse(new object[] { "The Blockade", new[] { "The Blockade", wrong, angel, sansha, noTables } })
            .QueueJsonResponse(new { parse = new { title = "The Blockade", wikitext = "[[" + angel + "]]" } })
            .QueueJsonResponse(new { parse = new { title = angel, wikitext = Wave("Angel Cartel") } })
            .QueueJsonResponse(new { parse = new { title = sansha, wikitext = Wave("Sansha") } })
            .QueueJsonResponse(new { parse = new { title = noTables, wikitext = "Mission index" } });
        var service = new MissionService(new Factory(handler), null!, null!, null!, null!);

        using var result = System.Text.Json.JsonDocument.Parse(await MissionTools.PlanMission(service, "The Blockade", 4));
        Assert.Equal("choose_variant", result.RootElement.GetProperty("status").GetString());
        Assert.Equal([angel, sansha], result.RootElement.GetProperty("variants").EnumerateArray()
            .Select(row => row.GetProperty("name").GetString()));
        Assert.DoesNotContain(handler.Requests, request => request.RequestUri!.Query.Contains("Level%203", StringComparison.Ordinal));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task TrackingDeclinedForAnotherPilotKeepsTheArmedMission()
    {
        var view = DispatchProxy.Create<IBoardComputerView, RecordingView>();
        var service = Service(view);
        List<FightState.MissionWave> waves = [new("Wave", null, "Ships")];
        Assert.True((await service.TryArmAsync("Alice mission", waves, default, 1)).Armed);

        var bob = await service.TryArmAsync("Bob mission", waves, default, 2);
        Assert.False(bob.Armed);
        Assert.Contains("another pilot", bob.Problem);
        var armed = Assert.Single(((RecordingView)(object)view).Armed);
        Assert.Equal("Alice mission", armed.Title);
        Assert.Equal(1L, armed.CharacterId);
    }

    [Fact]
    public async Task NoEngine_IsReportedNotThrown()
    {
        List<FightState.MissionWave> waves = [new("Wave", null, "Ships")];
        Assert.False((await Service(null).TryArmAsync("Mission", waves, default, 1)).Armed);
        // the MCP process with no engine answering (and none to start)
        var remote = new RemoteBoardComputer($"EveBoardComputer-test-{Guid.NewGuid():N}", startEngine: null);
        Assert.False((await Service(remote).TryArmAsync("Mission", waves, default, 1)).Armed);
    }
}
