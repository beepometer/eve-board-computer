using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Auth;

namespace EveBoardComputer.Tests.Services;

public sealed class TradingLedgerTests
{
    private static readonly DateTime From = new(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Until = From.AddDays(7);

    [Fact]
    public void Analyze_ConsumesEarlierSalesAndKeepsUnlinkedFeesOutOfItemNet()
    {
        var trades = new[] { Fill(1, -2, true, 4, 10), Fill(2, -1, false, 2, 15), Fill(3, 1, false, 2, 14) };
        var archive = Archive(trades);
        var entries = new WalletJournalEntry[]
        {
            Market(trades[2]),
            new() { Id = 80, Date = From, RefType = "brokers_fee", Amount = -3,
                ContextIdType = "station_id", ContextId = 34 },
            new() { Id = 81, Date = From, RefType = "transaction_tax", Amount = -2,
                ContextIdType = "market_transaction_id", ContextId = 3 },
            new() { Id = 82, Date = From, RefType = "contract_brokers_fee", Amount = -100 }
        };
        var report = TradingLedger.Combine([TradingLedger.Analyze(archive, entries, From, Until)], From, Until);

        var item = Assert.Single(report.Items);
        Assert.Equal(100m, item.SalesWithBasisPercent);
        Assert.Equal(8m, item.Gross);
        Assert.Equal(2m, item.Fees);
        Assert.Null(item.Net);
        Assert.Equal(3m, report.UnallocatedFees);
        Assert.Equal(3m, report.Net);
    }

    [Fact]
    public void Analyze_IgnoresFuturePurchasesAndCannotClearFeesFromAPartialJournal()
    {
        var sale = Fill(10, 1, false, 2, 15);
        var archive = Archive([Fill(1, -2, true, 1, 10), sale, Fill(11, 2, true, 4, 10)]);
        archive.Journal.Clear();
        var report = TradingLedger.Combine([TradingLedger.Analyze(archive, [Market(sale)], From, Until)], From, Until);
        var item = Assert.Single(report.Items);
        Assert.True(report.FillsCovered);
        Assert.False(report.FeesCovered);
        Assert.Equal(1L, report.MissingBasis);
        Assert.Equal(50m, item.SalesWithBasisPercent);
        Assert.Equal(5m, item.MatchedGross);
        Assert.Null(item.Gross);
        Assert.Null(item.Fees);
        Assert.Null(item.Net);
        Assert.Null(report.Net);
    }

    [Fact]
    public void Analyze_RequiresCoverageAndACorrespondingFillForEachMarketPosting()
    {
        var archive = Archive([Fill(1, -3, true, 5, 3)]);
        var report = TradingLedger.Combine([TradingLedger.Analyze(archive,
            [Market(Fill(2, 1, false, 5, 10))], From, Until)], From, Until);
        Assert.False(report.FillsCovered);
        Assert.Null(report.MissingBasis);
        Assert.Null(report.Net);
    }

    [Fact]
    public void Analyze_DoesNotCrossAnUnobservedGapForOpeningStock()
    {
        var sale = Fill(2, 1, false, 2, 15);
        var archive = Archive([Fill(1, -10, true, 2, 10), sale]) with
        {
            Fills = [new(From.AddDays(-12), From.AddDays(-6)), new(From.AddDays(-3), Until.AddHours(1))]
        };
        var report = TradingLedger.Combine([TradingLedger.Analyze(archive, [Market(sale)], From, Until)], From, Until);
        Assert.Equal(2L, report.MissingBasis);
        Assert.Equal(0m, Assert.Single(report.Items).SalesWithBasisPercent);
        Assert.Null(report.Net);
    }

    [Fact]
    public async Task ManualBasis_PersistsAndRepairsTheSelectedSaleWithoutBorrowingFromAnotherStation()
    {
        var path = Directory.CreateTempSubdirectory();
        try
        {
            var options = new ComputerOptions { DataPath = path.FullName };
            var history = new HistoryStore(options);
            var purchase = Fill(1, -1, true, 3, 50);
            purchase.LocationId = 60003760;
            var sale = Fill(2, 1, false, 3, 20);
            sale.LocationId = 60008494;
            var span = new LedgerSpan(From.AddDays(-2), Until);
            var archive = history.MergeTradingArchive(42, [purchase, sale], span, span);
            var report = TradingLedger.Analyze(archive, [Market(sale)], From, Until, 42);
            var gap = Assert.Single(report.BasisGaps);
            Assert.Equal(3, gap.Units);
            Assert.Equal(sale.Id, gap.SaleId);
            var ledger = new TradingLedger(null!, history);
            await ledger.AddBasisAsync(gap, 2, 5, TradingLotSource.Transfer, default);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => ledger.AddBasisAsync(gap, 2, 5, TradingLotSource.Transfer, default));

            archive = new HistoryStore(options).ReadTradingArchive(42);
            Assert.Equal(TradingLotSource.Transfer, Assert.Single(archive.BasisLots).Source);
            report = TradingLedger.Analyze(archive, [Market(sale)], From, Until, 42);
            gap = Assert.Single(report.BasisGaps);
            Assert.Equal(1, gap.Units);
            await ledger.AddBasisAsync(gap, 1, 8, TradingLotSource.Manufactured, default);
            archive = new HistoryStore(options).ReadTradingArchive(42);
            report = TradingLedger.Analyze(archive, [Market(sale)], From, Until, 42);
            Assert.Empty(report.BasisGaps);
            Assert.Equal(42m, Assert.Single(report.Items).Gross);
        }
        finally { path.Delete(recursive: true); }
    }

