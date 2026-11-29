using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

/// <summary>How quiet the engine is with nobody playing, and how fast it comes back (issue #18).</summary>
public sealed class CadenceTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, true, 60)]
    [InlineData(true, false, 60)]   // online on another PC: keep following
    [InlineData(false, true, 60)]   // client open, character select: logging in soon
    [InlineData(false, false, 300)] // nobody playing
    public void OnlinePoll_IsAMinuteWithAClient_FiveMinutesWithout(bool online, bool client, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), Cadence.OnlinePoll(online, client));

    [Fact]
    public void OnlineCheck_ComesAtOnce_WhenAClientAppears()
    {
        var last = T0;
        Assert.False(Cadence.OnlineCheckDue(last, T0.AddMinutes(2), online: false, clientRunning: false, clientAppeared: false));
        Assert.True(Cadence.OnlineCheckDue(last, T0.AddMinutes(5), false, false, false));
        Assert.True(Cadence.OnlineCheckDue(last, T0.AddSeconds(1), false, true, clientAppeared: true));
        Assert.True(Cadence.OnlineCheckDue(last, T0.AddSeconds(60), false, true, false));
        Assert.True(Cadence.OnlineCheckDue(DateTime.MinValue, T0, false, false, false)); // first check
    }

    [Fact]
    public void PositionPause_BacksOffOnFailures_UpToFiveMinutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), Cadence.PositionPause(true, 0));
        Assert.Equal(TimeSpan.FromSeconds(15), Cadence.PositionPause(false, 0));
        Assert.Equal(TimeSpan.FromSeconds(20), Cadence.PositionPause(true, 1));
        Assert.Equal(TimeSpan.FromSeconds(300), Cadence.PositionPause(false, 9));
    }

    [Fact]
    public void Watchers_AndSnapshots_SlowDownOffline()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), Cadence.WatchRound(true));
        Assert.InRange(Cadence.WatchRound(false), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30));
        Assert.InRange(Cadence.SnapshotInterval(false), TimeSpan.FromHours(6), TimeSpan.FromHours(12));

        Assert.True(Cadence.SnapshotDue(null, T0, online: false));
        Assert.True(Cadence.SnapshotDue(T0, T0.AddMinutes(56), online: true));
        Assert.False(Cadence.SnapshotDue(T0, T0.AddHours(3), online: false));
        Assert.True(Cadence.SnapshotDue(T0, T0.AddHours(6), online: false));
        Assert.False(Cadence.ProfileWanted(online: false));
        Assert.True(Cadence.ProfileWanted(online: true));
    }

    [Fact]
    public void Jobs_WaitForTheFullRouteInterval()
    {
        // Polling early can reuse the previous response for another full round.
        var last = T0;
        Assert.False(Cadence.JobDue(last, T0.AddMinutes(5).AddSeconds(2), Cadence.NotificationsEvery));
        Assert.False(Cadence.JobDue(last, T0.AddMinutes(10).AddSeconds(-3), Cadence.NotificationsEvery));
        Assert.True(Cadence.JobDue(last, T0.AddMinutes(10), Cadence.NotificationsEvery));
        Assert.True(Cadence.JobDue(DateTime.MinValue, T0, Cadence.PlanetsEvery));
        // Offline rounds of 20 minutes: planets every other round, still well inside the 2-hour warning window
        Assert.False(Cadence.JobDue(last, T0.AddMinutes(20), Cadence.PlanetsEvery));
        Assert.True(Cadence.JobDue(last, T0.AddMinutes(40), Cadence.PlanetsEvery));
    }

    [Fact]
    public void LogPoll_FightFast_PausedWithoutClient()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(250), Cadence.LogPoll(fighting: true, clientRunning: true));
        Assert.Equal(TimeSpan.FromSeconds(1), Cadence.LogPoll(false, true));
        Assert.Equal(Cadence.PausedLogPoll, Cadence.LogPoll(false, false));
        Assert.True(Cadence.PausedLogPoll <= TimeSpan.FromSeconds(5)); // a login is picked up within seconds
    }

    [Fact]
    public void ClientProbe_IsCached_AndAsksAgainAfterTheCache()
    {
        var calls = 0;
        var running = false;
        var probe = new EveClientProbe(() => { calls++; return running; }, TimeSpan.FromSeconds(4));
        Assert.False(probe.Running(T0));
        running = true;
        Assert.False(probe.Running(T0.AddSeconds(3)));
        Assert.True(probe.Running(T0.AddSeconds(4)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task WaitOrWake_ReturnsEarlyOnASignal_AndAbsorbsExtraSignals()
    {
        var wake = new SemaphoreSlim(0);
        wake.Release(3);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Cadence.WaitOrWake(wake, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(0, wake.CurrentCount);
    }

    [Fact]
    public async Task WaitAsync_OnAFakeClock_WaitsForTheClock_OrTheSignal()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var signal = new SemaphoreSlim(0);

        var waiting = Cadence.WaitAsync(signal, TimeSpan.FromMinutes(5), time, CancellationToken.None);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted); // real time passing does not count
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));

        var woken = Cadence.WaitAsync(signal, TimeSpan.FromMinutes(5), time, CancellationToken.None);
        signal.Release();
        Assert.True(await woken.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, signal.CurrentCount);

        // A wait that timed out took no signal with it
        var late = Cadence.WaitAsync(signal, TimeSpan.FromSeconds(1), time, CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await late.WaitAsync(TimeSpan.FromSeconds(5)));
        signal.Release();
        Assert.Equal(1, signal.CurrentCount);
    }
}
