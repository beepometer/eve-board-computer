using EveBoardComputer.Services;

namespace EveBoardComputer.Desktop;

internal sealed record TradePerformanceRow(string Item, TradingItemPerformance Value, string? GrossDetail, string? NetDetail)
{
    internal TradingCell[] Cells =>
    [
        new(Item, Wrap: true),
        Number(Value.Bought is { } bought && Value.Sold is { } sold ? $"{bought:N0} / {sold:N0}" : null),
        Number(Value.SalesWithBasisPercent is { } basis ? $"{basis:0.#}%" : null, tone: Value.SalesWithBasisPercent < 100 ? "warn" : null),
        Money(Value.Gross, GrossDetail, Value.Gross < 0 ? "bad" : null),
        Money(Value.Fees, Value.Fees is null ? "Missing journal" : "Attributed fees · ISK"),
        Money(Value.Net, NetDetail, Value.Net switch { > 0 => "good", < 0 => "bad", _ => null })
    ];

    private static TradingCell Number(string? value, string? tone = null) => new(value ?? "—", Tone: value is null ? "dim" : tone);
    private static TradingCell Money(decimal? value, string? detail, string? tone = null) =>
        new(OrderProjection.Isk(value), detail, value is null ? "dim" : tone);
}

internal sealed record ClosedPerformanceRow(string Item, ClosedOrderPerformance Value)
{
    internal string Side => Value.Buy ? "Buy" : "Sell";
    internal TradingCell[] Cells =>
    [
        new(Item, Wrap: true), new(Side), new(Value.Closed.ToString("N0")),
        Value.FillPercent is { } filled ? new($"{filled:0.#}%") : new("—", Tone: "dim"),
        new(Value.Expired.ToString("N0")), new(Value.Cancelled.ToString("N0"))
    ];
}

internal sealed record TradingPerformanceProjection(TradePerformanceRow[] Trades, ClosedPerformanceRow[] Closed,
    string LedgerState, string Unallocated, string MissingBasis)
{
    internal static TradingPerformanceProjection Build(TradingPerformance? report, IReadOnlyDictionary<long, string>? names, ClosedTradingOrders? closed)
    {
        var ledger = report switch { { FillsCovered: false } => "Missing fills", { FeesCovered: false } => "Missing journal", _ => "" };
        return new(report?.Items.Select(item =>
            {
                var grossDetail = item.Gross is null && report.BasisGaps.Any(g => g.TypeId == item.TypeId) ? "Unmatched lot" : ledger;
                return new TradePerformanceRow(Name(names, item.TypeId), item, grossDetail,
                    item.Net is not null ? null : item.Gross is null ? grossDetail : !report.FeesCovered ? "Missing journal" : "Unallocated fees");
            }).OrderBy(i => i.Value.Net is null).ThenByDescending(i => i.Value.Net)
                .ThenBy(i => i.Item, StringComparer.CurrentCultureIgnoreCase).ToArray() ?? [],
            closed?.Items.Select(item => new ClosedPerformanceRow(Name(closed.ItemNames, item.TypeId), item)).ToArray() ?? [],
            ledger, report?.UnallocatedFees is { } fees ? $"Unallocated fees  {OrderProjection.Isk(fees)}" : "",
            report?.MissingBasis > 0 ? $"Missing basis  {report.MissingBasis:N0} units" : "");
    }

    internal static string Name(IReadOnlyDictionary<long, string>? names, long id) => names?.GetValueOrDefault(id) ?? $"Type {id}";

    internal TradePerformanceRow[] SortTrades(int? column, bool descending) => column switch
    {
        0 => Sort(Trades, r => r.Item, descending, StringComparer.CurrentCultureIgnoreCase),
        1 => Sort(Trades, r => (r.Value.Bought, r.Value.Sold), descending),
        2 => Sort(Trades, r => r.Value.SalesWithBasisPercent, descending),
        3 => Sort(Trades, r => r.Value.Gross, descending),
        4 => Sort(Trades, r => r.Value.Fees, descending),
        5 => Sort(Trades, r => r.Value.Net, descending),
        _ => Trades
    };

    internal ClosedPerformanceRow[] SortClosed(int? column, bool descending) => column switch
    {
        0 => Sort(Closed, r => r.Item, descending, StringComparer.CurrentCultureIgnoreCase),
        1 => Sort(Closed, r => r.Side, descending, StringComparer.CurrentCultureIgnoreCase),
        2 => Sort(Closed, r => r.Value.Closed, descending),
        3 => Sort(Closed, r => r.Value.FillPercent, descending),
        4 => Sort(Closed, r => r.Value.Expired, descending),
        5 => Sort(Closed, r => r.Value.Cancelled, descending),
        _ => Closed
    };

    private static T[] Sort<T, TKey>(T[] rows, Func<T, TKey> key, bool descending, IComparer<TKey>? comparer = null) =>
        (descending ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer)).ToArray();
}
