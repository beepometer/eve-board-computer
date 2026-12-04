using System.Text;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Computer;

/// <summary>History store reads only what it needs: remembered last snapshot, indexed wallet rows, file tails (#22).</summary>
public sealed class HistoryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eve-history-tail-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private HistoryStore NewStore() => new(new ComputerOptions { DataPath = _dir });
    private string FileOf(string name) => Directory.GetFiles(_dir, name, SearchOption.AllDirectories).Single();
    private static Snapshot Snap(DateTime t, long id = 1, double wallet = 1) => new(t, id, wallet, 1000, 0, 50, 30002187, 587);
    private static WalletJournalEntry Entry(long id) => new() { Id = id, Date = DateTime.UtcNow, RefType = "bounty_prizes", Amount = id };

    [Fact]
    public async Task ConcurrentStores_AppendEachJournalIdOnce()
    {
        var first = NewStore();
        var second = NewStore();
        var entry = Entry(1);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> Merge(HistoryStore store)
        {
            await start.Task;
            return store.MergeJournal(1, [entry]);
        }

        var tasks = new[] { Merge(first), Merge(second) };
        start.SetResult();
        Assert.Equal(1, (await Task.WhenAll(tasks)).Sum());
        Assert.Single(first.Journal(1));
    }

    [Fact]
    public void Journal_DuplicateRowsContributeOnceToTotals()
    {
        var store = NewStore();
        var bounty = Entry(1);
        bounty.Amount = 10_000_000;
        store.MergeJournal(1, [bounty]);
        Assert.Equal(0, NewStore().MergeJournal(1, [bounty]));

        Assert.Equal(10_000_000d, store.Journal(1).Sum(j => j.Amount ?? 0));
    }

    [Fact]
    public void NetWorthTrend_UsesOnlyCompleteSnapshots()
    {
        var complete = Snap(DateTime.UtcNow.AddDays(-3), wallet: 100_000_000) with { AssetValue = 900_000_000, BuyEscrow = 20_000_000, SellStock = 70_000_000 };
        var walletOnly = complete with { Time = complete.Time.AddDays(1), AssetValue = null };
        var assetsOnly = complete with { Time = complete.Time.AddDays(2), Wallet = null };
        var missingSellStock = complete with { Time = complete.Time.AddDays(3), SellStock = null };

        Assert.Equal(100_000_000d, walletOnly.Wallet);
        Assert.Equal(900_000_000d, assetsOnly.AssetValue);
        Assert.All(new[] { walletOnly, assetsOnly, missingSellStock }, s => Assert.Null(s.NetWorth));
        Assert.Null(HistoryTools.NetWorthTrend([complete, walletOnly, assetsOnly, missingSellStock]).Change);
        Assert.Equal(25d, HistoryTools.NetWorthTrend([complete, walletOnly, assetsOnly,
            complete with { Time = complete.Time.AddDays(3), Wallet = 100_000_025 }]).Change);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(64 * 1024)]
    public void ReadLinesBackward_ReturnsEveryLineInReverse_AcrossChunks(int chunk)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "lines.txt");
        File.WriteAllText(path, "alpha\r\n\nbeta ✓ Ærø\ngamma\ndelta-without-newline", new UTF8Encoding(false));

        var lines = HistoryStore.ReadLinesBackward(path, chunk).ToList();

        Assert.Equal(["delta-without-newline", "gamma", "beta ✓ Ærø", "alpha"], lines);
    }

    [Fact]
    public void LastSnapshot_IsRemembered_AndFollowsOwnAndForeignAppends()
    {
        var store = NewStore();
        var t0 = DateTime.UtcNow.AddHours(-3);
        Assert.Null(store.LastSnapshot(1));
        store.Add(Snap(t0));
        Assert.Equal(t0, store.LastSnapshot(1));

        var t1 = t0.AddHours(1);
        store.Add(Snap(t1));
        Assert.Equal(t1, store.LastSnapshot(1));

        // Another process (desktop and MCP server) appends: the length changed, so the tail is read again.
        var t2 = t1.AddHours(1);
        NewStore().Add(Snap(t2));
        Assert.Equal(t2, store.LastSnapshot(1));
    }

    [Fact]
    public void LastSnapshot_SkipsADamagedTail()
    {
        var store = NewStore();
        var t = DateTime.UtcNow.AddHours(-1);
        store.Add(Snap(t));
        File.AppendAllText(FileOf("1-snapshots.jsonl"), "{\"Time\":\"2026-11-29T1\0\0\0");

        Assert.Equal(t, store.LastSnapshot(1));
    }

    [Fact]
    public void SnapshotsSince_ReadsTheTail_AndSkipsDamagedLines()
    {
        var store = NewStore();
        var now = DateTime.UtcNow;
        for (var h = 100; h >= 0; h--)
            store.Add(Snap(now.AddHours(-h), wallet: h));
        File.AppendAllText(FileOf("1-snapshots.jsonl"), "{broken\n");
        store.Add(Snap(now.AddMinutes(1), wallet: -1));

        var recent = store.Snapshots(1, now.AddHours(-2.5));

        Assert.Equal([2.0, 1.0, 0.0, -1.0], recent.Select(s => s.Wallet!.Value));
        Assert.Equal(102, store.Snapshots(1).Count);
    }

    [Fact]
    public void MergeJournal_DeduplicatesAcrossIndependentStores()
    {
        var store = NewStore();
        Assert.Equal(2, store.MergeJournal(1, [Entry(1), Entry(2)]));
        Assert.Equal(1, store.MergeJournal(1, [Entry(2), Entry(3), Entry(3)]));

        // Another instance writes ID 4; this one must not write it again.
        Assert.Equal(1, NewStore().MergeJournal(1, [Entry(1), Entry(4)]));
        Assert.Equal(1, store.MergeJournal(1, [Entry(4), Entry(5)]));

        Assert.Equal([1L, 2, 3, 4, 5], store.Journal(1).Select(j => j.Id).Order());
    }

    [Fact]
    public void FillAndJournalEvidenceRollsBackAsOneTransaction()
    {
        var store = NewStore();
        var now = DateTime.UtcNow;
        var wallet = store.Wallet(1);
        IEnumerable<WalletJournalEntry> Interrupted()
        {
            yield return Entry(1);
            throw new InvalidOperationException("Interrupted capture");
        }

        Assert.Throws<InvalidOperationException>(() => wallet.Merge(
            [new WalletTransaction { Id = 1, Date = now }], new(now.AddDays(-1), now),
            Interrupted(), new(now.AddDays(-1), now)));
        var report = NewStore().Wallet(1).Report(now.AddDays(-1), now.AddDays(1));
        Assert.Empty(report.Archive.Transactions);
        Assert.Empty(report.Archive.Fills);
        Assert.Empty(report.Journal);
    }

    [Fact]
    public void Journal_SeeksDateRangeAfterLateBackfill()
    {
        var store = NewStore();
        var now = DateTime.UtcNow;
        var current = Entry(1);
        current.Date = now;
        var older = Entry(2);
        older.Date = now.AddDays(-300);
        var future = Entry(3);
        future.Date = now.AddDays(1);
        store.MergeJournal(1, [current, future]);
        NewStore().MergeJournal(1, [older]);

        Assert.Equal([2L, 1L, 3L], store.Journal(1).Select(j => j.Id));
        Assert.Equal(1L, Assert.Single(store.Wallet(1).Journal(now, now.AddDays(1))).Id);
    }

    [Fact]
    public void UsualIskPerHour_UsesOnlyTheLast60Days()
    {
        var store = NewStore();
        PilotSession.Report S(DateTime start, double isk) => new(start, start.AddHours(1), null, isk, 1, 0, 0, null, 0, 0, 10);
        var now = DateTime.UtcNow;
        for (var i = 0; i < 5; i++) store.AddSession(1, S(now.AddDays(-90 + i), 1e9)); // too old
        store.AddSession(1, S(now.AddDays(-3), 10e6));
        store.AddSession(1, S(now.AddDays(-2), 20e6));
        Assert.Null(store.UsualIskPerHour(1)); // only two recent ones
        store.AddSession(1, S(now.AddDays(-1), 30e6));

        Assert.Equal(20e6, store.UsualIskPerHour(1)!.Value, 0);
        Assert.Equal(8, store.Sessions(1).Count);
    }

    [Fact]
    public void HistoryStore_SkipsADamagedLine_InsteadOfFailing()
    {
        var store = new HistoryStore(new ComputerOptions { DataPath = _dir });
        store.Add(new Snapshot(DateTime.UtcNow.AddHours(-1), 7, 100, 1000, 0, 50, 30002187, 587));
        // A power cut mid-write leaves half a line (or NUL bytes) at the end of the file
        var file = Directory.GetFiles(_dir, "7-snapshots.jsonl", SearchOption.AllDirectories).Single();
        File.AppendAllText(file, "{\"Time\":\"2026-11-29T1\0\0\0");
        store = new HistoryStore(new ComputerOptions { DataPath = _dir });
        store.Add(new Snapshot(DateTime.UtcNow, 7, 150, 1100, 0, 60, 30002187, 587));
        Assert.Equal(2, store.Snapshots(7).Count);
        Assert.NotNull(store.LastSnapshot(7));
    }

    [Fact]
    public void ANewSessionSurvivesAnUnterminatedLineFromThePreviousRun()
    {
        var now = DateTime.UtcNow;
        var store = NewStore();
        PilotSession.Report Report(DateTime start, double isk) => new(start, start.AddHours(1), null, isk, 1, 0, 0, null, 0, 0, 10);
        store.AddSession(1, Report(now.AddHours(-2), 10));
        File.AppendAllText(FileOf("1-sessions.jsonl"), "{broken");
        NewStore().AddSession(1, Report(now.AddHours(-1), 20));
        Assert.Equal(2, NewStore().Sessions(1).Count);
    }

    [Fact]
    public void HistoryStore_RoundTripsSnapshotsAndDeduplicatesJournal()
    {
        var store = new HistoryStore(new ComputerOptions { DataPath = _dir });
        store.Add(new Snapshot(DateTime.UtcNow.AddHours(-2), 1, 100, 1000, 0, 50, 30002187, 587));
        store.Add(new Snapshot(DateTime.UtcNow, 1, 150, 1100, 0, 60, 30002187, 587));

        Assert.Equal(2, store.Snapshots(1).Count);
        Assert.Single(store.Snapshots(1, DateTime.UtcNow.AddHours(-1)));

        var e1 = new WalletJournalEntry { Id = 10, Date = DateTime.UtcNow, RefType = "bounty_prizes", Amount = 5 };
        var e2 = new WalletJournalEntry { Id = 11, Date = DateTime.UtcNow, RefType = "bounty_prizes", Amount = 7 };
        Assert.Equal(2, store.MergeJournal(1, [e1, e2]));
        Assert.Equal(0, store.MergeJournal(1, [e1, e2]));
        Assert.Equal(2, store.Journal(1).Count);
    }
}
