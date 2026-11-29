using EveBoardComputer.Computer;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tests.Computer;

public sealed class HistoryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eve-history-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void HistoryStore_SkipsADamagedLine_InsteadOfFailing()
    {
        var store = new HistoryStore(new ComputerOptions { DataPath = _dir });
        store.Add(new Snapshot(DateTime.UtcNow.AddHours(-1), 7, 100, 1000, 0, 50, 30002187, 587));
        // A power cut mid-write leaves half a line (or NUL bytes) at the end of the file
        var file = Directory.GetFiles(_dir, "7-snapshots.jsonl", SearchOption.AllDirectories).Single();
        File.AppendAllText(file, "{\"Time\":\"2026-11-29T1\0\0\0\n");
        store.Add(new Snapshot(DateTime.UtcNow, 7, 150, 1100, 0, 60, 30002187, 587));
        Assert.Equal(2, store.Snapshots(7).Count);
        Assert.NotNull(store.LastSnapshot(7));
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
