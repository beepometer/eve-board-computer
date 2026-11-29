using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using static EveBoardComputer.Services.CharacterDataService;

namespace EveBoardComputer.Services;

public sealed record TradingItemPerformance(long TypeId, long? Bought, long? Sold, decimal? SalesWithBasisPercent,
    decimal? Gross, decimal? Fees, decimal? Net, decimal? MatchedGross);

public sealed record TradingPerformance(DateTime From, DateTime Until, bool FillsCovered, bool FeesCovered,
    long? MissingBasis, decimal? Net, decimal? UnallocatedFees, IReadOnlyList<TradingItemPerformance> Items)
{
    public decimal? PerDay => Net / (decimal)(Until - From).TotalDays;
}

/// <summary>Persistent personal market fills and posted fees, with FIFO carried across reporting periods.</summary>
public sealed class TradingLedger(CharacterDataService me, HistoryStore history)
{
    private const string WalletScope = "esi-wallet.read_character_wallet.v1";
    private const int JournalDays = 30;

    internal async Task<TradingArchive> RefreshAsync(StoredCharacter who, CancellationToken ct)
    {
        var gate = history.TradeSync(who.CharacterId);
        await gate.WaitAsync(ct);
        try
        {
            var archive = history.ReadTradingArchive(who.CharacterId);
            if (!who.Scopes.Contains(WalletScope)) return archive;

            var fills = await ReadFillsAsync(who, archive, ct);
            var journal = await TryReadAsync(() => me.GetCompletePagesAsync<WalletJournalEntry>(who, "wallet/journal", j => j.Id, ct), ct);
            LedgerSpan? journalSpan = null;
            if (journal?.Data is { } entries && (journal.ModifiedAt ?? journal.ObservedAt) is { } observed)
            {
                history.MergeJournal(who.CharacterId, entries);
                // ESI may cap a wallet journal by record count within the rolling window.
                var from = entries.Count >= 10_000 ? entries.Min(j => j.Date).AddTicks(1) : observed.UtcDateTime.AddDays(-JournalDays);
                if (from < observed.UtcDateTime) journalSpan = new(from, observed.UtcDateTime);
            }

            return history.MergeTradingArchive(who.CharacterId, fills.Rows, fills.Span, journalSpan);
        }
        finally { gate.Release(); }
    }

    private async Task<(IEnumerable<WalletTransaction> Rows, LedgerSpan? Span)> ReadFillsAsync(StoredCharacter who,
        TradingArchive archive, CancellationToken ct)
    {
        var first = await TryReadAsync(() => me.GetPageAsync<List<WalletTransaction>>(who, "wallet/transactions", ct), ct);
        if (first?.Data is not { } data || (first.ModifiedAt ?? first.ObservedAt) is not { } observed || !IsFresh(first)
            || data.Any(t => !Valid(t))) return ([], null);

        var found = new Dictionary<long, WalletTransaction>();
        foreach (var row in data) found.TryAdd(row.Id, row);
        var until = observed.UtcDateTime;
        var from = until.AddDays(-JournalDays);
        var cursor = found.Values.MinBy(t => t.Id);
        while (cursor is not null)
        {
            var overlap = found.Values.FirstOrDefault(t => archive.Transactions.ContainsKey(t.Id)
                && archive.Fills.Any(span => span.From <= t.Date.UtcDateTime && t.Date.UtcDateTime < span.Until));
            if (overlap is not null)
            {
                // The inclusive page overlaps data already verified on a previous pass.
                from = overlap.Date.UtcDateTime;
                break;
            }

            var next = await TryReadAsync(() => me.GetPageAsync<List<WalletTransaction>>(who,
                $"wallet/transactions?from_id={cursor.Id}", ct), ct);
            if (next?.Data is not { } page || !IsFresh(next) || page.Any(t => !Valid(t) || t.Id > cursor.Id)
                || !page.Any(t => t.Id == cursor.Id))
                return (found.Values, null);
            foreach (var row in page) found.TryAdd(row.Id, row);
            var older = page.MinBy(t => t.Id)!;
            if (older.Id == cursor.Id)
            {
                if (older.Date.UtcDateTime < from) from = older.Date.UtcDateTime;
                break;
            }
            cursor = older;
        }
        return (found.Values, from < until ? new(from, until) : null);
    }

    private static bool Valid(WalletTransaction row) =>
        row.Id > 0 && row.TypeId > 0 && row.Quantity > 0 && row.UnitPrice > 0 && row.Date != default;

    public async Task<TradingPerformance> GetPerformanceAsync(IReadOnlyList<StoredCharacter> pilots, DateTime from,
        DateTime until, CancellationToken ct)
    {
        var reports = await Task.WhenAll(pilots.Select(async who =>
        {
            var archive = await TryReadAsync(() => RefreshAsync(who, ct), ct);
            return ReadPerformance(who.CharacterId, archive, from, until);
        }));
        return Combine(reports, from, until);
    }

