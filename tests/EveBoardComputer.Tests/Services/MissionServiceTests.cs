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
        Assert.Equal("Pith Commander|Pith General", wave.TriggerName);
        Assert.Equal("3 Pithi Destroyer, 1 Pith Commander/General", wave.Summary);
    }

    [Fact]
    public async Task Clear_ArmsTheEngineThroughItsView()
    {
        var view = DispatchProxy.Create<IBoardComputerView, RecordingView>();
        Assert.True(await Service(view).ClearAsync(default));
        var call = Assert.Single(((RecordingView)(object)view).Armed);
        Assert.Equal("", call.Title);
        Assert.Null(call.Waves);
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
        Assert.False(await Service(null).ClearAsync(default));
        // Claude's process with no engine answering (and none to start)
        var remote = new RemoteBoardComputer($"EveBoardComputer-test-{Guid.NewGuid():N}", startEngine: null);
        Assert.False(await Service(remote).ClearAsync(default));
    }
}
