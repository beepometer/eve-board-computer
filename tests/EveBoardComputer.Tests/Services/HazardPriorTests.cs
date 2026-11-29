using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Services;

/// <summary>
/// The hour-of-week hazard prior from recorded zKillboard stats answers (offline): parsing both
/// heatmap shapes, smoothing, the weekly cache with its lookup budget, and the prior's effect on
/// the camp and gang scores.
/// </summary>
public sealed class HazardPriorTests : IDisposable
{
    private const long Busy = 30002537, Quiet = 30000001;
    // A Saturday 23:30 UTC (the busiest bucket of the busy system) and a Tuesday 05:30 UTC
    private static readonly DateTime SaturdayNight = new(2026, 11, 28, 23, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime TuesdayMorning = new(2026, 11, 24, 5, 30, 0, DateTimeKind.Utc);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-hazard-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (DirectoryNotFoundException) { } catch (IOException) { }
    }

    private static JsonElement Activity(string fixture)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", fixture)));
        return doc.RootElement.GetProperty("activity").Clone();
    }

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly JsonElement Zero = JsonSerializer.SerializeToElement(
        Enumerable.Range(0, 7).ToDictionary(day => day, _ => new int[24]));

    /// <summary>zKillboard as two recorded answers; counts the lookups.</summary>
    private sealed class FixtureSource : IHazardSource
    {
        public List<long> Asked { get; } = [];
        public Exception? Fail { get; set; }

        public JsonElement? Override { get; set; }

        public Task<JsonElement> ActivityAsync(long systemId, CancellationToken ct)
        {
            Asked.Add(systemId);
            if (Fail is { } f) throw f;
            return Task.FromResult(Override ?? (systemId switch
            {
                Busy => Activity("zkill-stats-busy.json"),
                Quiet => Activity("zkill-stats-quiet.json"),
                _ => Zero
            }));
        }
    }

    [Fact]
    public void Heatmap_BothShapes_ParseInto168Buckets()
    {
        var dense = HazardProfile.Counts(Activity("zkill-stats-busy.json"));
        Assert.Equal(168, dense.Length);
        Assert.Equal(1129, dense[0]);                      // Sunday 00:00
        Assert.Equal(1181, dense[167]);                    // Saturday 23:00
        Assert.Equal(31494, dense.Sum());

        var sparse = HazardProfile.Counts(Activity("zkill-stats-quiet.json"));
        Assert.Equal(17, sparse.Sum());                    // days as {"hour": count}, Wednesday missing
        Assert.Equal(2, sparse[2 * 24 + 11]);              // Tuesday 11:00
        Assert.Equal(0, sparse[3 * 24 + 11]);
    }

    [Fact]
    public void Smoothing_KeepsTheTotal_AndSpreadsLoneKills()
    {
        var counts = HazardProfile.Counts(Activity("zkill-stats-quiet.json"));
        var perHour = HazardProfile.Smooth(counts);
        Assert.Equal(counts.Sum(), perHour.Sum() * HazardProfile.WindowWeeks, 1);
        // Sunday 12:00 had the only Sunday kill: its neighbours and other days' noon share it now
        Assert.True(perHour[11] > 0 && perHour[13] > 0 && perHour[1 * 24 + 12] > 0);
        Assert.True(perHour[12] < 1 / HazardProfile.WindowWeeks);
    }

    [Fact]
    public void Profile_SaysUsuallyBusyOrQuiet_AndShiftsTheOdds()
    {
        var busy = HazardProfile.FromActivity(Busy, Activity("zkill-stats-busy.json"), SaturdayNight);
        Assert.Equal(31494, busy.Kills);
        Assert.True(busy.At(SaturdayNight) > 50, $"{busy.At(SaturdayNight)} kills/h");
        Assert.Equal("usually busy at this hour", busy.Usually(SaturdayNight));
        Assert.Equal(1, busy.LogitShift(SaturdayNight));

        var quiet = HazardProfile.FromActivity(Quiet, Activity("zkill-stats-quiet.json"), SaturdayNight);
        Assert.Equal("usually quiet at this hour", quiet.Usually(TuesdayMorning));
        Assert.Equal(-1, quiet.LogitShift(TuesdayMorning));

        var none = HazardProfile.FromActivity(42, Zero, SaturdayNight);
        Assert.Equal((0, "usually quiet at this hour"), (none.Kills, none.Usually(SaturdayNight)));
    }

    [Fact]
    public async Task Service_LooksUpOncePerWeek_KeepsItOnDisk_AndStaysInBudget()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(SaturdayNight));
        var source = new FixtureSource();
        var service = new HazardPriorService(new HazardPriorStore(_folder), source, time);

        Assert.Equal(2, await service.EnsureAsync([Busy, Quiet, Busy], 5, CancellationToken.None));
        Assert.Equal([Busy, Quiet], source.Asked);
        Assert.True(File.Exists(Path.Combine(_folder, HazardPriorStore.FileName)));

        // Six days later: still fresh, nothing asked
        time.Advance(TimeSpan.FromDays(6));
        Assert.Equal(0, await service.EnsureAsync([Busy, Quiet], 5, CancellationToken.None));
        Assert.Equal(2, source.Asked.Count);

        // Another process (Claude's tools) reads the same file
        var other = new HazardPriorStore(_folder);
        Assert.Equal("usually busy at this hour", other.Get(Busy)!.Usually(SaturdayNight));

        // After a week it is looked up again; at most `max` per round
        time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, await service.EnsureAsync([Busy, Quiet], 1, CancellationToken.None));

        // The daily budget caps lookups whatever is asked
        var many = Enumerable.Range(1, 100).Select(i => 31_000_000L + i).ToList();
        await service.EnsureAsync(many, 100, CancellationToken.None);
        Assert.Equal(2 + HazardPriorService.DailyBudget, source.Asked.Count); // the two from eight days ago don't count
        Assert.Equal(0, service.Budget);
        time.Advance(TimeSpan.FromDays(1.1));
        Assert.Equal(HazardPriorService.DailyBudget, service.Budget);
    }

    [Theory]
    [InlineData("{\"0\":[0,0,0]}")]
    [InlineData("{\"0\":[0,null]}")]
    [InlineData("{\"0\":{\"1\":null}}")]
    [InlineData("{\"0\":{\"1\":1e400}}")]
    [InlineData("{}")]
    [InlineData("{")]
    public async Task InvalidHeatmapsPreserveTheLastGoodPriorAndBackOff(string json)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(SaturdayNight.AddDays(8)));
        var source = new FixtureSource();
        try { source.Override = Parse(json); }
        catch (JsonException ex) { source.Fail = ex; }
        var store = new HazardPriorStore(_folder);
        store.Put(HazardProfile.FromActivity(Busy, Activity("zkill-stats-busy.json"), SaturdayNight));
        var service = new HazardPriorService(store, source, time);

        Assert.Equal(0, await service.EnsureAsync([Busy, Quiet], 2, default));
        Assert.Equal([Busy, Quiet], source.Asked);
        Assert.Equal(0, store.LogitShift(Quiet, SaturdayNight));
        Assert.Equal(1, store.LogitShift(Busy, SaturdayNight));
        Assert.Equal(SaturdayNight, new HazardPriorStore(_folder).Get(Busy)!.FetchedAt);

        source.Fail = null;
        source.Override = Zero;
        Assert.Equal(0, await service.EnsureAsync([Busy, Quiet], 2, default));
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(2, await service.EnsureAsync([Busy, Quiet], 2, default));
        Assert.Equal(0, store.Get(Busy)!.Kills);
        Assert.Equal(-1, store.LogitShift(Quiet, SaturdayNight));
    }

    [Fact]
    public async Task BusyZkill_StopsTheRound_AndStoresNothing()
    {
        var source = new FixtureSource { Fail = new ZkillBusyException(429, TimeSpan.FromMinutes(2)) };
        var service = new HazardPriorService(new HazardPriorStore(_folder), source, new FakeTimeProvider(new DateTimeOffset(SaturdayNight)));
        await Assert.ThrowsAsync<ZkillBusyException>(() => service.EnsureAsync([Busy, Quiet], 5, CancellationToken.None));
        Assert.Single(source.Asked);
        Assert.Null(service.Store.Get(Busy));
    }

    [Fact]
    public async Task ConcurrentStoresBothPreserveTheirNewProfiles()
    {
        using var barrier = new Barrier(2);
        var a = new HazardPriorStore(_folder);
        var b = new HazardPriorStore(_folder);

        void Save(HazardPriorStore store, long first)
        {
            for (var i = 0; i < 10; i++)
            {
                Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(15)));
                store.Put(HazardProfile.FromActivity(first + i, Zero, SaturdayNight));
            }
        }

        await Task.WhenAll(Task.Run(() => Save(a, Busy)), Task.Run(() => Save(b, Quiet)));

        var reopened = new HazardPriorStore(_folder);
        for (var i = 0; i < 10; i++)
        {
            Assert.NotNull(reopened.Get(Busy + i));
            Assert.NotNull(reopened.Get(Quiet + i));
        }
    }

    [Fact]
    public void Visits_AreCounted_AndDecideWhatIsFrequented()
    {
        var store = new HazardPriorStore(_folder);
        var sde = Computer.Replay.ReplayEngine.Sde();
        const long tama = Computer.Replay.ReplayEngine.Tama, nourvukaiken = Computer.Replay.ReplayEngine.Nourvukaiken;
        Assert.False(HazardPriorService.Frequented(sde, tama, store.Visits(tama)));
        store.NoteVisit(tama, SaturdayNight);
        Assert.True(HazardPriorService.Frequented(sde, tama, store.Visits(tama)));            // low-sec: the first visit
        store.NoteVisit(nourvukaiken, SaturdayNight);
        store.NoteVisit(nourvukaiken, SaturdayNight);
        Assert.False(HazardPriorService.Frequented(sde, nourvukaiken, store.Visits(nourvukaiken))); // high-sec: three visits
        store.NoteVisit(nourvukaiken, SaturdayNight);
        Assert.True(HazardPriorService.Frequented(sde, nourvukaiken, store.Visits(nourvukaiken)));
        store.Flush();
        Assert.Equal(3, new HazardPriorStore(_folder).Visits(nourvukaiken));
    }

    [Fact]
    public void ThePrior_ShiftsCampAndGangProbabilities()
    {
        var busy = HazardProfile.FromActivity(Busy, Activity("zkill-stats-busy.json"), SaturdayNight);
        var quiet = HazardProfile.FromActivity(Quiet, Activity("zkill-stats-quiet.json"), SaturdayNight);
        double Shift(long system, DateTime t) => system == Busy ? busy.LogitShift(t) : system == Quiet ? quiet.LogitShift(t) : 0;

        ThreatField Field(Func<long, DateTime, double>? prior)
        {
            var f = new ThreatField(prior);
            var gang = new List<ThreatField.Attacker> { new(1, 900, 99, 420, "Thrasher", false), new(2, 900, 99, 420, "Thrasher", false) };
            foreach (var system in new[] { Busy, Quiet })
            {
                f.Add(new(SaturdayNight.AddMinutes(-12), system, 50_000_001 + system, 28, "ship", false, gang));
                f.Add(new(SaturdayNight.AddMinutes(-2), system, 50_000_001 + system, 25, "ship", false, gang));
            }
            return f;
        }

        var plain = Field(null).Camps(SaturdayNight).ToDictionary(c => c.SystemId);
        var primed = Field(Shift).Camps(SaturdayNight).ToDictionary(c => c.SystemId);
        Assert.Equal(plain[Busy].Probability, plain[Quiet].Probability);              // the same kills, no prior: the same score
        Assert.True(primed[Busy].Probability > plain[Busy].Probability);
        Assert.True(primed[Quiet].Probability < plain[Quiet].Probability);
        Assert.Contains("usually busy at this hour", primed[Busy].Reasons);
        Assert.Contains("usually quiet at this hour", primed[Quiet].Reasons);

        Assert.True(ThreatField.GangProbability(3, 2, TimeSpan.FromMinutes(2), 1) > ThreatField.GangProbability(3, 2, TimeSpan.FromMinutes(2), 0));
        Assert.True(ThreatField.GangProbability(3, 2, TimeSpan.FromMinutes(2), -1) < ThreatField.GangProbability(3, 2, TimeSpan.FromMinutes(2), 0));
    }
}