    internal PilotPerformance ReadPerformance(long characterId, TradingArchive? archive, DateTime from, DateTime until)
    {
        if (archive is null) return Analyze(new([], [], []), [], from, until);
        List<WalletJournalEntry> journal;
        try { journal = history.Journal(characterId, from); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Analyze(archive with { Journal = [] }, [], from, until);
        }
        return Analyze(archive, journal, from, until);
    }

    internal sealed record ItemTotals(long TypeId, long Bought, long Sold, long Unmatched,
        decimal Proceeds, decimal MatchedProceeds, decimal Gross, decimal Fees);
    internal sealed record PilotPerformance(bool FillsCovered, bool FeesCovered, bool HasUnallocatedFees,
        decimal UnallocatedFees, IReadOnlyList<ItemTotals> Items);

    internal static PilotPerformance Analyze(TradingArchive archive, IEnumerable<WalletJournalEntry> journal,
        DateTime from, DateTime until)
    {
        var window = archive.Fills.LastOrDefault(span => span.From < until);
        var fillsCovered = window is not null && window.From <= from && window.Until >= until;
        var fills = archive.Transactions.Values.Where(t => t.Date.UtcDateTime < until
            && (window is null || t.Date.UtcDateTime >= window.From)).ToArray();
        var period = fills.Where(t => t.Date.UtcDateTime >= from).ToArray();
        var entries = journal.Where(j => j.Date >= from && j.Date < until).DistinctBy(j => j.Id).ToArray();
        var fees = AttributeFees(archive.Transactions.Values, entries);

        var journalCovered = archive.Journal.Any(span => span.From <= from && span.Until >= until);
        var feesCovered = journalCovered && fees.Complete;
        if (journalCovered)
        {
            // Check both streams for a missing page or a snapshot that has only one side of a trade.
            var refs = period.Where(t => t.JournalRefId > 0).Select(t => t.JournalRefId).ToHashSet();
            var market = entries.Where(j => j.RefType == "market_transaction").ToArray();
            var journalRefs = market.Select(j => j.Id).ToHashSet();
            fillsCovered &= market.All(j => refs.Contains(j.Id));
            feesCovered &= period.Where(t => t.IsPersonal).All(t => journalRefs.Contains(t.JournalRefId)
                || fees.DirectlyLinkedFills.Contains(t.Id));
        }
        else
            fillsCovered &= fills.Any(t => t.Date.UtcDateTime <= from);

        var groups = fills.Where(t => t.IsPersonal).ToLookup(t => t.TypeId);
        var types = period.Where(t => t.IsPersonal).Select(t => t.TypeId).Concat(fees.ByType.Keys).Distinct();
        var items = types.Select(type =>
        {
            var fifo = Match(groups[type], from);
            return new ItemTotals(type, fifo.Bought, fifo.Sold, fifo.Unmatched, fifo.Proceeds, fifo.MatchedProceeds,
                fifo.Gross, fees.ByType.GetValueOrDefault(type));
        }).ToArray();
        return new(fillsCovered, feesCovered, fees.HasUnallocated, fees.Unallocated, items);
    }

    private sealed record FeeTotals(Dictionary<long, decimal> ByType, HashSet<long> DirectlyLinkedFills,
        decimal Unallocated, bool HasUnallocated, bool Complete);

    private static FeeTotals AttributeFees(IEnumerable<WalletTransaction> fills, IEnumerable<WalletJournalEntry> entries)
    {
        var byId = fills.ToDictionary(t => t.Id);
        var byRef = byId.Values.Where(t => t.JournalRefId > 0).ToLookup(t => t.JournalRefId);
        var byType = new Dictionary<long, decimal>();
        var linked = new HashSet<long>();
        decimal unallocated = 0;
        var hasUnallocated = false;
        var complete = true;
        foreach (var entry in entries)
        {
            var saleTax = entry.RefType is "transaction_tax" or "market_security_tax";
            if (!saleTax && entry.RefType is not ("brokers_fee" or "market_provider_tax")) continue;

            IEnumerable<WalletTransaction> matches = entry.ContextIdType == "market_transaction_id"
                && entry.ContextId is { } id && byId.TryGetValue(id, out var fill) ? [fill] : byRef[entry.Id];
            var trades = matches.Where(t => !saleTax || !t.IsBuy).ToArray();
            if (trades.Length > 0 && trades.All(t => !t.IsPersonal)) continue;
            if (entry.Amount is not { } amount)
            {
                complete = false;
                continue;
            }
            if (amount == 0) continue;

            var types = trades.Select(t => t.TypeId).Distinct().ToArray();
            var type = trades.All(t => t.IsPersonal) && types.Length == 1 ? types[0]
                : trades.Length == 0 && entry.ContextIdType == "type_id" ? entry.ContextId : null;
            if (type is > 0)
                byType[type.Value] = byType.GetValueOrDefault(type.Value) - (decimal)amount;
            else
            {
                unallocated -= (decimal)amount;
                hasUnallocated = true;
            }

            foreach (var trade in trades.Where(t => t.IsPersonal && t.JournalRefId == entry.Id))
                linked.Add(trade.Id);
        }
        return new(byType, linked, unallocated, hasUnallocated, complete);
    }

