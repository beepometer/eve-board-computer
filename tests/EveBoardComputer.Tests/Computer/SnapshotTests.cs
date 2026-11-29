using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

/// <summary>
/// Readers on other threads (voice, web, tools, modules) see immutable copies of the pilot session
/// and the fight while the log loop keeps writing: no torn values, no "collection was modified".
/// </summary>
public sealed class SnapshotTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task OverlappingRadiusUpdatesLeaveTheLatestWatchSet()
    {
        using var settings = new SettingsStore(null);
        var pilot = new PilotTracker();
        pilot.SetSde(ReplayEngine.Sde());
        pilot.MoveTo(ReplayEngine.Nourvukaiken, settings.Current.Radius);
        var readTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseTwo = new ManualResetEventSlim();
        var savedTen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.Changed += () =>
        {
            if (settings.Current.Radius == 10) savedTen.TrySetResult();
            pilot.Resize(() =>
            {
                var radius = settings.Current.Radius;
                if (radius == 2)
                {
                    readTwo.TrySetResult();
                    releaseTwo.Wait();
                }
                return radius;
            });
        };

        Task<ComputerConfig> UpdateRadius(int radius) => Task.Factory.StartNew(() => settings.Update(c => c.Radius = radius),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var first = UpdateRadius(2);
        Task<ComputerConfig>? second = null;
        var timeout = TimeSpan.FromSeconds(30);
        try
        {
            await readTwo.Task.WaitAsync(timeout);
            second = UpdateRadius(10);
            await savedTen.Task.WaitAsync(timeout);
        }
        finally
        {
            releaseTwo.Set();
            await first.WaitAsync(timeout);
            if (second is not null) await second.WaitAsync(timeout);
        }
        var before = pilot.Now;
        settings.Update(c => c.ChatIntel = !c.ChatIntel);
        Assert.Same(before, pilot.Now);
        Assert.Equal(10, before.Radius);
        Assert.Equal(4, before.Near[ReplayEngine.Sujarento]);
    }

    [Fact]
    public void PilotSession_Latest_FollowsEveryChange_AndStaysAsItWas()
    {
        var s = new PilotSession();
        Assert.Same(PilotSession.Snapshot.Empty, s.Latest);
        s.Feed("[ 2026.11.29 12:00:00 ] (None) Undocking from Hek VIII - Moon 12 - Boundless Creation Factory to Hek solar system.");
        var undocked = s.Latest;
        Assert.Equal((PilotSession.Where.InSpace, "Hek"), (undocked.State, undocked.System));
        Assert.Equal(T0, undocked.Current(T0)!.Start);

        s.Feed("[ 2026.11.29 12:05:00 ] (combat) 120 from Guristas Despoiler - Smashes");
        s.Feed("[ 2026.11.29 12:06:00 ] (None) Jumping from Hek to Uttindar");
        var now = s.Latest;
        Assert.Equal("Uttindar", now.System);
        Assert.True(now.InCombat(T0.AddMinutes(5).AddSeconds(10)));
        Assert.Equal((120L, 1, "Guristas Despoiler"), (now.Current(T0.AddMinutes(7))!.DamageTaken, now.Current(T0.AddMinutes(7))!.Jumps, now.Current(T0.AddMinutes(7))!.TopAttacker));
        Assert.Equal(T0.AddMinutes(7), now.Current(T0.AddMinutes(7))!.End);
        // The earlier copy did not change underneath its reader
        Assert.Equal(("Hek", 0L), (undocked.System, undocked.Current(T0)!.DamageTaken));

        // Idle: the session ends, and the copy says so
        s.Tick(T0.AddMinutes(40));
        Assert.Null(s.Latest.Current(T0.AddMinutes(40)));
    }

    [Fact]
    public async Task PilotSession_ReadWhileTheLogLoopWrites()
    {
        var s = new PilotSession();
        s.Feed("[ 2026.11.29 12:00:00 ] (None) Undocking from Hek VIII - Moon 12 - Boundless Creation Factory to Hek solar system.");
        using var stop = new CancellationTokenSource();
        var reads = 0;
        using var started = new ManualResetEventSlim();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var snap = s.Latest;
                var r = snap.Current(T0.AddHours(1));
                if (r is not null) Assert.True(r.DamageTaken >= 0 && r.Start == T0);
                reads++;
                started.Set();
            }
        });
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));   // the reader runs before the writer starts
        for (var i = 0; i < 20_000; i++)
        {
            var t = T0.AddSeconds(i / 10);
            // Many attackers: the report sorts them; a live sort under a writer would throw
            s.Feed(t, "combat", $"{10 + i % 50} from Guristas Pilot {i % 97} - Hits");
        }
        stop.Cancel();
        await reader;
        Assert.True(reads > 0);
        Assert.Equal(20_000L * 10 + Enumerable.Range(0, 20_000).Sum(i => (long)(i % 50)) , s.Latest.Current(T0.AddHours(1))!.DamageTaken);
    }

    [Fact]
    public async Task Fight_Read_IsOneConsistentCopy_WhileLinesArrive()
    {
        var f = new FightState { Ship = new FightState.ShipProfile("Rifter", 450, 400, 500, 0, 0, 4.5) };
        using var stop = new CancellationTokenSource();
        var reads = 0;
        using var started = new ManualResetEventSlim();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var v = f.Read(T0.AddSeconds(30));
                // Copies: enumerating them while the log loop adds attackers is safe
                _ = v.Attackers.Sum(a => a.Damage) + v.Tackles.Count;
                _ = f.LogDelaySeconds;
                _ = f.CurrentTarget;
                reads++;
                started.Set();
            }
        });
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));   // the reader runs before the writer starts
        for (var i = 0; i < 5_000; i++)
        {
            var t = T0.AddMilliseconds(i * 5);
            lock (f)
            {
                f.Feed($"[ {t:yyyy.MM.dd HH:mm:ss} ] (combat) {20 + i % 7} from Pilot{i % 40}[TICK](Atron) - Light Neutron Blaster II - Hits", t.AddSeconds(1));
                f.Feed($"[ {t:yyyy.MM.dd HH:mm:ss} ] (combat) 30 to Pilot{i % 40}[TICK](Atron) - 150mm Light AutoCannon II - Hits", t.AddSeconds(1));
            }
        }
        stop.Cancel();
        await reader;
        Assert.True(reads > 0);

        var view = f.Read(T0.AddSeconds(26));
        Assert.True(view.Active);
        Assert.Equal(f.Spoken(T0.AddSeconds(26)), view.Spoken);
        Assert.Equal(40, view.Attackers.Count);
        Assert.NotNull(view.EnemyCounts); // the estimators' results travel with the view
        Assert.Equal(40, view.OnYou);      // players count one each
        Assert.StartsWith("Pilot", view.Target);
        Assert.Equal(view.Hp.ShieldMid / 450, FightState.View.Part(view.Hp.ShieldMid, 450));
    }
}
