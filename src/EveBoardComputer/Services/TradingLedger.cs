using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using static EveBoardComputer.Services.CharacterDataService;

namespace EveBoardComputer.Services;

public sealed record TradingItemPerformance(long TypeId, long? Bought, long? Sold, decimal? SalesWithBasisPercent,
    decimal? Gross, decimal? Fees, decimal? Net, decimal? MatchedGross);

public sealed record TradingPerformance(DateTime From, DateTime Until, bool FillsCovered, bool FeesCovered,
    long? MissingBasis, decimal? Net, decimal? UnallocatedFees, IReadOnlyList<TradingItemPerformance> Items,
    IReadOnlyList<TradingBasisGap> BasisGaps)
{
    public decimal? PerDay => Net / (decimal)(Until - From).TotalDays;
}

public enum TradingLotSource { OlderLot, Transfer, Manufactured, Other }

public sealed record TradingBasisGap(long PilotId, long TypeId, long LocationId, DateTimeOffset At, long Units,
    long? SaleId, long? OrderId, long RecordedUnits, string Pilot = "", string Station = "")
{
    internal bool Matches(TradingBasisLot lot) => lot.SaleId == SaleId && lot.OrderId == OrderId;
}

internal sealed record TradingBasisLot(long TypeId, long LocationId, DateTimeOffset At, long Quantity,
    decimal UnitCost, TradingLotSource Source, long? SaleId, long? OrderId);

/// <summary>Persistent personal market fills and posted fees, with FIFO carried across reporting periods.</summary>
public sealed class TradingLedger(CharacterDataService me, HistoryStore history)
{
    private const string WalletScope = "esi-wallet.read_character_wallet.v1";
    private const int JournalDays = 30;
    internal static readonly TimeSpan MaxFillAge = TimeSpan.FromMinutes(30);

