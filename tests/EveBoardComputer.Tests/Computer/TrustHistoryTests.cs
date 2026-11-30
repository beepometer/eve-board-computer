using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class TrustHistoryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-history-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);

    private JsonLineStore<Debrief> Debriefs() => new(_folder, TrustFeature.DebriefsFile, d => d.Id);

    private static Debrief DebriefAt(int i) => DebriefBuilder.Build($"d{i}", T0.AddMinutes(i), T0.AddMinutes(i), null, null, 0, 0,
        [], [], false, "combat ended", null);

    private static void AddPrediction(PredictionLedger ledger, int i)
    {
        var at = T0.AddHours(i);
        ledger.Open(new Prediction($"p{i}", at, "threat.camp", "camp", 0.8, "likely", 1, "Gate", at.AddMinutes(30), "Camp", GateId: 10));
        ledger.Feed(new Evidence.Kill(at.AddMinutes(1), 1, 10, false, false, false, false, null, [], 0));
    }

    [Fact]
    public void AFailedFirstReadDoesNotLoseHistoryOrQueuedWrites()
    {
        var initial = Debriefs();
        initial.Put(DebriefAt(0));
        initial.Put(DebriefAt(1));

        var store = Debriefs();
        using (var locked = File.Open(store.FilePath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(store.All());
            store.Put(DebriefAt(2));
        }
        var beforeRead = File.ReadAllBytes(store.FilePath!);
        Assert.Equal(["d0", "d1", "d2"], store.All().Select(d => d.Id));
        Assert.NotNull(store.Find("d2"));
        Assert.Equal(beforeRead, File.ReadAllBytes(store.FilePath!));

        store.Put(DebriefAt(3));
        store.Put(DebriefAt(2) with { Lost = true });

        var reopened = Debriefs().All();
        Assert.Equal(["d0", "d1", "d2", "d3"], reopened.Select(d => d.Id));
        Assert.True(reopened[2].Lost);
    }

    [Fact]
    public void BothWritersPreserveRecordsOnEitherSideOfATruncatedLine()
    {
        var debriefs = Debriefs();
        debriefs.Put(DebriefAt(0));
        var ledger = new PredictionLedger(_folder);
        AddPrediction(ledger, 0);
        File.AppendAllText(debriefs.FilePath!, "{\"id\":");
        File.AppendAllText(ledger.Path!, "{\"prediction\":");

        Debriefs().Put(DebriefAt(1));
        AddPrediction(new PredictionLedger(_folder), 1);

        Assert.Equal(["d0", "d1"], Debriefs().All().Select(d => d.Id));
        Assert.Equal(["p0", "p1"], new PredictionLedger(_folder).Outcomes().Select(o => o.Prediction.Id));
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
