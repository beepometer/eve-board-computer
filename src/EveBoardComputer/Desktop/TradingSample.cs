using EveBoardComputer.Services;

namespace EveBoardComputer.Desktop;

internal static class TradingSample
{
    internal static (TradingReview Review, ClosedTradingOrders Closed) Create(string state, DateTimeOffset now)
    {
        var day = now.UtcDateTime.Date;
        var fees = new TradingFees(0.016m, 0.74m, 0.042m);
        TradingOrderReview Row(long id, string item, bool buy, decimal price, decimal? rival, long left,
            double hours, TradingOrderStatus status, TradingBookCoverage coverage = TradingBookCoverage.Complete,
            decimal? basis = null, bool alt = false, long ahead = 0, long recent = 28) => new(id, id, alt ? 2 : 1, alt ? "Demo Trader" : "Demo Pilot",
                60003760, "Jita IV - Moon 4 - Caldari Navy Assembly Plant",
                item, buy, price, left, now.AddHours(hours), status, coverage, rival,
                BookAt: coverage == TradingBookCoverage.Stale ? now.AddMinutes(-24) : now.AddMinutes(-1),
                BookUntil: now.AddMinutes(4), Fees: fees, SellBasis: basis,
                UnitsAhead: coverage == TradingBookCoverage.Complete ? ahead : null, RecentFills: new(recent));

        IReadOnlyList<TradingOrderReview> rows = state switch
        {
            "exceptions" =>
            [
                Row(1, "Large Skill Injector", false, 921_500_000m, 919_900_000m, 8, 29, TradingOrderStatus.Undercut,
                    basis: 6_100_000_000m, ahead: 34),
                Row(6, "Nanite Repair Paste", true, 38_500m, 38_510m, 1_000, 51, TradingOrderStatus.Outbid, alt: true, ahead: 2800)
            ],
            "review" or "buy" or "basis" =>
            [
                Row(1, "Large Skill Injector", false, 921_500_000m, 919_900_000m, 8, 29, TradingOrderStatus.Undercut,
                    basis: 6_100_000_000m, ahead: 34),
                Row(2, "Mexallon", true, 97.15m, 97.17m, 240_000, 70, TradingOrderStatus.Outbid, ahead: 12_000, recent: 950_000),
                Row(10, "Vexor", false, 12_930_000m, 12_910_000m, 6, 102, TradingOrderStatus.Undercut, ahead: 6)
                    with { BasisGap = new(1, 10, 60003760, now, 4, null, 10, 0, "Demo Pilot", "Jita IV - Moon 4 - Caldari Navy Assembly Plant") },
                Row(3, "Warp Disruptor II", false, 1_380_000m, 1_380_000m, 19, 8.5, TradingOrderStatus.Tied),
                Row(4, "Oxygen Isotopes", false, 991.50m, null, 84_000, 96, TradingOrderStatus.Undercut, TradingBookCoverage.Partial),
                Row(5, "Scourge Heavy Missile", true, 58.33m, null, 124_000, 120, TradingOrderStatus.Unknown, TradingBookCoverage.Unchecked)
            ],
            "unchecked" =>
            [
                Row(5, "Scourge Heavy Missile", true, 58.33m, null, 124_000, 120, TradingOrderStatus.Unknown, TradingBookCoverage.Unchecked)
            ],
            "ownership" =>
            [
                Row(5, "Scourge Heavy Missile", true, 58.33m, null, 124_000, 120, TradingOrderStatus.Unknown)
                    with { OwnershipComplete = false, PublicPrice = 58.35m, UnitsAhead = null, RecentFills = null }
            ],
            "alt" =>
            [
                Row(6, "Nanite Repair Paste", true, 38_500m, 38_510m, 1_000, 51, TradingOrderStatus.Outbid, alt: true, ahead: 2800),
                Row(9, "Vexor", false, 12_930_000m, null, 6, 102, TradingOrderStatus.OnlyOrder, alt: true)
            ],
            "all" =>
            [
                Row(6, "Nanite Repair Paste", true, 38_500m, 38_510m, 1_000, 51, TradingOrderStatus.Outbid, alt: true, ahead: 2800),
                Row(7, "Hobgoblin II", false, 337_600m, 338_700m, 27, 14, TradingOrderStatus.Best),
                Row(8, "Core Scanner Probe I", false, 13_880m, null, 72, 70, TradingOrderStatus.Unknown, TradingBookCoverage.Stale),
                Row(9, "Vexor", false, 12_930_000m, null, 6, 102, TradingOrderStatus.OnlyOrder, alt: true),
                Row(10, "Federation Navy Web", false, 94_100_000m, 94_100_000m, 5, 130, TradingOrderStatus.Tied)
            ],
            _ => []
        };
        var names = new Dictionary<long, string>
        {
            [1] = "Large Skill Injector", [2] = "Mexallon", [3] = "Warp Disruptor II",
            [4] = "Oxygen Isotopes", [5] = "Nanite Repair Paste", [6] = "Vexor"
        };
        var isPartial = state is "partial" or "scroll";
        TradingItemPerformance[] items =
        [
            new(1, 17, 14, 100, 520_600_000, 82_500_000, isPartial ? null : 438_100_000, 520_600_000),
            new(2, 80_000, 70_000, isPartial ? 72.4m : 100, isPartial ? null : 13_000_000, 4_000_000, isPartial ? null : 9_000_000, 13_000_000),
            new(3, 26, 44, 100, 2_100_000, 1_300_000, isPartial ? null : 800_000, 2_100_000),
            new(4, 188_000, 200_000, 100, 1_000_000, 1_600_000, isPartial ? null : -600_000, 1_000_000),
            new(5, 5_210, 4_864, 100, -11_200_000, 2_000_000, isPartial ? null : -13_200_000, -11_200_000),
            new(6, 8, 0, null, 0, 250_000, isPartial ? null : -250_000, null)
        ];
        if (state == "scroll")
        {
            string[] longNames = ["1MN Y-S8 Compact Afterburner", "200mm Crystalline Carbonide Restrained Plates",
                "5MN Quad LiF Restrained Microwarpdrive", "Agency 'Overclocker' SB5 Dose II", "Capsuleer Starburst Firework"];
            var extra = new List<TradingItemPerformance>();
            for (var i = 0; i < 4; i++)
                foreach (var name in longNames)
                {
                    var id = 100 + extra.Count;
                    names[id] = i == 0 ? name : $"Scoped {name} {i}";
                    extra.Add(new(id, 0, 2_000, 0, null, null, null, 2_000_000));
                }
            items = [.. items, .. extra];
        }
        var journalMissing = state == "journal";
        var performance = new TradingPerformance(day.AddDays(-7), day, true, !journalMissing, isPartial ? 19_320 : 0,
            isPartial || journalMissing ? null : items.Sum(i => i.Net), isPartial ? 1_820_000 : null,
            journalMissing ? items.Select(i => i with { Fees = null, Net = null }).ToArray() : items,
            isPartial ? [new(1, 2, 60003760, now.AddDays(-2), 19_320, 801, null, 0, "Demo Pilot", "Jita IV - Moon 4 - Caldari Navy Assembly Plant")] : []);
        var summary = state == "empty" ? null : new TradingSummary(4_283_000_000m, 1_180_000_000m,
            performance, names, 17_860_000_000, now.UtcDateTime.AddMinutes(-12),
            [12, 12.6, 13.1, 12.9, null, 15.2, 16.8, 17.86]);
        TradingReview review = new(rows, summary?.BuyEscrow, [], summary);
        ClosedTradingOrders closed = new(
        [
            new(4, false, 9, 240_000, 52_000, 2, 1),
            new(2, true, 15, 100_000, 20_500, 3, 1),
            new(5, false, 7, 8_000, 512, 0, 1),
            new(3, false, 11, 106, 35, 2, 2),
            new(6, true, 4, 24, 4, 1, 0),
            new(1, false, 6, 18, 0, 0, 0)
        ], names);
        return (review, closed);
    }
}
