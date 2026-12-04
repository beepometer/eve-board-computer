using EveBoardComputer.Computer;
using EveBoardComputer.Services;

namespace EveBoardComputer.Desktop;

internal static partial class BoardSample
{
    internal static bool HasHaulRoute(string? sample) => sample is "trading-haul-route" or "trading-haul-route-shortest"
        or "trading-haul-watch" or "trading-haul-off-route" or "trading-haul-plan-route";

    internal static RouteFeature.WatchedRoute? BeforeHaulRoute(string? sample, DateTime now) =>
        HasHaulRoute(sample) && sample != "trading-haul-plan-route" ? ShipRoute(false, now) : null;

    internal static BoardResultView? HaulPlan(string? sample, DateTime now) => sample switch
    {
        "trading-haul-plan" => TradingOpportunitySample.Plan(now, false, false),
        "trading-haul-saved-only" => TradingOpportunitySample.Plan(now, true, false),
        "trading-haul-below-floor" => TradingOpportunitySample.Plan(now, false, true),
        // The route card includes the absolute timestamp from the WinForms reference.
        "trading-haul-plan-route" => TradingOpportunitySample.Plan(new(2026, 12, 4, 8, 19, 0, DateTimeKind.Utc), false, true),
        _ => null
    };

    internal static RouteService.Preview? HaulRoute(HaulTrip trip, long? pilotId, DateTime now)
    {
        if (!((trip.Origin.Key, trip.Destination.Key) is ("jita", "amarr") or ("amarr", "jita"))) return null;
        (long Id, string Name, double Security)[] path =
        [
            (30000142, "Jita", 0.9), (30000138, "Ikuchi", 0.9), (30000132, "Ansila", 0.9),
            (30000134, "Hykkota", 0.8), (30005196, "Ahbazon", 0.4), (30005192, "Shera", 0.6),
            (30004083, "Gensela", 0.7), (30004078, "Dresi", 0.6), (30004079, "Aphend", 0.6),
            (30004080, "Romi", 0.7), (30002282, "Bhizheba", 0.9), (30002187, "Amarr", 0.9)
        ];
        (long Id, string Name, double Security)[] highSec =
        [
            (30000142, "Jita", .946), (30000144, "Perimeter", .949), (30000139, "Urlen", .949),
            (30002802, "Kusomonmon", .85), (30002801, "Suroken", .73), (30002800, "Haatomo", .61),
            (30002768, "Uedama", .51), (30002765, "Sivala", .55), (30002764, "Hatakani", .94),
            (30002761, "Kassigainen", .92), (30005198, "Pakhshi", .85), (30005199, "Tar", .76),
            (30005200, "Tekaima", .59), (30005205, "Tarta", .498), (30005221, "Zoohen", .468),
            (30005289, "Nasreri", .53), (30005290, "Heorah", .54), (30005293, "Doza", .57),
            (30005243, "Madomi", .59), (30005244, "Gergish", .58), (30005245, "Tahli", .56), (30005248, "Hirizan", .49),
            (30004116, "Rayeret", .455), (30004125, "Jakri", .53), (30004126, "Nidupad", .51),
            (30004127, "Zimse", .51), (30004129, "Munory", .49), (30004090, "Aband", .52), (30004084, "Ghesis", .51),
            (30004087, "Gonan", .48), (30004096, "Khafis", .60), (30004095, "Kador Prime", .62),
            (30002188, "Boranai", .89), (30002189, "Hedion", .949), (30002187, "Amarr", .949)
        ];
        var fromAmarr = trip.Origin.Key == "amarr";
        if (fromAmarr)
        {
            Array.Reverse(path);
            Array.Reverse(highSec);
        }
        var through = now.AddMinutes(-2);
        var shortest = new RouteService.Option(path.Select(s => s.Id).ToList(),
            path.Select(s => new RouteService.Stop(s.Name, s.Security, true, through)).ToList(),
            [new("Ahbazon", fromAmarr ? "the Shera gate" : "the Hykkota gate",
                Array.FindIndex(path, stop => stop.Name == "Ahbazon"), "arrival", "likely_camp", now.AddMinutes(-4),
                through, "Killmails", "5 observed kills · 12 min span · same attackers")], true)
            { DetourExtraJumps = 12 };
        var safer = new RouteService.Option(highSec.Select(s => s.Id).ToList(), highSec.Select((s, i) =>
            new RouteService.Stop(s.Name, s.Security, i < 10, i < 10 ? through : null)).ToList(), [], false);
        return new(pilotId,
            new(trip.Destination.StationId, path[^1].Id, trip.Destination.Name),
            shortest, safer);
    }
}
