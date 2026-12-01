using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using static EveBoardComputer.Services.CharacterDataService;

namespace EveBoardComputer.Services;

public sealed record TradingItemPerformance(long TypeId, long? Bought, long? Sold, decimal? SalesWithBasisPercent,
    decimal? Gross, decimal? Fees, decimal? Net, decimal? MatchedGross, decimal? SaleProceeds = null);

public sealed record TradingPerformance(DateTime From, DateTime Until, bool FillsCovered, bool FeesCovered,
    long? MissingBasis, decimal? Net, decimal? UnallocatedFees, IReadOnlyList<TradingItemPerformance> Items,
    IReadOnlyList<TradingBasisGap> BasisGaps, DateTime? OldestFill = null)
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

    internal async Task CaptureAsync(StoredCharacter who, CancellationToken ct)
    {
        if (!who.Scopes.Contains(WalletScope)) return;
        var gate = history.TradeSync(who.CharacterId);
        await gate.WaitAsync(ct);
        try
        {
            var storage = history.Wallet(who.CharacterId);
            var fills = await ReadFillsAsync(who, storage, ct);
            var journal = await TryReadAsync(() => me.GetCompletePagesAsync<WalletJournalEntry>(who, "wallet/journal", j => j.Id, ct), ct);
            LedgerSpan? journalSpan = null;
            if (journal?.Data is { } entries && IsFresh(journal) && (journal.ModifiedAt ?? journal.ObservedAt) is { } observed)
            {
                // ESI may cap a wallet journal by record count within the rolling window.
                var from = entries.Count >= 10_000 ? entries.Min(j => j.Date).AddTicks(1) : observed.UtcDateTime.AddDays(-JournalDays);
                if (from < observed.UtcDateTime) journalSpan = new(from, observed.UtcDateTime);
            }

            if (fills.Span is not null || fills.Rows.Count > 0 || journalSpan is not null)
                storage.Merge(fills.Rows, fills.Span, journalSpan is null ? [] : journal!.Data!, journalSpan);
        }
        finally { gate.Release(); }
    }

    private async Task<(IReadOnlyCollection<WalletTransaction> Rows, LedgerSpan? Span)> ReadFillsAsync(StoredCharacter who,
        TradingHistoryStorage storage, CancellationToken ct)
    {
        var first = await TryReadAsync(() => me.GetPageAsync<List<WalletTransaction>>(who, "wallet/transactions", ct), ct);
        if (first?.Data is not { } data || (first.ModifiedAt ?? first.ObservedAt) is not { } observed || !IsFresh(first)
            || data.Any(t => !Valid(t))) return ([], null);

        var found = new Dictionary<long, WalletTransaction>();
        foreach (var row in data) found.TryAdd(row.Id, row);
        var until = observed.UtcDateTime;
        var from = until.AddDays(-JournalDays);
        var cursor = found.Values.MinBy(t => t.Id);
        var spans = storage.FillSpans();
        IEnumerable<WalletTransaction> latestPage = data;
        while (cursor is not null)
        {
            var candidates = latestPage.Where(t =>
                spans.Any(span => span.From <= t.Date.UtcDateTime && t.Date.UtcDateTime < span.Until)).ToArray();
            var storedIds = candidates.Length == 0 ? [] : storage.ExistingFills(candidates.Select(t => t.Id));
            var overlap = candidates.FirstOrDefault(t => storedIds.Contains(t.Id));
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
            latestPage = page;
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

    public Task<TradingPerformance> GetPerformanceAsync(IReadOnlyList<StoredCharacter> pilots, DateTime from,
        DateTime until, CancellationToken ct)
    {
        var reports = pilots.Select(who =>
        {
            ct.ThrowIfCancellationRequested();
            return ReadPerformance(who.CharacterId, from, until);
        }).ToArray();
        return Task.FromResult(Combine(reports, from, until));
    }

    internal TradingArchive ReadSellBasis(StoredCharacter pilot, IEnumerable<CharOrder> orders)
        => history.Wallet(pilot.CharacterId).OrderBasis(orders);

    internal PilotPerformance ReadPerformance(long characterId, DateTime from, DateTime until)
    {
        try
        {
            var (archive, journal) = history.Wallet(characterId).Report(from, until);
            return Analyze(archive, journal, from, until, characterId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Analyze(new([], [], [], []), [], from, until, characterId);
        }
    }

    internal sealed record ItemTotals(long TypeId, long Bought, long Sold, long Unmatched,
        decimal Proceeds, decimal MatchedProceeds, decimal Gross, decimal Fees);
    internal sealed record PilotPerformance(bool FillsCovered, bool FeesCovered, bool HasUnallocatedFees,
        decimal UnallocatedFees, IReadOnlyList<ItemTotals> Items, IReadOnlyList<TradingBasisGap> BasisGaps, DateTime? OldestFill);

    internal static PilotPerformance Analyze(TradingArchive archive, IEnumerable<WalletJournalEntry> journal,
        DateTime from, DateTime until, long characterId = 0)
    {
        var window = archive.Fills.LastOrDefault(span => span.From < until);
        var fillsCovered = window is not null && window.From <= from && window.Until >= until;
        var fills = archive.Transactions.Values.Where(t => t.Date.UtcDateTime < until).ToArray();
        var period = fills.Where(t => t.Date.UtcDateTime >= from).ToArray();
        var entries = journal.Where(j => j.Date >= from && j.Date < until).DistinctBy(j => j.Id).ToArray();
        var fees = AttributeFees((IEnumerable<WalletTransaction>?)archive.FeeFills ?? archive.Transactions.Values, entries);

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
            fillsCovered &= archive.FillAnchor ?? (window is not null && fills.Any(t => window.From <= t.Date.UtcDateTime && t.Date.UtcDateTime <= from));

        var personal = fills.Where(t => t.IsPersonal).ToArray();
        var observed = period.Where(t => t.IsPersonal).ToLookup(t => t.TypeId);
        // Keep observed quantities even across backfill gaps. FIFO only uses contiguous fill history.
        var groups = personal.Select(t => (Fill: t, Span: archive.Fills.FirstOrDefault(s =>
                s.From <= t.Date.UtcDateTime && t.Date.UtcDateTime < s.Until)))
            .Where(t => t.Span is not null).ToLookup(t => t.Fill.TypeId);
        var types = observed.Select(g => g.Key).Concat(fees.ByType.Keys).Distinct();
        var recorded = archive.BasisLots.ToLookup(l => l.SaleId);
        var gaps = new List<TradingBasisGap>();
        var items = types.Select(type =>
        {
            var lots = archive.BasisLots.Where(l => l.TypeId == type && l.At.UtcDateTime < until)
                .ToLookup(l => l.LocationId);
            var matched = groups[type].GroupBy(t => (t.Fill.LocationId, t.Span)).Select(segment =>
                Match(segment.Select(t => t.Fill), lots[segment.Key.LocationId].Where(l => l.At.UtcDateTime >= segment.Key.Span!.From),
                    from, (sale, units) =>
                    {
                        if (fillsCovered)
                            gaps.Add(new(characterId, type, sale.LocationId, sale.Date, units, sale.Id, null,
                                recorded[sale.Id].Sum(l => l.Quantity)));
                    })).ToArray();
            var sales = observed[type].Where(t => !t.IsBuy).ToArray();
            var sold = sales.Sum(t => t.Quantity);
            return new ItemTotals(type, observed[type].Where(t => t.IsBuy).Sum(t => t.Quantity), sold,
                sold - matched.Sum(s => s.MatchedUnits), sales.Sum(t => t.UnitPrice * t.Quantity),
                matched.Sum(s => s.MatchedProceeds), matched.Sum(s => s.Gross),
                fees.ByType.GetValueOrDefault(type));
        }).ToArray();
        return new(fillsCovered, feesCovered, fees.HasUnallocated, fees.Unallocated, items, gaps,
            archive.OldestPersonalFill ?? personal.Min(t => (DateTime?)t.Date.UtcDateTime));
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
            var bought = g.Sum(i => i.Bought);
            var sold = g.Sum(i => i.Sold);
            var proceeds = g.Sum(i => i.Proceeds);
            var matched = g.Sum(i => i.MatchedProceeds);
            var attributed = g.Sum(i => i.Fees);
            decimal? gross = fillsCovered && g.All(i => i.Unmatched == 0) ? g.Sum(i => i.Gross) : null;
            var hasFills = fillsCovered || bought > 0 || sold > 0;
            return new TradingItemPerformance(g.Key, hasFills ? bought : null,
                hasFills ? sold : null, proceeds > 0 ? 100 * matched / proceeds : null,
                gross, feesCovered ? attributed : null, feesCovered && !hasUnallocated ? gross - attributed : null,
                matched > 0 ? g.Sum(i => i.Gross) : null, sold > 0 ? proceeds : null);
        }).ToArray();
        long? missing = fillsCovered ? all.Sum(i => i.Unmatched) : null;
        decimal? net = feesCovered && missing == 0 ? all.Sum(i => i.Gross - i.Fees) - fees : null;
        return new(from, until, fillsCovered, feesCovered, missing, net, feesCovered && hasUnallocated ? fees : null, items,
            reports.SelectMany(r => r.BasisGaps).OrderBy(g => g.At).ThenBy(g => g.SaleId).ToArray(),
            reports.Min(r => r.OldestFill));
    }

    internal static bool SameRestingOrder(RestingOrder observation, CharOrder order)
        => observation.Issued == order.Issued && observation.Price == order.Price;

    internal static TradingFillPace? RecentRestingFills(RestingOrderHistory? history, CharOrder order, DateTimeOffset now)
    {
        if (order.IsCorporation || history?.Orders.GetValueOrDefault(order.OrderId) is not { } observation
            || !SameRestingOrder(observation, order) || observation.Remaining != order.VolumeRemain
            || history.At < now - MaxFillAge) return null;
        var from = history.At.AddDays(-TradingFillPace.Days);
        if (observation.FirstSeen > from || observation.Fills.Any(f => f.From < from)) return null;
        return new(observation.Fills.Sum(f => f.Units), history.At);
    }

    internal sealed record OrderBasis(decimal? Cost, TradingBasisGap? Gap);

    internal static Dictionary<long, OrderBasis> SellBases(StoredCharacter pilot, TradingArchive? archive, IEnumerable<CharOrder> orders, DateTime now)
    {
        var result = new Dictionary<long, OrderBasis>();
        if (archive?.Fills.LastOrDefault() is not { } coverage || coverage.Until < now - MaxFillAge) return result;
        var trades = archive.Transactions.Values.Where(t => t.IsPersonal && t.Date.UtcDateTime >= coverage.From
            && t.Date.UtcDateTime < coverage.Until).ToLookup(t => (t.TypeId, t.LocationId));
        var byOrder = archive.BasisLots.ToLookup(l => l.OrderId);
        foreach (var group in orders.Where(o => o.IsBuyOrder != true && !o.IsCorporation)
                     .GroupBy(o => (o.TypeId, o.LocationId)))
        {
            var lots = Match(trades[group.Key], [], now).Remaining;
            foreach (var order in group.OrderBy(o => o.Issued).ThenBy(o => o.OrderId))
            {
                var assigned = new LinkedList<(long Quantity, decimal Price)>(byOrder[order.OrderId]
                    .Where(l => l.TypeId == order.TypeId && l.LocationId == order.LocationId && l.At.UtcDateTime <= coverage.Until)
                    .OrderBy(l => l.At).Select(l => (l.Quantity, l.UnitCost)));
                var (reserved, enteredBasis) = Consume(assigned, order.VolumeRemain);
                var (filled, basis) = Consume(lots, order.VolumeRemain - reserved);
                result[order.OrderId] = reserved + filled == order.VolumeRemain ? new(enteredBasis + basis, null)
                    : new(null, new(pilot.CharacterId, order.TypeId, order.LocationId, new(coverage.Until),
                        order.VolumeRemain - reserved - filled, null, order.OrderId, byOrder[order.OrderId].Sum(l => l.Quantity), pilot.Name));
            }
        }
        return result;
    }

    private sealed record Fifo(long MatchedUnits, decimal MatchedProceeds, decimal Gross,
        LinkedList<(long Quantity, decimal Price)> Remaining);

    private static Fifo Match(IEnumerable<WalletTransaction> fills, IEnumerable<TradingBasisLot> manual, DateTime from,
        Action<WalletTransaction, long>? missing = null)
    {
        var lots = new LinkedList<(long Quantity, decimal Price)>();
        // Wallet fills have no order ID. An order reservation stays with its order.
        var bySale = manual.Where(l => l.OrderId is null && l.SaleId.HasValue).ToLookup(l => l.SaleId!.Value);
        long matched = 0;
        decimal matchedProceeds = 0, gross = 0;
        foreach (var trade in fills.OrderBy(t => t.Date).ThenBy(t => t.Id))
        {
            var inPeriod = trade.Date.UtcDateTime >= from;
            if (trade.IsBuy)
            {
                lots.AddLast((trade.Quantity, trade.UnitPrice));
                continue;
            }

            var (filled, basis) = Consume(lots, trade.Quantity);
            if (filled < trade.Quantity)
            {
                var assigned = new LinkedList<(long Quantity, decimal Price)>(bySale[trade.Id]
                    .Where(l => l.At <= trade.Date).Select(l => (l.Quantity, l.UnitCost)));
                var (additional, enteredBasis) = Consume(assigned, trade.Quantity - filled);
                filled += additional;
                basis += enteredBasis;
            }
            if (!inPeriod) continue;
            if (filled < trade.Quantity) missing?.Invoke(trade, trade.Quantity - filled);
            matched += filled;
            matchedProceeds += filled * trade.UnitPrice;
            gross += filled * trade.UnitPrice - basis;
        }
        return new(matched, matchedProceeds, gross, lots);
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
