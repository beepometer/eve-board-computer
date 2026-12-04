using EveBoardComputer.Computer;
using EveBoardComputer.Services;

namespace EveBoardComputer.Desktop;

internal sealed record OrderCell(string Top, string? Bottom = null, string? Tone = null, string? SecondaryTone = null, string? Tip = null);
internal sealed record OrderProjection(TradingOrderReview Order, OrderCell[] Cells, string[] Facts, TradingSuggestion Quote)
{
    internal (long, long) Key => (Order.PilotId, Order.OrderId);

    internal static OrderProjection Build(TradingOrderReview observation, DateTimeOffset now, bool allPilots, decimal? exit)
    {
        var row = observation.At(now);
        var quote = row.Suggest(now, exit);
        var coverage = !row.OwnershipComplete ? "Ownership unknown" : row.Coverage switch
        {
            TradingBookCoverage.Partial => "Partial book", TradingBookCoverage.Unchecked => "Unchecked",
            TradingBookCoverage.Unavailable => "Book unavailable", TradingBookCoverage.Stale =>
                row.BookAt is { } at ? $"Stale · {EveTime.Age(at.UtcDateTime, now.UtcDateTime)}" : "Stale", _ => ""
        };
        var status = row.Status == TradingOrderStatus.OnlyOrder ? "Only order" : row.Status.ToString();
        var statusCell = row.Status == TradingOrderStatus.Unknown && coverage.Length > 0 ? new OrderCell(coverage, Tone: "warn")
            : new OrderCell(status, coverage, row.Beaten ? "bad" : row.Status is TradingOrderStatus.Best or TradingOrderStatus.OnlyOrder ? "good" : null, "warn");
        var rival = row.OwnershipComplete ? Price(row.RivalPrice) : row.PublicPrice is { } p ? $"Public {Price(p)}" : "—";
        var left = row.ExpiresAt - now;
        var expiry = left.TotalDays >= 1 ? $"{(int)left.TotalDays}d" : left.TotalHours >= 1
            ? $"{(int)left.TotalHours}h {left.Minutes}m" : $"{Math.Max(0, (int)left.TotalMinutes)}m";
        var fills = row.RecentFills;
        var bookTip = row.BookAt is { } book ? $"Book · {EveTime.Age(book.UtcDateTime, now.UtcDateTime)}" : coverage;
        var other = row.OwnershipComplete ? "Rival" : "Public";
        var otherPrice = row.OwnershipComplete ? row.RivalPrice : row.PublicPrice;
        return new(row, [
            new(row.Item, row.Buy ? "Buy" : "Sell", SecondaryTone: row.Buy ? "cyan" : "gold"),
            new(allPilots ? string.Join(" - ", row.Station.Split(" - ").Take(2)) : row.Station, allPilots ? row.Pilot : null, Tip: allPilots ? $"{row.Station}\n{row.Pilot}" : row.Station),
            statusCell with { Tip = bookTip }, new(Price(row.Price), rival, Tip: $"Yours · {row.Price:N2} ISK\n{other} · {Exact(otherPrice)}"), new(row.Remaining.ToString("N0"), expiry, SecondaryTone: left.TotalDays <= 1 ? "warn" : null,
                Tip: $"{row.Remaining:N0} remaining\n{EveTime.Stamp(row.ExpiresAt.UtcDateTime)} UTC"),
            new(quote.Verdict == TradingVerdict.Unchecked ? "" : quote.Verdict.ToString(), quote.Price is null ? null : Price(quote.Price),
                quote.Verdict == TradingVerdict.Reprice ? "good" : quote.Verdict == TradingVerdict.Hold ? "warn" : null, Tip: quote.Price is null ? null : Exact(quote.Price))
        ], [
            row.UnitsAhead?.ToString("N0") ?? "—", fills is null ? "—" : $"{fills.Units:N0} · {fills.UnitsPerDay.ToString(fills.UnitsPerDay >= 10 ? "N0" : "#,0.##")}/day",
            Money(quote.RelistFee), quote.ProfitAfterRelist is not null ? Money(quote.ProfitAfterRelist)
                : row.BasisGap is not null ? "Missing lot basis" : row is { Corporation: true, Beaten: true } ? "Corp order"
                : row is { Buy: false, Beaten: true, Coverage: TradingBookCoverage.Complete, SellBasis: null } ? "Missing fills"
                : row is { Beaten: true, Coverage: TradingBookCoverage.Complete, Fees: null } ? "Fees unavailable" : "—"
        ], quote);
    }

    internal static string Exact(decimal? amount) => amount is { } value ? $"{value:N2} ISK" : "—";

    private static string Money(decimal? n) => n is null ? "—" : (Math.Abs(n.Value) >= 1_000_000 ? Isk(n) : Price(n)) + " ISK";
    private static string Price(decimal? n) => n >= 100_000_000 ? Isk(n) : n?.ToString("N2") ?? "—";
    internal static string Isk(decimal? value) => value switch
    {
        null => "—", { } n when Math.Abs(n) >= 1_000_000_000_000m => $"{n / 1_000_000_000_000m:0.##} T",
        { } n when Math.Abs(n) >= 1_000_000_000m => $"{n / 1_000_000_000m:0.##} B",
        { } n when Math.Abs(n) >= 1_000_000m => $"{n / 1_000_000m:0.##} M", { } n => $"{n:N0}"
    };
}
