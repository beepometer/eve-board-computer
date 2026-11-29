using EveBoardComputer.Computer;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static object InboxForPage(BoardComputer computer)
    {
        var pilot = computer.FollowedPilot.Who;
        var config = computer.Config;
        var watched = config.Enabled && config.Watchers;
        var fight = pilot is null ? null : computer.Feature<TrustFeature>()?.Debriefs.All()
            .Where(d => d.Encounter?.CharacterId == pilot.CharacterId).MaxBy(d => d.End);
        return new
        {
            Character = pilot?.Name, Watching = watched,
            Deadlines = computer.Feature<WatchersFeature>()?.PhoneDeadlines(pilot?.CharacterId),
            Matches = computer.Feature<ContractWatchFeature>()?.PhoneMatches(pilot?.CharacterId),
            Fight = fight is null ? null : new
            {
                fight.Ship, fight.System, fight.End, fight.Lost, fight.Ending,
                fight.ClosestCall, Change = fight.Change.FirstOrDefault()
            }
        };
    }
}
