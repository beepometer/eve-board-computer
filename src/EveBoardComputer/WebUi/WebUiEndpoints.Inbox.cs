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
        var fight = computer.Feature<TrustFeature>()?.LatestReview(pilot?.CharacterId);
        return new
        {
            CharacterId = pilot?.CharacterId, Character = pilot?.Name, Watching = watched,
            Deadlines = computer.Feature<WatchersFeature>()?.PhoneDeadlines(pilot?.CharacterId),
            Orders = computer.Feature<WatchersFeature>()?.OrderExceptions().GroupBy(o => (o.PilotId, o.Pilot))
                .Select(g => new
                {
                    g.Key.PilotId, g.Key.Pilot,
                    Items = g.Select(o => new { o.OrderId, o.Item, o.Station, o.Status, o.Price, o.RivalPrice, o.At })
                }),
            Matches = computer.Feature<ContractWatchFeature>()?.Matches(pilot?.CharacterId),
            Fight = fight is null ? null : new
            {
                fight.Id, fight.Ship, fight.System, fight.At, fight.Outcome
            }
        };
    }

    internal static void MapContractDetails(this WebApplication app, BoardComputer computer)
    {
        app.MapGet("/api/inbox/contracts/{pilotId:long}/{contractId:long}", IResult (long pilotId, long contractId, Guid? eventId) =>
        {
            var match = computer.Feature<ContractWatchFeature>()?.FindMatch(pilotId, contractId)
                ?? (eventId is { } id && computer.Journal.Find(id) is { } alert && alert.CharacterId == pilotId
                    && ContractWatchFeature.FromAlert(alert) is { } saved && saved.ContractId == contractId ? saved : null)
                ?? computer.Recent(AlertJournal.Keep).Where(a => a.CharacterId == pilotId && a.RuleId == "contract.find")
                    .Reverse().Select(ContractWatchFeature.FromAlert).FirstOrDefault(m => m?.ContractId == contractId);
            return match is null ? Results.NotFound() : Results.Json(match, Json);
        });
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