    internal static TradingPerformance Combine(IReadOnlyList<PilotPerformance> reports, DateTime from, DateTime until)
    {
        var fillsCovered = reports.Count > 0 && reports.All(r => r.FillsCovered);
        var feesCovered = reports.Count > 0 && reports.All(r => r.FeesCovered);
        var hasUnallocated = reports.Any(r => r.HasUnallocatedFees);
        var fees = reports.Sum(r => r.UnallocatedFees);
        var all = reports.SelectMany(r => r.Items).ToArray();
        var items = all.GroupBy(i => i.TypeId).Select(g =>
        {
            var sold = g.Sum(i => i.Sold);
            var proceeds = g.Sum(i => i.Proceeds);
            var matched = g.Sum(i => i.MatchedProceeds);
            var attributed = g.Sum(i => i.Fees);
            decimal? gross = fillsCovered && g.All(i => i.Unmatched == 0) ? g.Sum(i => i.Gross) : null;
            return new TradingItemPerformance(g.Key, fillsCovered ? g.Sum(i => i.Bought) : null,
                fillsCovered ? sold : null, fillsCovered && proceeds > 0 ? 100 * matched / proceeds : null,
                gross, feesCovered ? attributed : null, feesCovered && !hasUnallocated ? gross - attributed : null,
                fillsCovered && matched > 0 ? g.Sum(i => i.Gross) : null);
        }).ToArray();
        long? missing = fillsCovered ? all.Sum(i => i.Unmatched) : null;
        decimal? net = feesCovered && missing == 0 ? all.Sum(i => i.Gross - i.Fees) - fees : null;
        return new(from, until, fillsCovered, feesCovered, missing, net, feesCovered && hasUnallocated ? fees : null, items);
    }

    internal static Dictionary<long, decimal> SellBases(TradingArchive? archive, IEnumerable<CharOrder> orders, DateTime now)
    {
        var result = new Dictionary<long, decimal>();
        if (archive?.Fills.LastOrDefault() is not { } coverage || coverage.Until < now.AddMinutes(-30)) return result;
        var trades = archive.Transactions.Values.Where(t => t.IsPersonal && t.Date.UtcDateTime >= coverage.From
            && t.Date.UtcDateTime <= now).ToLookup(t => (t.TypeId, t.LocationId));
        foreach (var group in orders.Where(o => o.IsBuyOrder != true && !o.IsCorporation)
                     .GroupBy(o => (o.TypeId, o.LocationId)))
        {
            var lots = Match(trades[group.Key], now).Remaining;
            foreach (var order in group.OrderBy(o => o.Issued).ThenBy(o => o.OrderId))
            {
                var (filled, basis) = Consume(lots, order.VolumeRemain);
                if (filled == order.VolumeRemain) result[order.OrderId] = basis;
            }
        }
        return result;
    }

    private sealed record Fifo(long Bought, long Sold, long Unmatched, decimal Proceeds, decimal MatchedProceeds,
        decimal Gross, LinkedList<(long Quantity, decimal Price)> Remaining);

    private static Fifo Match(IEnumerable<WalletTransaction> fills, DateTime from)
    {
        var lots = new LinkedList<(long Quantity, decimal Price)>();
        long bought = 0, sold = 0, unmatched = 0;
        decimal proceeds = 0, matchedProceeds = 0, gross = 0;
        foreach (var trade in fills.OrderBy(t => t.Date).ThenBy(t => t.Id))
        {
            var inPeriod = trade.Date.UtcDateTime >= from;
            if (trade.IsBuy)
            {
                lots.AddLast((trade.Quantity, trade.UnitPrice));
                if (inPeriod) bought += trade.Quantity;
                continue;
            }

            var (filled, basis) = Consume(lots, trade.Quantity);
            if (!inPeriod) continue;
            sold += trade.Quantity;
            unmatched += trade.Quantity - filled;
            proceeds += trade.Quantity * trade.UnitPrice;
            matchedProceeds += filled * trade.UnitPrice;
            gross += filled * trade.UnitPrice - basis;
        }
        return new(bought, sold, unmatched, proceeds, matchedProceeds, gross, lots);
    }

    private static (long Filled, decimal Basis) Consume(LinkedList<(long Quantity, decimal Price)> lots, long remaining)
    {
        long filled = 0;
        decimal basis = 0;
        while (remaining > 0 && lots.First is { } first)
        {
            var lot = first.Value;
            var used = Math.Min(lot.Quantity, remaining);
            filled += used;
            remaining -= used;
            basis += used * lot.Price;
            if (used == lot.Quantity) lots.RemoveFirst();
            else first.Value = (lot.Quantity - used, lot.Price);
        }
        return (filled, basis);
    }
}
