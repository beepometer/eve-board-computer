using System.Diagnostics;

namespace EveBoardComputer.Computer;

/// <summary>
/// How often the board computer looks at things, depending on whether the pilot is in game.
/// With nobody playing it runs all day next to everything else, so it slows right down; a client
/// starting brings it back at once. Pure: the loops ask, these answer.
/// </summary>
internal static class Cadence
{
    /// <summary>ESI online check: every minute in game or with a client open (logging in), else every 5 minutes.</summary>
    public static TimeSpan OnlinePoll(bool online, bool clientRunning)
        => online || clientRunning ? TimeSpan.FromSeconds(60) : TimeSpan.FromMinutes(5);

    /// <summary>The position loop's own wake-up (location every 10 s in game; offline it only probes for a client).</summary>
    public static TimeSpan PositionPause(bool online, int failures)
    {
        var pause = TimeSpan.FromSeconds(online ? 10 : 15);
        // ESI having a bad minute: wait longer each time (up to 5 minutes)
        return failures > 0 ? TimeSpan.FromSeconds(Math.Min(300, pause.TotalSeconds * Math.Pow(2, Math.Min(failures, 5)))) : pause;
    }

    /// <summary>Check ESI now: the interval passed, or a client just appeared (the pilot is logging in).</summary>
    public static bool OnlineCheckDue(DateTime lastCheck, DateTime now, bool online, bool clientRunning, bool clientAppeared)
        => clientAppeared || now - lastCheck >= OnlinePoll(online, clientRunning);

    /// <summary>One watcher round (skills, industry, notifications, orders): 5 minutes in game, 20 minutes otherwise.</summary>
    public static TimeSpan WatchRound(bool online) => online ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(20);

    /// <summary>History snapshot (wallet, SP, assets): hourly in game, every 6 hours otherwise.</summary>
    public static TimeSpan SnapshotInterval(bool online) => online ? TimeSpan.FromMinutes(55) : TimeSpan.FromHours(6);

    public static bool SnapshotDue(DateTime? last, DateTime now, bool online) => last is not { } l || now - l >= SnapshotInterval(online);

    /// <summary>
    /// A watcher job with its own interval (notifications, orders, PI): due when the interval has
    /// passed, less a minute of slack so a 5-minute round lands on a 10-minute job every other round.
    /// </summary>
    public static bool JobDue(DateTime last, DateTime now, TimeSpan interval) => now - last >= interval - TimeSpan.FromMinutes(1);

    /// <summary>Watcher jobs with their own pace (ESI caches notifications 10 minutes; orders and PI change slowly).</summary>
    public static readonly TimeSpan NotificationsEvery = TimeSpan.FromMinutes(10), OrdersEvery = TimeSpan.FromMinutes(15),
        PlanetsEvery = TimeSpan.FromMinutes(30), ContractsEvery = TimeSpan.FromMinutes(30);

    /// <summary>The fit only changes in game: the periodic ship profile runs only while online (undock forces one).</summary>
    public static bool ProfileWanted(bool online) => online;

    /// <summary>Log tailing: four reads a second in a fight, one otherwise, paused (but probing) without a client.</summary>
    public static TimeSpan LogPoll(bool fighting, bool clientRunning)
        => fighting ? TimeSpan.FromMilliseconds(250) : clientRunning ? TimeSpan.FromSeconds(1) : PausedLogPoll;

    /// <summary>How often a paused log loop checks whether a client started (and ends idle sessions).</summary>
    public static readonly TimeSpan PausedLogPoll = TimeSpan.FromSeconds(5);

    /// <summary>Wait for the interval or a wake-up signal, whichever comes first; extra signals are absorbed.</summary>
    public static async Task WaitOrWake(SemaphoreSlim wake, TimeSpan interval, CancellationToken stop, TimeProvider? time = null)
    {
        if (await WaitAsync(wake, interval, time, stop))
            while (wake.Wait(0)) { }
    }

    /// <summary>
    /// <see cref="SemaphoreSlim.WaitAsync(TimeSpan, CancellationToken)"/> on the given clock (a fake one in tests):
    /// true when signalled, false when the interval passed first.
    /// </summary>
    public static async Task<bool> WaitAsync(SemaphoreSlim signal, TimeSpan interval, TimeProvider? time, CancellationToken stop)
    {
        if (time is null || ReferenceEquals(time, TimeProvider.System))
            return await signal.WaitAsync(interval, stop);
        if (signal.Wait(0)) return true;
        using var both = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var signalled = signal.WaitAsync(both.Token);
        var elapsed = interval == Timeout.InfiniteTimeSpan ? Task.Delay(Timeout.Infinite, both.Token)
            : Task.Delay(interval < TimeSpan.Zero ? TimeSpan.Zero : interval, time, both.Token);
        await Task.WhenAny(signalled, elapsed);
        both.Cancel(); // the loser gives up (a cancelled wait takes no signal)
        try { await signalled; } catch (OperationCanceledException) { }
        stop.ThrowIfCancellationRequested();
        return signalled.IsCompletedSuccessfully;
    }
}

/// <summary>
/// Is an EVE client running on this PC (exefile.exe)? Cached for a few seconds because three loops
/// ask. Anything but Windows, or a failed probe, counts as running: never go quiet by mistake.
/// </summary>
public sealed class EveClientProbe(Func<bool>? probe = null, TimeSpan? cache = null)
{
    private readonly Func<bool> _probe = probe ?? Default;
    private readonly TimeSpan _cache = cache ?? TimeSpan.FromSeconds(4);
    private readonly object _lock = new();
    private DateTime _at = DateTime.MinValue;
    private bool _running = true, _known;

    public bool Running(DateTime now)
    {
        lock (_lock)
        {
            if (!_known || now - _at >= _cache || now < _at)
            {
                _running = _probe();
                _at = now;
                _known = true;
            }
            return _running;
        }
    }

    private static bool Default()
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            var found = Process.GetProcessesByName("exefile");
            foreach (var p in found) p.Dispose();
            return found.Length > 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return true;
        }
    }
}