    [Fact]
    public void RecentFills_RequiresAContinuousRecentWeek()
    {
        var stamp = Until.AddMinutes(-10);
        var fill = Fill(1, 1, true, 5, 10);
        var archive = Archive([fill]) with { Fills = [new(stamp.AddDays(-7), stamp)] };
        var recent = TradingLedger.RecentFills(archive, Until);
        Assert.Equal(5, Assert.Single(recent!).Value);
        Assert.Null(TradingLedger.RecentFills(archive, Until.AddMinutes(21)));
        archive.Fills[0] = new(stamp.AddDays(-6), stamp);
        Assert.Null(TradingLedger.RecentFills(archive, Until));
    }

    [Fact]
    public void ManualOpeningLot_IsReservedOnceAcrossOrdersAndFollowsTheUnitsIntoASale()
    {
        var now = From.AddDays(4);
        var opening = new DateTimeOffset(From.AddDays(1));
        var priorSale = Fill(1, 0, false, 2, 15);
        var laterSale = Fill(2, 2, false, 1, 20);
        var archive = Archive([priorSale, laterSale]) with { Fills = [new(From.AddDays(-4), now)] };
        archive.BasisLots.Add(new(34, 0, opening, 3, 5, TradingLotSource.OlderLot, null, 43));
        var pilot = new StoredCharacter(1, "Trader", "", [], new(now));
        var orders = new[] { new CharOrder { OrderId = 42, TypeId = 34, Issued = From, VolumeRemain = 1 },
            new CharOrder { OrderId = 43, TypeId = 34, Issued = From.AddDays(1), VolumeRemain = 2 } };

        var bases = TradingLedger.SellBases(pilot, archive, orders, now);
        Assert.Null(bases[42].Cost);
        Assert.Equal(1, bases[42].Gap!.Units);
        Assert.Equal(10, bases[43].Cost);
        var report = TradingLedger.Analyze(archive, [Market(priorSale), Market(laterSale)], From, now);
        Assert.Equal(priorSale.Id, Assert.Single(report.BasisGaps).SaleId);
        Assert.Equal(15m, Assert.Single(report.Items).Gross);
    }

    private static TradingArchive Archive(IEnumerable<WalletTransaction> trades)
    {
        var span = new LedgerSpan(From.AddDays(-3), Until.AddHours(1));
        return new(trades.ToDictionary(t => t.Id), [span], [span], []);
    }

    private static WalletTransaction Fill(long id, int day, bool buy, long quantity, decimal price) => new()
    {
        Id = id, JournalRefId = 200 + id, IsPersonal = true, IsBuy = buy, Date = From.AddDays(day),
        TypeId = 34, Quantity = quantity, UnitPrice = price
    };

    private static WalletJournalEntry Market(WalletTransaction trade) => new()
    {
        Id = trade.JournalRefId, Date = trade.Date.UtcDateTime, RefType = "market_transaction",
        Amount = (double)(trade.UnitPrice * trade.Quantity)
    };
}
