using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;
using Books = EveBoardComputer.Services.TradingOpportunities.Books;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;

namespace EveBoardComputer.Desktop;

internal static class TradingOpportunitySample
{
    internal static OpportunityInput Input(OpportunityMode mode, bool savedOnly)
        => new(Items: mode == OpportunityMode.Hubs ? "Nanite Repair Paste, Hobgoblin II" : "",
            Origin: savedOnly ? 1 : 0, Destination: savedOnly || mode == OpportunityMode.Contracts ? 0 : 1,
            Maximum: "150,000,000", Freight: mode switch { OpportunityMode.Haul => "900,000", OpportunityMode.Contracts => "", _ => "0" });

    internal static TradingOpportunities.Gap[] Hubs(DateTimeOffset now)
    {
        var (from, to) = (TradeHubs.All[0], TradeHubs.All[1]);
        var fresh = Fresh(now);
        return
        [
            new(new(2, "Hobgoblin II", 1, false), from, to, 337_600, 352_800, 3716, fresh),
            new(new(1, "Nanite Repair Paste", 1, false), from, to, 34_900, 41_650, 18_140.5, fresh),
            new(new(3, "Warp Disruptor II", 1, false), from, to, 1_380_000, null, 178, fresh.With("Partial book")),
            new(new(4, "Oxygen Isotopes", 1, false), from, to, 991.5, 1085, 740172, new(now.AddMinutes(-24), now.AddMinutes(-19)))
        ];
    }

    internal static TradingOpportunities.Haul[] Hauls(DateTimeOffset now)
    {
        var fresh = Fresh(now);
        var paste = new HaulBoardRoute(TradeHubs.All[0].Key, TradeHubs.All[1].Key, 1, 2860);
        return
        [
            new("Nanite Repair Paste", 1, 28.6, 2860, 99_814_000, 114_120_000, 13_406_000, fresh, 2865, 2860,
                paste.QuoteId(fresh.ObservedAt!.Value, fresh.ObservedAt.Value), paste),
            new("Hobgoblin II", 2, 625, 125, 42_200_000, 42_248_500, -851_500, fresh, 280, 125),
            new("Oxygen Isotopes", 3, null, null, null, null, null, fresh.With("Partial book")),
            new("Warp Disruptor II", 4, null, null, null, null, null, fresh.With("No load"))
        ];
    }

    internal static ContractFinder.Opportunity[] Contracts(DateTimeOffset now)
    {
        var fresh = Fresh(now);
        return
        [
            new(1, "1× Cerberus + 4 types", "Jita IV - Moon 4", 114_000_000, 142_300_000, 19.9, -3_420_000,
                now.AddHours(7), "", "1× Cerberus\n2× Large Shield Extender II", fresh),
            new(2, "3× Vexor", "Jita IV - Moon 4", 35_000_000, 41_800_000, 16.3, 1_280_000, now.AddDays(1), "", "3× Vexor", fresh),
            new(3, "1× Stabber Blueprint", "Perimeter", 9_500_000, null, null, null, now.AddHours(20), "BPC · Hand-ins",
                "1× Stabber Blueprint (copy)\nHand-ins · 2× Republic Fleet Captain Insignia I", fresh.With("Unpriced"), true),
            new(4, "1× Abyssal Shield Booster", "Unknown pickup", 41_500_000, null, null, null, now.AddDays(2),
                "Mutated", "1× Abyssal Shield Booster", fresh.With("Unpriced"), PickupFlag: "Access unverified")
        ];
    }

    internal static ContractMatch Match(DateTime now) => WebUiDemo.Detail<ContractMatch>("contract-partial", now);

    internal static BoardResultView Plan(DateTime now, bool savedOnly, bool belowFloor)
    {
        var saved = WebUiDemo.Detail<BoardResult>(savedOnly ? "assistant-haul-standalone" : "assistant-haul", now);
        var at = saved.Draft.EvidenceAt;
        saved = saved with { Draft = saved.Draft with { ObjectRef = saved.Draft.HaulRoute!.QuoteId(at, at) } };
        return new(saved, savedOnly ? "stale" : belowFloor ? "below_floor" : "current");
    }

    private static Books Fresh(DateTimeOffset now) => new(now.AddMinutes(-2), now.AddMinutes(3));
}
