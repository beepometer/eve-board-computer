using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static object InboxForPage(BoardComputer computer, PilotFix fix)
    {
        var pilot = fix.Who;
        var config = computer.Config;
        var watched = config.Enabled && config.Watchers;
        var fight = pilot is null ? null : computer.Feature<TrustFeature>()?.Debriefs.All()
            .Where(d => d.Encounter?.CharacterId == pilot.CharacterId).MaxBy(d => d.End);
        return new
        {
            CharacterId = pilot?.CharacterId, Character = pilot?.Name, Watching = watched,
            Deadlines = computer.Feature<WatchersFeature>()?.Deadlines() ?? [],
            Orders = computer.Feature<WatchersFeature>()?.TradingChecks() ?? [],
            Matches = computer.Feature<ContractWatchFeature>()?.Matches() ?? [],
            Fight = fight is null ? null : new
            {
                fight.Ship, fight.System, fight.End, fight.Lost, fight.Ending,
                fight.ClosestCall, Change = fight.Change.FirstOrDefault()
            }
        };
    }

    internal static void MapTradingInbox(this WebApplication app, BoardComputer computer, Func<long, long, bool> open)
    {
        app.MapPost("/api/inbox/orders/{pilotId:long}/{orderId:long}/open", IResult (long pilotId, long orderId) =>
        {
            if (computer.Feature<WatchersFeature>()?.OrderExceptions()
                .Any(o => o.PilotId == pilotId && o.OrderId == orderId) != true)
                return Results.NotFound();
            return open(pilotId, orderId) ? Results.NoContent() : Results.StatusCode(503);
        });
    }
}