    internal async Task AddBasisAsync(TradingBasisGap gap, long quantity, decimal unitCost, TradingLotSource source, CancellationToken ct)
    {
        if (quantity <= 0 || quantity > gap.Units || unitCost < 0 || unitCost > 1_000_000_000_000_000m || !Enum.IsDefined(source))
            throw new ArgumentException("Invalid lot cost or quantity.");
        var gate = history.TradeSync(gap.PilotId);
        await gate.WaitAsync(ct);
        try
        {
            history.AddTradingBasis(gap, new(gap.TypeId, gap.LocationId, gap.At, quantity, unitCost, source, gap.SaleId, gap.OrderId));
        }
        finally { gate.Release(); }
    }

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
            if (journal?.Data is { } entries && IsFresh(journal) && (journal.ModifiedAt ?? journal.ObservedAt) is { } observed)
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
        if (archive is null) return Analyze(new([], [], [], []), [], from, until, characterId);
        List<WalletJournalEntry> journal;
        try { journal = history.Journal(characterId, from); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Analyze(archive with { Journal = [] }, [], from, until, characterId);
        }
        return Analyze(archive, journal, from, until, characterId);
    }

    internal sealed record ItemTotals(long TypeId, long Bought, long Sold, long Unmatched,
        decimal Proceeds, decimal MatchedProceeds, decimal Gross, decimal Fees);
    internal sealed record PilotPerformance(bool FillsCovered, bool FeesCovered, bool HasUnallocatedFees,
        decimal UnallocatedFees, IReadOnlyList<ItemTotals> Items, IReadOnlyList<TradingBasisGap> BasisGaps);

    internal static PilotPerformance Analyze(TradingArchive archive, IEnumerable<WalletJournalEntry> journal,
        DateTime from, DateTime until, long characterId = 0)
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
        var recorded = archive.BasisLots.ToLookup(l => l.SaleId);
        var gaps = new List<TradingBasisGap>();
        var items = types.Select(type =>
        {
            var lots = archive.BasisLots.Where(l => l.TypeId == type && l.At.UtcDateTime < until && l.At.UtcDateTime >= window?.From)
                .ToLookup(l => l.LocationId);
            var stations = groups[type].GroupBy(t => t.LocationId).Select(station => Match(station, lots[station.Key], from,
                (sale, units) =>
                {
                    if (fillsCovered)
                        gaps.Add(new(characterId, type, sale.LocationId, sale.Date, units, sale.Id, null,
                            recorded[sale.Id].Sum(l => l.Quantity)));
                })).ToArray();
            return new ItemTotals(type, stations.Sum(s => s.Bought), stations.Sum(s => s.Sold), stations.Sum(s => s.Unmatched),
                stations.Sum(s => s.Proceeds), stations.Sum(s => s.MatchedProceeds), stations.Sum(s => s.Gross),
                fees.ByType.GetValueOrDefault(type));
        }).ToArray();
        return new(fillsCovered, feesCovered, fees.HasUnallocated, fees.Unallocated, items, gaps);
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
        return new(from, until, fillsCovered, feesCovered, missing, net, feesCovered && hasUnallocated ? fees : null, items,
            reports.SelectMany(r => r.BasisGaps).OrderBy(g => g.At).ThenBy(g => g.SaleId).ToArray());
    }

    internal static Dictionary<(long TypeId, long LocationId, bool Buy), long>? RecentFills(TradingArchive? archive, DateTime now)
    {
        if (archive?.Fills.LastOrDefault() is not { } coverage || coverage.Until < now - MaxFillAge) return null;
        var from = coverage.Until.AddDays(-TradingFillPace.Days);
        if (from < coverage.From) return null;
        return archive.Transactions.Values.Where(t => t.IsPersonal && t.Date.UtcDateTime >= from && t.Date.UtcDateTime < coverage.Until)
            .GroupBy(t => (t.TypeId, t.LocationId, t.IsBuy)).ToDictionary(g => g.Key, g => g.Sum(t => t.Quantity));
    }

    internal sealed record OrderBasis(decimal? Cost, TradingBasisGap? Gap);

    internal static Dictionary<long, OrderBasis> SellBases(StoredCharacter pilot, TradingArchive? archive, IEnumerable<CharOrder> orders, DateTime now)
    {
        var result = new Dictionary<long, OrderBasis>();
        if (archive?.Fills.LastOrDefault() is not { } coverage || coverage.Until < now - MaxFillAge) return result;
        var trades = archive.Transactions.Values.Where(t => t.IsPersonal && t.Date.UtcDateTime >= coverage.From
            && t.Date.UtcDateTime < coverage.Until).ToLookup(t => (t.TypeId, t.LocationId));
        var manual = archive.BasisLots.Where(l => l.At.UtcDateTime >= coverage.From && l.At.UtcDateTime <= coverage.Until)
            .ToLookup(l => (l.TypeId, l.LocationId));
        var byOrder = archive.BasisLots.ToLookup(l => l.OrderId);
        foreach (var group in orders.Where(o => o.IsBuyOrder != true && !o.IsCorporation)
                     .GroupBy(o => (o.TypeId, o.LocationId)))
        {
            // Reserve manual basis for its open order before allocating shared stock.
            var active = group.Select(o => o.OrderId).ToHashSet();
            var stock = Match(trades[group.Key], manual[group.Key], now).Remaining
                .ToLookup(l => l.OrderId is { } id && active.Contains(id) ? l.OrderId : null);
            var lots = new LinkedList<(long Quantity, decimal Price, long? OrderId)>(stock[null]);
            foreach (var order in group.OrderBy(o => o.Issued).ThenBy(o => o.OrderId))
            {
                var assigned = new LinkedList<(long Quantity, decimal Price, long? OrderId)>(stock[order.OrderId]);
                var (reserved, enteredBasis) = Consume(assigned, order.VolumeRemain);
                var (filled, basis) = Consume(lots, order.VolumeRemain - reserved);
                result[order.OrderId] = reserved + filled == order.VolumeRemain ? new(enteredBasis + basis, null)
                    : new(null, new(pilot.CharacterId, order.TypeId, order.LocationId, new(coverage.Until),
                        order.VolumeRemain - reserved - filled, null, order.OrderId, byOrder[order.OrderId].Sum(l => l.Quantity), pilot.Name));
            }
        }
        return result;
    }

    private sealed record Fifo(long Bought, long Sold, long Unmatched, decimal Proceeds, decimal MatchedProceeds,
        decimal Gross, LinkedList<(long Quantity, decimal Price, long? OrderId)> Remaining);

    private static Fifo Match(IEnumerable<WalletTransaction> fills, IEnumerable<TradingBasisLot> manual, DateTime from,
        Action<WalletTransaction, long>? missing = null)
    {
        var lots = new LinkedList<(long Quantity, decimal Price, long? OrderId)>();
        long bought = 0, sold = 0, unmatched = 0;
        decimal proceeds = 0, matchedProceeds = 0, gross = 0;
        var additions = new Queue<TradingBasisLot>(manual.OrderBy(l => l.At).ThenBy(l => l.SaleId));
        foreach (var trade in fills.OrderBy(t => t.Date).ThenBy(t => t.Id))
        {
            while (additions.TryPeek(out var lot) && (lot.At < trade.Date
                || lot.At == trade.Date && (lot.SaleId is null || lot.SaleId <= trade.Id)))
                AddLot(additions.Dequeue());
            var inPeriod = trade.Date.UtcDateTime >= from;
            if (trade.IsBuy)
            {
                lots.AddLast((trade.Quantity, trade.UnitPrice, null));
                if (inPeriod) bought += trade.Quantity;
                continue;
            }

            var (filled, basis) = Consume(lots, trade.Quantity);
            if (!inPeriod) continue;
            sold += trade.Quantity;
            unmatched += trade.Quantity - filled;
            if (filled < trade.Quantity) missing?.Invoke(trade, trade.Quantity - filled);
            proceeds += trade.Quantity * trade.UnitPrice;
            matchedProceeds += filled * trade.UnitPrice;
            gross += filled * trade.UnitPrice - basis;
        }
        foreach (var lot in additions) AddLot(lot);
        return new(bought, sold, unmatched, proceeds, matchedProceeds, gross, lots);

        void AddLot(TradingBasisLot lot) => lots.AddLast((lot.Quantity, lot.UnitCost, lot.OrderId));
    }

    private static (long Filled, decimal Basis) Consume(LinkedList<(long Quantity, decimal Price, long? OrderId)> lots, long remaining)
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
            else first.Value = (lot.Quantity - used, lot.Price, lot.OrderId);
        }
        return (filled, basis);
    }
}
