using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class StrategyToolsTests
{
    [Theory]
    [InlineData(1, -9, -8, -7, true)]
    [InlineData(2, -2, 10, 10, false)]
    [InlineData(3, 10, -2, 10, false)]
    [InlineData(4, 10, 10, -2, false)]
    [InlineData(5, 6.9, 2, 4, false)]
    [InlineData(5, -1.99, 7, 1, true)]
    public void AgentStandingGatesUseEveryApplicableRelationship(int level, double agent,
        double corporation, double faction, bool eligible)
        => Assert.Equal(eligible, StrategyTools.AgentAccess(level, agent, corporation, faction).Usable);

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task FindAgentsRejectsUnsupportedLevels(int level)
    {
        var (result, failed) = await ToolRunner.WithErrorTrackingAsync<string>(async () =>
            await StrategyTools.FindAgents(null!, null!, level: level));
        Assert.True(failed);
        Assert.Contains("level", result);
    }
}
